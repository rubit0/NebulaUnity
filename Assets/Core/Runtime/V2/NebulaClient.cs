using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Nebula.Shared.V2;
using Newtonsoft.Json;
using UnityEngine;
using UnityEngine.Scripting;

namespace Nebula.Runtime.V2
{
    [Preserve]
    internal sealed class Item
    {
        public string ContainerId { get; set; }
        public string Name { get; set; }
        public string ReleaseId { get; set; }
        public int Version { get; set; }
        public string Notes { get; set; }
        public bool PublicOffline { get; set; }
        public ContentEntry[] Entries { get; set; } = Array.Empty<ContentEntry>();
        public string ArtifactId { get; set; }
        public string Sha256 { get; set; }
        public long ByteLength { get; set; }
        public Dictionary<string, string> Meta { get; set; }

        // A permission change can invalidate offline handles without changing the release or bytes.
        internal bool Matches(Item other) => other != null && other.PublicOffline == PublicOffline &&
            other.ContainerId == ContainerId &&
            other.ReleaseId == ReleaseId && other.ArtifactId == ArtifactId &&
            other.Sha256 == Sha256 && other.ByteLength == ByteLength;
    }

    [Preserve]
    internal sealed class Snapshot
    {
        public string Channel { get; set; }
        public string Target { get; set; }
        public string CompatibilityId { get; set; }
        public bool Complete { get; set; }
        public Item[] Items { get; set; }
    }

    [Preserve]
    internal sealed class DownloadGrant
    {
        public string Url { get; set; }
        public DateTimeOffset ExpiresAt { get; set; }
        public string ArtifactId { get; set; }
        public string Sha256 { get; set; }
        public long ByteLength { get; set; }
    }

    public sealed class CatalogEntry
    {
        private readonly NebulaClient _client;
        private readonly Item _item;
        public string ContainerId => _item.ContainerId;
        public string Name => _item.Name;
        public string Notes => _item.Notes;
        public int Version => _item.Version;
        public string ArtifactId => _item.ArtifactId;
        public long ByteLength => _item.ByteLength;
        public bool PublicOffline => _item.PublicOffline;
        public bool IsInstalled => _client.IsInstalled(_item);
        public IReadOnlyList<ContentInfo> Entries => Array.AsReadOnly(_item.Entries.Select(e =>
            new ContentInfo(_client, _item, e)).ToArray());
        public IReadOnlyDictionary<string,string> Meta { get; }

        internal CatalogEntry(NebulaClient client, Item item)
        {
            _client = client;
            _item = item;
            Meta = new ReadOnlyDictionary<string,string>(item.Meta);
        }

        public Task<InstalledContent> InstallAsync(IProgress<float> progress = null, CancellationToken ct = default) =>
            _client.InstallAsync(_item, progress, ct);
    }

    public sealed class InstalledContent
    {
        private readonly NebulaClient _client;
        private readonly Item _item;

        internal InstalledContent(NebulaClient client, Item item)
        {
            _client = client;
            _item = item;
        }

        public Task<NebulaSession> OpenAsync(CancellationToken ct = default) => _client.OpenAsync(_item, ct);
    }

    /// <summary>Scoped to one account or app, platform, player compatibility ID and release channel.</summary>
    public sealed partial class NebulaClient : IDisposable
    {
        private readonly INebulaApi _api;
        private readonly string _target, _compatibility, _channel, _root, _query;
        private readonly SemaphoreSlim _gate = new SemaphoreSlim(1);
        private readonly IArtifactDownload _storage;
        private Dictionary<string, Item> _current = new Dictionary<string, Item>();
        private string _subject, _etag;
        private Dictionary<string, Item> _snapshot = new Dictionary<string, Item>();
        private long _budget = 8L * 1024 * 1024 * 1024;
        public long CacheBudgetBytes
        {
            get => _budget;
            set
            {
                if (value < 0 || value > long.MaxValue - ArtifactCache.MaxBytes)
                    throw new ArgumentOutOfRangeException(nameof(value));
                _budget = value;
                if (_cache != null) _cache.Budget = value;
            }
        }
        public long CachedBytes => _cache?.StoredBytes ?? 0;
        private ArtifactCache _cache;
        private bool _disposed;

