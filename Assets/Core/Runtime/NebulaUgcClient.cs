using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Nebula.Shared;

namespace Nebula.Runtime
{
    /// <summary>One instance per credential on Unity's main thread. The caller owns rendered textures.</summary>
    public sealed class NebulaUgcClient : IDisposable
    {
        /// <summary>Replace displayed images on denial, suspension, withdrawal or local expiry.</summary>
        public event Action<Guid> Unavailable;

        private readonly INebulaApi api;
        private readonly UgcCache cache;
        private readonly SemaphoreSlim gate = new SemaphoreSlim(1);
        private readonly Dictionary<Guid, DateTimeOffset> active = new Dictionary<Guid, DateTimeOffset>();
        private bool isDisposed;
        internal Func<DateTimeOffset> Now = () => DateTimeOffset.UtcNow;

        /// <summary>Creates an image client with a disk budget in bytes. Zero disables new offline writes.</summary>
        public NebulaUgcClient(NebulaApi api, long cacheBytes = 64L * 1024 * 1024)
            : this(api, Path.Combine(NebulaClient.DefaultRoot(), "ugc"), api?.UgcScopeKey(), cacheBytes)
            {
            }

        internal NebulaUgcClient(INebulaApi api, string root, byte[] key, long budget)
        {
            this.api = api ?? throw new ArgumentNullException(nameof(api));
            if (budget < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(budget));
            }
            cache = new UgcCache(root, key, budget);
        }

        /// <summary>UGC is independent of player compatibility, target and release channels.</summary>
        public static NebulaUgcClient Create(NebulaSettings settings, NebulaApi session = null)
        {
            if (!settings)
            {
                throw new ArgumentNullException(nameof(settings));
            }
            settings.ValidateLimits();
            if (session == null)
            {
                var key = settings.PublicAppKey?.Trim();
                if (string.IsNullOrEmpty(key) || !key.StartsWith("app_", StringComparison.Ordinal) || key.Length == 4)
                {
                    throw new ArgumentException("Supply a public App key or a user session.");
                }
                session = new NebulaApi(settings.Endpoint, key);
            }
            if (session.Endpoint != NebulaApi.NormalizeEndpoint(settings.Endpoint))
            {
                throw new ArgumentException("Session and settings must use the same endpoint.");
            }
            session.Policy = new TransferPolicy(settings.RequestTimeoutSeconds, settings.RetryAttempts, settings.Logging);
            return new NebulaUgcClient(session, Math.Min(settings.CacheSizeMiB, 64) * 1024L * 1024);
        }

        /// <summary>Requests public sharing. Automatic moderation publishes immediately. Retry with identical ID, visibility and payload.</summary>
        public Task<UgcImage> UploadAsync(byte[] png, string metadata, Guid requestId, CancellationToken ct = default) =>
            UploadCoreAsync(png, metadata, requestId, UgcVisibility.Published, ct);

        /// <summary>Submits a PNG with explicit visibility. Retry using the original request ID and payload.</summary>
        public Task<UgcImage> UploadAsync(byte[] png, string metadata, Guid requestId,
            UgcVisibility visibility, CancellationToken ct = default) =>
            UploadCoreAsync(png, metadata, requestId, visibility, ct);

        /// <summary>Submit a private image to the server's sharing policy using its current revision. Defaults to public sharing.</summary>
        public async Task<UgcImage> ShareAsync(Guid id, long revision, UgcVisibility visibility = UgcVisibility.Published,
            CancellationToken ct = default)
        {
            EnsureOpen();
            ct.ThrowIfCancellationRequested();
            if (id == Guid.Empty)
            {
                throw new ArgumentException("Supply an image ID.", nameof(id));
            }
            if (revision < 1 || revision > int.MaxValue)
            {
                throw new ArgumentOutOfRangeException(nameof(revision));
            }
            if (visibility != UgcVisibility.Unlisted && visibility != UgcVisibility.Published)
            {
                throw new ArgumentOutOfRangeException(nameof(visibility));
            }
            var item = await api.SendAsync<UgcImage>("POST", $"/ugc/{id:D}/share",
                new { visibility = visibility.ToString(), revision }, ct: ct);
            EnsureOpen();
            if (item == null || item.Id != id || item.Revision <= revision || item.State == "Private")
            {
                throw new InvalidDataException("Invalid sharing receipt.");
            }
            item.Validate();
            return item;
        }

