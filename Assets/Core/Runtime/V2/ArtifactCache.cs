using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine.Networking;

namespace Nebula.Runtime.V2
{
    internal interface IArtifactDownload
    {
        Task DownloadAsync(DownloadGrant grant, string path, IProgress<float> progress, CancellationToken ct);
    }

    internal sealed class StorageExpiredException : IOException
    {
        public StorageExpiredException() : base("Storage denied the download. Refresh the catalog.") { }
    }

    internal sealed class ArtifactDownload : IArtifactDownload
    {
        // Stream directly to a temporary file with a hard limit even if the server omits Content-Length.
        private sealed class Sink : DownloadHandlerScript
        {
            private readonly FileStream _stream;
            private readonly long _limit;
            internal bool Exceeded { get; private set; }

            internal Sink(FileStream stream, long limit) : base(new byte[81920])
            {
                _stream = stream;
                _limit = limit;
            }

            protected override bool ReceiveData(byte[] data, int length)
            {
                if (_stream.Length + length > _limit) { Exceeded = true; return false; }
                _stream.Write(data, 0, length);
                return true;
            }
        }

        public async Task DownloadAsync(DownloadGrant grant, string path, IProgress<float> progress, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            using var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
            var sink = new Sink(output, grant.ByteLength);
            // Intentionally separate from the authenticated API transport.
            using var request = new UnityWebRequest(grant.Url, "GET", sink, null) { redirectLimit = 0, timeout = 1800 };
            var operation = request.SendWebRequest();
            while (!operation.isDone)
            {
                if (ct.IsCancellationRequested) { request.Abort(); ct.ThrowIfCancellationRequested(); }
                progress?.Report((float)output.Length / grant.ByteLength);
                await Task.Yield();
            }
            ct.ThrowIfCancellationRequested();
            if (request.responseCode == 401 || request.responseCode == 403) throw new StorageExpiredException();
            if (sink.Exceeded) throw new InvalidDataException("Download exceeds the declared length.");
            if (request.result != UnityWebRequest.Result.Success || request.responseCode != 200)
                throw new IOException($"Storage download failed (HTTP {request.responseCode}).");
        }
    }

    /// <summary>The authenticated catalog selects the artifact. Only verified immutable ZIPs persist.</summary>
    internal sealed partial class ArtifactCache
    {
        internal const long MaxBytes = 2L * 1024 * 1024 * 1024;
        private const long MaxExpandedBytes = 4L * 1024 * 1024 * 1024;
        private const int MaxFiles = 16384;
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

        private static string Hex(byte[] bytes) => BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();

        private static bool Verify(Stream file, Item item, CancellationToken ct)
        {
            if (file.Length != item.ByteLength) return false;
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
            if (!File.Exists(path)) return false;
            using var file = File.OpenRead(path);
            return Verify(file, item, ct);
        }, ct);

        internal async Task InstallAsync(Item item, Func<string,CancellationToken,Task> download,
            CancellationToken ct, Action beforeCommit = null)
        {
            var archive = FileFor(item);
            var staging = archive + ".partial";
            lock (Sync) CheckAuthorization(item);
            using var pending = Reserve(new[] { item });
            using var transfer = await Transfer.EnterAsync(archive, ct);

            void AuthorizeCommit()
            {
                ct.ThrowIfCancellationRequested();
                CheckAuthorization(item);
                beforeCommit?.Invoke();
            }

            lock (Sync)
            {
                CheckAuthorization(item);
                if (Open.TryGetValue(archive, out var current))
                {
                    if (current.ArchiveLength != item.ByteLength)
                        throw new InvalidDataException("Conflicting lengths for the same digest.");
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
                if (File.Exists(archive)) File.Delete(archive);
                Admit(staging, item.ByteLength);
            }
            try
            {
                await download(staging, ct);
                // Validate the ZIP and its entire expanded stream before moving the offline pointer.
                await Local(() =>
                {
                    using var staged = File.OpenRead(staging);
                    if (!Verify(staged, item, ct)) throw new InvalidDataException("Incorrect artifact length or SHA-256.");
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
                    InFlight.Remove(staging);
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
            if (!Verify(file, item, ct)) throw new InvalidDataException("Cache changed. Reinstall this entry.");
            file.Position = 0;
            try
            {
                var bytes = Extract(file, path, ct);
                lock (Sync)
                {
                    ct.ThrowIfCancellationRequested();
                    CheckAuthorization(item);
                    if (register)
                        Open.Add(FileFor(item), new Registration
                        {
                            Directory = path, Count = 1, Bytes = bytes, ArchiveLength = item.ByteLength
                        });
                    InFlight.Remove(path);
                }
                return path;
            }
            catch
            {
                lock (Sync)
                {
                    InFlight.Remove(path);
                    if (Directory.Exists(path)) Directory.Delete(path, true);
                }
                throw;
            }
        }, ct);

        private long Extract(Stream stream, string root, CancellationToken ct)
        {
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
            if (zip.Entries.Count == 0 || zip.Entries.Count > MaxFiles)
                throw new InvalidDataException("Invalid Content Directory file count.");
            long required = 0;
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in zip.Entries)
            {
                ct.ThrowIfCancellationRequested();
                var name = entry.FullName;
                var type = (entry.ExternalAttributes >> 16) & 0xF000;
                if ((type != 0 && type != 0x8000) || (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0 ||
                    name.Length > 1024 || name.Contains("\\") || name.Contains(":") || Path.IsPathRooted(name) ||
                    !names.Add(name.Normalize()) || entry.Length < 0 || entry.Length > MaxExpandedBytes - required)
                    throw new InvalidDataException("Invalid Content Directory entry.");
                required += entry.Length;
                foreach (var segment in name.Split('/'))
                {
                    if (segment.Length == 0 || segment.Length > 255 || segment.EndsWith(".", StringComparison.Ordinal) ||
                        segment.EndsWith(" ", StringComparison.Ordinal) || segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                        throw new InvalidDataException("Invalid Content Directory path.");
                }
                if (directories.Contains(name.Normalize())) throw new InvalidDataException("Overlapping directory and file.");
                for (int i = name.IndexOf('/'); i >= 0; i = name.IndexOf('/', i + 1))
                {
                    var prefix = name.Substring(0, i).Normalize();
                    if (names.Contains(prefix)) throw new InvalidDataException("Overlapping directory and file.");
                    directories.Add(prefix);
                }
            }
            if (root != null) Admit(root, required);
            var buffer = new byte[81920];
            long total = 0;
            foreach (var entry in zip.Entries)
            {
                ct.ThrowIfCancellationRequested();
                var path = root != null ? Path.Combine(root, entry.FullName) : null;
                if (path != null) Directory.CreateDirectory(Path.GetDirectoryName(path));
                using var input = entry.Open();
                using var output = path != null ? new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None) : null;
                long written = 0;
                int length;
                while ((length = input.Read(buffer, 0, buffer.Length)) != 0)
                {
                    ct.ThrowIfCancellationRequested();
                    total += length;
                    written += length;
                    if (total > MaxExpandedBytes || written > entry.Length)
                        throw new InvalidDataException("Content Directory exceeds extraction limits.");
                    output?.Write(buffer, 0, length);
                }
                if (written != entry.Length) throw new InvalidDataException("Truncated Content Directory entry.");
            }
            return total;
        }
    }
}
