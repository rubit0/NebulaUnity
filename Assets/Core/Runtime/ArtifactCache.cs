using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine.Networking;

namespace Nebula.Runtime
{
    internal interface IArtifactDownload
    {
        Task DownloadAsync(DownloadGrant grant, string path, IProgress<float> progress, CancellationToken ct);
    }

    internal sealed class StorageExpiredException : IOException
    {
        public StorageExpiredException() : base("Storage denied the download. Refresh the catalog.")
        {
        }
    }

    internal sealed class TransferException : IOException
    {
        internal readonly int Status, After;

        internal TransferException(int status, int after = 0) : base($"Storage download failed (HTTP {status}).")
            => (Status, After) = (status, after);
    }

    internal sealed class ArtifactDownload : IArtifactDownload
    {
        private readonly int timeout;

        internal ArtifactDownload(int timeout = 30) => this.timeout = timeout;

        public async Task DownloadAsync(DownloadGrant grant, string path, IProgress<float> progress, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            using var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
            var sink = new BundleDownloadSink(output, grant.ByteLength);
            // Intentionally separate from the authenticated API transport.
            using var request = new UnityWebRequest(grant.Url, "GET", sink, null) { redirectLimit = 0 };
#if UNITY_EDITOR
            Nebula.Shared.LocalDevelopmentCertificate.Apply(request);
#endif
            var operation = request.SendWebRequest();
            var idle = System.Diagnostics.Stopwatch.StartNew();
            ulong received = 0;
            while (!operation.isDone)
            {
                if (ct.IsCancellationRequested)
                {
                    request.Abort();
                    ct.ThrowIfCancellationRequested();
                }
                if (received != request.downloadedBytes)
                {
                    received = request.downloadedBytes;
                    idle.Restart();
                    progress?.Report((float)output.Length / grant.ByteLength);
                }
                else if (idle.Elapsed.TotalSeconds >= timeout)
                {
                    request.Abort();
                    throw new TransferException(0);
                }
                await Task.Yield();
            }
            ct.ThrowIfCancellationRequested();
            if (request.responseCode == 401 || request.responseCode == 403)
            {
                throw new StorageExpiredException();
            }
            if (sink.HasExceededLimit)
            {
                throw new InvalidDataException("Download exceeds the declared length.");
            }
            if (request.result != UnityWebRequest.Result.Success || request.responseCode != 200)
            {
                int.TryParse(request.GetResponseHeader("Retry-After"), out var delay);
                throw new TransferException(request.result == UnityWebRequest.Result.ConnectionError ? 0 :
                    (int)request.responseCode, Math.Max(0, delay));
            }
        }
    }

    /// <summary>The authenticated catalog selects the artifact. Only verified immutable ZIPs persist.</summary>
    internal sealed partial class ArtifactCache
    {
        internal const long MaxBytes = 2L * 1024 * 1024 * 1024;
        private const long MaxExpandedBytes = 4L * 1024 * 1024 * 1024;
        private readonly string _root;

        internal ArtifactCache(string root)
        {
            _root = Path.GetFullPath(root);
            Directory.CreateDirectory(root);
            policy = SharedPolicy(_root);
        }

        internal static string Digest(byte[] bytes)
        {
            using var hash = SHA256.Create();
            return Hex(hash.ComputeHash(bytes));
        }

        internal async Task InstallAsync(Item item, Func<string, CancellationToken, Task> download,
            CancellationToken ct, Action beforeCommit = null)
        {
            var archive = FileFor(item);
            var staging = archive + ".partial";
            lock (Sync)
            {
                CheckAuthorization(item);
            }
            using var pending = Reserve(new[] { item });
            using var transfer = await CacheTransfer.EnterAsync(archive, ct);

            void AuthorizeCommit()
            {
                ct.ThrowIfCancellationRequested();
                CheckAuthorization(item);
                beforeCommit?.Invoke();
            }

            lock (Sync)
            {
                CheckAuthorization(item);
                if (openRegistrations.TryGetValue(archive, out var current))
                {
                    if (current.ArchiveLength != item.ByteLength)
                    {
                        throw new InvalidDataException("Conflicting lengths for the same digest.");
                    }
                    AuthorizeCommit();
                    Record(item);
                    return;
                }
            }

            if (transfer.VerifiedLength == item.ByteLength && Has(item) || await IsValidAsync(archive, item, ct))
            {
                lock (Sync)
                {
                    AuthorizeCommit();
                    File.SetLastWriteTimeUtc(archive, Now().UtcDateTime);
                    Record(item);
                    transfer.VerifiedLength = item.ByteLength;
                }
                return;
            }

            lock (Sync)
            {
                CheckAuthorization(item);
                File.Delete(staging);
                if (File.Exists(archive))
                {
                    File.Delete(archive);
                }
                Admit(staging, item.ByteLength);
            }
            try
            {
                await download(staging, ct);
                // Validate the ZIP and its entire expanded stream before moving the offline pointer.
                await Local(() =>
                {
                    using var staged = File.OpenRead(staging);
                    if (!Verify(staged, item, ct))
                    {
                        throw new InvalidDataException("Incorrect artifact length or SHA-256.");
                    }
                    staged.Position = 0;
                    return Extract(staged, null, ct);
                }, ct);
                lock (Sync)
                {
                    AuthorizeCommit();
                    File.Move(staging, archive);
                    Record(item);
                    transfer.VerifiedLength = item.ByteLength;
                }
            }
            finally
            {
                lock (Sync)
                {
                    inFlight.Remove(staging);
                    File.Delete(staging);
                }
            }
        }