        /// <summary>Report another creator's readable image. Duplicate reports also succeed.</summary>
        public async Task ReportAsync(Guid id, UgcReportReason reason, CancellationToken ct = default)
        {
            EnsureOpen();
            ct.ThrowIfCancellationRequested();
            if (id == Guid.Empty)
            {
                throw new ArgumentException("Supply an image ID.", nameof(id));
            }
            if (!Enum.IsDefined(typeof(UgcReportReason), reason))
            {
                throw new ArgumentOutOfRangeException(nameof(reason));
            }
            var receipt = await api.SendAsync<UgcReportReceipt>("POST", $"/ugc/{id:D}/report",
                new { reason = reason.ToString() }, ct: ct);
            EnsureOpen();
            if (receipt?.Accepted != true)
            {
                throw new InvalidDataException("Missing report acknowledgement.");
            }
        }

        /// <summary>Returns a verified cached image while its saved authorization is valid, otherwise null.</summary>
        public UgcDownload ReadOffline(Guid id)
        {
            EnsureOpen();
            Expire();
            var download = cache.Read(id, Now());
            if (download != null && !active.ContainsKey(id))
            {
                active[id] = download.Item.OfflineUntil.Value;
            }
            return download;
        }

        /// <summary>Call periodically and on resume, including when disconnected.</summary>
        public void Expire()
        {
            EnsureOpen();
            var now = Now();
            foreach (var id in active.Where(p => p.Value <= now).Select(p => p.Key).ToArray())
            {
                Invalidate(id);
            }
        }

        /// <summary>Retrieves an authorized image and caches it until its server deadline.</summary>
        public async Task<UgcDownload> DownloadAsync(Guid id, CancellationToken ct = default)
        {
            if (id == Guid.Empty)
            {
                throw new ArgumentException("Supply an image ID.");
            }
            await gate.WaitAsync(ct);
            try
            {
                EnsureOpen();
                var result = await ReadAsync<UgcDownload>("GET", "/ugc/" + id.ToString("D"), null, ct);
                UgcCache.Verify(result);
                if (result.Item.Id != id || !UgcCache.HasValidLease(result.Item, Now()))
                {
                    Invalidate(id);
                    throw new InvalidDataException("Invalid image ID or lease.");
                }
                cache.Write(result, Now());
                active[id] = result.Item.OfflineUntil.Value;
                return result;
            }
            catch (NebulaException ex) when (!isDisposed && ex.Status == 404)
            {
                Invalidate(id);
                throw;
            }
            finally
            {
                gate.Release();
            }
        }

        /// <summary>Checks access for up to 100 distinct image IDs without downloading pixels.</summary>
        public async Task<UgcCheck> CheckAsync(IEnumerable<Guid> ids, CancellationToken ct = default)
        {
            var requested = ids?.Distinct().ToArray() ?? throw new ArgumentNullException(nameof(ids));
            if (requested.Length < 1 || requested.Length > 100 || requested.Contains(Guid.Empty))
            {
                throw new ArgumentException("Supply 1–100 distinct image IDs.");
            }
            await gate.WaitAsync(ct);
            try
            {
                EnsureOpen();
                var result = await ReadAsync<UgcCheck>("POST", "/ugc/check", new { ids = requested }, ct);
                var remaining = new HashSet<Guid>(requested);
                if (result?.Items == null || result.Missing == null ||
                    result.Items.Any(i => i == null || !remaining.Remove(i.Id)) ||
                    result.Missing.Any(id => !remaining.Remove(id)) || remaining.Count != 0)
                {
                    throw new InvalidDataException("Incomplete image check.");
                }
                foreach (var item in result.Items)
                {
                    item.Validate();
                }
                foreach (var id in result.Missing)
                {
                    Invalidate(id);
                }
                foreach (var item in result.Items)
                {
                    if (!UgcCache.HasValidLease(item, Now()))
                    {
                        Invalidate(item.Id);
                        continue;
                    }
                    if (active.TryGetValue(item.Id, out var previous))
                    {
                        // Never let an older disk lease outlive a shortened server deadline.
                        if (item.OfflineUntil < previous)
                        {
                            cache.Remove(item.Id);
                        }
                        active[item.Id] = item.OfflineUntil.Value;
                    }
                }
                return result;
            }
            finally
            {
                gate.Release();
            }
        }