        public NebulaClient(string endpoint, string appKey, string compatibilityId,
            Channel channel = Channel.Production, string target = null)
            : this(PublicApi(endpoint, appKey, channel), compatibilityId, channel, target) { }

        private static NebulaApi PublicApi(string endpoint, string appKey, Channel channel)
        {
            if (string.IsNullOrWhiteSpace(appKey) || !appKey.StartsWith("app_", StringComparison.Ordinal) || appKey.Length == 4)
                throw new ArgumentException("Supply a public App key. For account sessions or grants pass a NebulaApi.", nameof(appKey));
            if (channel != Channel.Production)
                throw new ArgumentException("App keys can only read Production.", nameof(channel));
            return new NebulaApi(endpoint, appKey);
        }

        public NebulaClient(INebulaApi api, string compatibilityId, Channel channel = Channel.Production, string target = null)
            : this(api, compatibilityId, channel, target, DefaultRoot(), new ArtifactDownload()) { }

        internal NebulaClient(INebulaApi api, string compatibilityId, Channel channel, string target,
            string root, IArtifactDownload storage)
        {
            _api = api ?? throw new ArgumentNullException(nameof(api));
            _root = root;
            _storage = storage;
            _channel = channel.ToString();
            _compatibility = compatibilityId;
            _target = target ?? DefaultTarget();
            if ((channel != Channel.Dev && channel != Channel.Production) ||
                !Regex.IsMatch(compatibilityId ?? "", @"\A[A-Za-z0-9_-][A-Za-z0-9_.-]{0,127}\z") ||
                (_target != "Android" && _target != "iOS" && _target != "WebGL" && _target != "VisionOS"))
                throw new ArgumentException("Invalid Nebula channel, target or compatibility ID.");
            _query = $"?channel={_channel}&target={_target}&compatibilityId={_compatibility}";
        }

        private static string DefaultRoot()
        {
#if UNITY_EDITOR
            return Path.GetFullPath("Library/Nebula/V2/Cache");
#else
            return Path.Combine(Application.persistentDataPath, "Nebula", "V2");
#endif
        }

        private static string DefaultTarget()
        {
#if UNITY_ANDROID
            return "Android";
#elif UNITY_IOS
            return "iOS";
#elif UNITY_WEBGL
            return "WebGL";
#elif UNITY_VISIONOS
            return "VisionOS";
#else
            throw new PlatformNotSupportedException("Select an Android, iOS, WebGL or VisionOS profile, or supply an explicit target for catalog inspection.");
#endif
        }

        public async Task InitializeAsync(CancellationToken ct = default)
        {
            await _gate.WaitAsync(ct);
            try
            {
                ThrowIfDisposed();
                if (_cache != null) return;
                _subject = (_api as NebulaApi)?.PublicCacheScope;
                if (_subject == null)
                {
                    var me = await _api.SendAsync<IdentityView>("GET", "/me", ct: ct);
                    ThrowIfDisposed();
                    if (string.IsNullOrWhiteSpace(me?.SubjectId)) throw new InvalidDataException("Missing Nebula identity.");
                    _subject = me.SubjectId;
                }
                var scope = JsonConvert.SerializeObject(new[] { _api.Endpoint, _subject, _channel, _target, _compatibility });
                var cache = new ArtifactCache(Path.Combine(_root, ArtifactCache.Digest(Encoding.UTF8.GetBytes(scope))))
                    { Budget = CacheBudgetBytes };
                var installed = await cache.RecoverAsync(ct);
                ThrowIfDisposed();
                if (_channel == "Production")
                {
                    CheckUnique(installed);
                    _current = installed.ToDictionary(i => i.ContainerId);
                    _snapshot = new Dictionary<string, Item>(_current);
                }
                _cache = cache;
            }
            finally { _gate.Release(); }
        }