        internal Task<string> ExtractAsync(Item item, CancellationToken ct, bool register = false) => Local(() =>
        {
            var path = Path.Combine(_root, "open-" + Guid.NewGuid().ToString("N"));
            using var pending = Reserve(new[] { item });
            using var file = File.OpenRead(FileFor(item));
            // Every fresh open verifies from the same file descriptor used for extraction.
            if (!Verify(file, item, ct))
            {
                throw new InvalidDataException("Cache changed. Reinstall this entry.");
            }
            file.Position = 0;
            try
            {
                var bytes = Extract(file, path, ct);
                lock (Sync)
                {
                    ct.ThrowIfCancellationRequested();
                    CheckAuthorization(item);
                    if (register)
                    {
                        openRegistrations.Add(FileFor(item), new Registration
                        {
                            Directory = path,
                            Count = 1,
                            Bytes = bytes,
                            ArchiveLength = item.ByteLength
                        });
                    }
                    inFlight.Remove(path);
                }
                return path;
            }
            catch
            {
                lock (Sync)
                {
                    inFlight.Remove(path);
                    if (Directory.Exists(path))
                    {
                        Directory.Delete(path, true);
                    }
                }
                throw;
            }
        }, ct);

        private static string Hex(byte[] bytes) => BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();

        private static bool Verify(Stream file, Item item, CancellationToken ct)
        {
            if (file.Length != item.ByteLength)
            {
                return false;
            }
            using var hash = SHA256.Create();
            var buffer = new byte[81920];
            int length;
            while ((length = file.Read(buffer, 0, buffer.Length)) != 0)
            {
                ct.ThrowIfCancellationRequested();
                hash.TransformBlock(buffer, 0, length, buffer, 0);
            }
            hash.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            return Hex(hash.Hash) == item.Sha256;
        }

        private static Task<T> Local<T>(Func<T> work, CancellationToken ct)
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(work());
#else
            return Task.Run(work, ct);
#endif
        }

        private static Task<bool> IsValidAsync(string path, Item item, CancellationToken ct) => Local(() =>
        {
            if (!File.Exists(path))
            {
                return false;
            }
            using var file = File.OpenRead(path);
            return Verify(file, item, ct);
        }, ct);

        private long Extract(Stream stream, string root, CancellationToken ct)
        {
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
            if (zip.Entries.Count != 1 || zip.Entries[0].FullName != "content")
            {
                throw new InvalidDataException("Expected a single bundle named content.");
            }
            var entry = zip.Entries[0];
            var type = (entry.ExternalAttributes >> 16) & 0xF000;
            if ((type != 0 && type != 0x8000) || (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0 ||
                entry.Length <= 0 || entry.Length > MaxExpandedBytes)
            {
                throw new InvalidDataException("Invalid bundle member.");
            }
            if (root != null)
            {
                Admit(root, entry.Length);
                Directory.CreateDirectory(root);
            }
            using var input = entry.Open();
            using var output = root == null ? null : new FileStream(Path.Combine(root, "content"), FileMode.CreateNew);
            var buffer = new byte[81920];
            long total = 0;
            int length;
            while ((length = input.Read(buffer, 0, buffer.Length)) != 0)
            {
                ct.ThrowIfCancellationRequested();
                total += length;
                if (total > entry.Length)
                {
                    throw new InvalidDataException("Oversized bundle.");
                }
                output?.Write(buffer, 0, length);
            }
            if (total != entry.Length)
            {
                throw new InvalidDataException("Truncated bundle.");
            }
            return total;
        }
    }

    // Stream directly to a temporary file with a hard limit even if the server omits Content-Length.
    internal sealed class BundleDownloadSink : DownloadHandlerScript
    {
        internal bool HasExceededLimit { get; private set; }

        private readonly FileStream _stream;
        private readonly long _limit;

        internal BundleDownloadSink(FileStream stream, long limit) : base(new byte[81920])
        {
            _stream = stream;
            _limit = limit;
        }

        protected override bool ReceiveData(byte[] data, int length)
        {
            if (_stream.Length + length > _limit)
            {
                HasExceededLimit = true;
                return false;
            }
            _stream.Write(data, 0, length);
            return true;
        }
    }
}