        /// <summary>Refresh currently displayed images in batches without downloading PNG data.</summary>
        public async Task SyncAsync(CancellationToken ct = default)
        {
            Expire();
            var ids = active.Keys.ToArray();
            for (int i = 0; i < ids.Length; i += 100)
            {
                await CheckAsync(ids.Skip(i).Take(100), ct);
            }
        }

        /// <summary>Stops tracking an image after its last display has closed.</summary>
        public void Forget(Guid id)
        {
            EnsureOpen();
            active.Remove(id);
        }

        /// <summary>Removes this identity's cached images and signals loss of active images.</summary>
        public void Clear()
        {
            EnsureOpen();
            cache.Clear();
            var ids = active.Keys.ToArray();
            active.Clear();
            foreach (var id in ids)
            {
                Notify(id);
            }
        }

        /// <summary>Stops tracking images while preserving eligible offline files.</summary>
        public void Dispose()
        {
            isDisposed = true;
            active.Clear();
            Unavailable = null;
        }

        private void EnsureOpen()
        {
            (api as NebulaApi)?.Player?.CheckAccount();
            if (isDisposed)
            {
                throw new ObjectDisposedException(nameof(NebulaUgcClient));
            }
        }

        private async Task<UgcImage> UploadCoreAsync(byte[] png, string metadata, Guid requestId,
            UgcVisibility visibility, CancellationToken ct)
        {
            EnsureOpen();
            ct.ThrowIfCancellationRequested();
            if (!Enum.IsDefined(typeof(UgcVisibility), visibility))
            {
                throw new ArgumentOutOfRangeException(nameof(visibility));
            }
            UgcImage.CheckPng(png);
            if (requestId == Guid.Empty)
            {
                throw new ArgumentException("Supply an upload request ID.", nameof(requestId));
            }
            metadata ??= "";
            if (metadata.Contains("\0"))
            {
                throw new ArgumentException("Metadata cannot contain NUL.");
            }
            if (Encoding.UTF8.GetByteCount(metadata) > 4096)
            {
                throw new ArgumentException("Metadata exceeds 4096 bytes.");
            }
            var item = await api.SendAsync<UgcImage>("POST", "/ugc", new { pngBase64 = png, metadata, visibility = visibility.ToString() },
                key: requestId.ToString("D"), ct: ct);
            EnsureOpen();
            if (item == null)
            {
                throw new InvalidDataException("Missing upload descriptor.");
            }
            item.Validate();
            return item;
        }

        private void Invalidate(Guid id)
        {
            var notify = active.Remove(id);
            try
            {
                cache.Remove(id);
            }
            finally
            {
                if (notify)
                {
                    Notify(id);
                }
            }
        }

        private void Notify(Guid id)
        {
            var handlers = Unavailable;
            if (handlers == null)
            {
                return;
            }
            foreach (Action<Guid> callback in handlers.GetInvocationList())
            {
                try
                {
                    callback(id);
                }
                catch (Exception ex)
                {
                    UnityEngine.Debug.LogException(ex);
                }
            }
        }

        private async Task<T> ReadAsync<T>(string method, string path, object body, CancellationToken ct)
        {
            try
            {
                var response = await api.SendAsync<T>(method, path, body, ct: ct);
                EnsureOpen();
                ct.ThrowIfCancellationRequested();
                return response;
            }
            catch (NebulaException ex) when (!isDisposed && (ex.Status == 401 || ex.Status == 403))
            {
                Clear();
                throw;
            }
        }
    }
}