        public async Task<IReadOnlyDictionary<string, CatalogEntry>> RefreshAsync(CancellationToken ct = default)
        {
            await InitializeAsync(ct);
            await _gate.WaitAsync(ct);
            try
            {
                ThrowIfDisposed();
                Snapshot result;
                string newTag = null;
                if (_api is IConditionalNebulaApi conditional)
                {
                    var response = await conditional.GetAsync<Snapshot>("/catalog" + _query, _etag, ct);
                    ThrowIfDisposed();
                    if (response.NotModified)
                    {
                        if (_etag == null) throw new InvalidDataException("No known snapshot for this ETag.");
                        return Catalog;
                    }
                    result = response.Value;
                    newTag = response.ETag;
                }
                else result = await _api.SendAsync<Snapshot>("GET", "/catalog" + _query, ct: ct);
                ThrowIfDisposed();
                if (result?.Items == null || !result.Complete || result.Target != _target ||
                    result.Channel != _channel || result.CompatibilityId != _compatibility)
                    throw new InvalidDataException("Incomplete catalog or mismatched scope.");
                var next = new Dictionary<string, Item>();

                foreach (var item in result.Items)
                {
                    Validate(item);
                    if (!next.TryAdd(item.ContainerId, item)) throw new InvalidDataException("Duplicate container ID.");
                    if (item.PublicOffline && _channel != "Production") throw new InvalidDataException("Invalid offline scope.");
                }
                CheckUnique(next.Values);
                _cache.ReconcilePublic(i => next.TryGetValue(i.ContainerId, out var item) && item.PublicOffline, next.Values);
                _current = next;
                _snapshot = new Dictionary<string, Item>(next);
                _etag = newTag;
                return Catalog;
            }
            catch (NebulaException ex) when (ex.Status == 401 || ex.Status == 403)
            {
                Revoke(401, null);
                throw;
            }
            finally { _gate.Release(); }
        }

        public async Task<CatalogEntry> GetAsync(string containerId, CancellationToken ct = default)
        {
            ValidateId(containerId);
            await InitializeAsync(ct);
            await _gate.WaitAsync(ct);
            try
            {
                ThrowIfDisposed();
                var item = await _api.SendAsync<Item>("GET", "/catalog/" + containerId + _query, ct: ct);
                ThrowIfDisposed();
                Validate(item);
                if (item.ContainerId != containerId || item.PublicOffline && _channel != "Production")
                    throw new InvalidDataException("Unexpected container or offline scope.");
                if (!_current.TryGetValue(containerId, out var previous) || !item.Matches(previous)) _etag = null;
                var next = new Dictionary<string, Item>(_current) { [containerId] = item };
                CheckUnique(next.Values);
                _cache.ReconcilePublic(i => i.ContainerId != containerId || item.PublicOffline, new[] { item });
                _current = next;
                return new CatalogEntry(this, item);
            }
            catch (NebulaException ex) when (ex.Status == 401 || ex.Status == 403 || ex.Status == 404)
            {
                Revoke(ex.Status, containerId);
                throw;
            }
            finally { _gate.Release(); }
        }

        private static void ValidateId(string id)
        {
            if (!Regex.IsMatch(id ?? "", @"\A[A-Za-z0-9_-]{1,128}\z"))
                throw new InvalidDataException("Invalid container ID.");
        }

        internal static void Validate(Item item)
        {
            ValidateId(item?.ContainerId);
            if (item.Entries == null || item.Entries.Length > 512 || item.Entries.Any(e => e == null))
                throw new InvalidDataException("Invalid entry map.");
            foreach (var e in item.Entries) e.Validate();
            CheckUnique(new[] { item });
            if (!Guid.TryParseExact(item.ArtifactId, "D", out var artifact) || artifact == Guid.Empty ||
                !Guid.TryParseExact(item.ReleaseId, "D", out var release) || release == Guid.Empty ||
                item.Version < 1 || string.IsNullOrWhiteSpace(item.Name) || item.Meta == null ||
                item.ByteLength <= 0 || item.ByteLength > ArtifactCache.MaxBytes ||
                !Regex.IsMatch(item.Sha256 ?? "", @"\A[a-f0-9]{64}\z"))
                throw new InvalidDataException("Invalid catalog entry.");
        }

        private bool Current(Item item) => !_disposed && _cache != null && !_cache.IsRevoked(item) &&
            _current.TryGetValue(item.ContainerId, out var current) && item.Matches(current);

        private void RequireCurrent(Item item)
        {
            ThrowIfDisposed();
            if (!Current(item)) throw new InvalidOperationException("Content changed or access ended. Refresh the catalog.");
        }

        private void ThrowIfDisposed()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(NebulaClient));
        }

        private void Revoke(int status, string id)
        {
            _etag = null;
            if (status == 401) { _current.Clear(); _snapshot.Clear(); }
            else { _current.Remove(id); _snapshot.Remove(id); }
            _cache?.ReconcilePublic(i => status != 401 && i.ContainerId != id);
        }

        internal async Task<InstalledContent> InstallAsync(Item item, IProgress<float> progress, CancellationToken ct)
        {
            await _gate.WaitAsync(ct);
            try
            {
                RequireCurrent(item);
                await _cache.InstallAsync(item, async (path, token) =>
                {
                    for (int attempt = 0; ; attempt++)
                    {
                        var grant = await _api.SendAsync<DownloadGrant>("POST", "/artifacts/" + item.ArtifactId + "/download",
                            new { channel = _channel, target = _target, compatibilityId = _compatibility }, ct: token);
                        RequireCurrent(item);
                        if (grant == null || grant.ArtifactId != item.ArtifactId || grant.ByteLength != item.ByteLength ||
                            grant.Sha256 != item.Sha256 || grant.ExpiresAt <= DateTimeOffset.UtcNow ||
                            !Uri.TryCreate(grant.Url, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
                            uri.UserInfo != "" || uri.Fragment != "")
                            throw new InvalidDataException("Invalid or expired download grant.");
                        try
                        {
                            await _storage.DownloadAsync(grant, path, progress, token);
                            break;
                        }
                        catch (StorageExpiredException) when (attempt == 0) { }
                    }
                }, ct, () => RequireCurrent(item));
                RequireCurrent(item);
                progress?.Report(1f);
                return new InstalledContent(this, item);
            }
            catch (NebulaException ex) when (ex.Status == 401 || ex.Status == 403 || ex.Status == 404)
            {
                Revoke(ex.Status, item.ContainerId);
                throw;
            }
            finally { _gate.Release(); }
        }

        internal async Task<NebulaSession> OpenAsync(Item item, CancellationToken ct)
        {
            RequireCurrent(item);
            if (!item.PublicOffline || _channel != "Production") await GetAsync(item.ContainerId, ct);
            RequireCurrent(item);
            var lease = await _cache.LeaseAsync(item, ct);
            await Awaitable.MainThreadAsync();
            try
            {
                RequireCurrent(item);
                ct.ThrowIfCancellationRequested();
                return NebulaSession.Open(lease.Path, item.ContainerId,
                    () => !_disposed && !_cache.IsRevoked(item) && _current.TryGetValue(item.ContainerId, out var active)
                        && (!item.PublicOffline || active.PublicOffline), lease.Close);
            }
            catch
            {
                lease.Close();
                throw;
            }
        }

        public void Dispose()
        {
            _disposed = true;
            _current.Clear();
            _snapshot.Clear();
        }
    }
}
