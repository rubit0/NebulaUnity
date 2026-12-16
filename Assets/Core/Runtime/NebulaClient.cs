using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Nebula.Shared;
using Newtonsoft.Json;
using UnityEngine;
using UnityEngine.Scripting;

namespace Nebula.Runtime
{
    [Preserve]
    internal class BundleDescriptor
    {
        public string ArtifactId { get; set; }
        public string Sha256 { get; set; }
        public long ByteLength { get; set; }
    }

    [Preserve]
    internal sealed class Item : BundleDescriptor
    {
        public string ContainerId { get; set; }
        public string Name { get; set; }
        public string ReleaseId { get; set; }
        public int Version { get; set; }
        public string Notes { get; set; }
        public bool PublicOffline { get; set; }

        [JsonProperty(Required = Required.Always)]
        public ContentEntry[] Entries { get; set; } = Array.Empty<ContentEntry>();

        [JsonProperty(Required = Required.Always)]
        public BundleDescriptor[] Dependencies { get; set; } = Array.Empty<BundleDescriptor>();
        internal string Address => Entries.FirstOrDefault()?.Address;
        internal long TotalBytes => ByteLength + Dependencies.Sum(d => d.ByteLength);
        public Dictionary<string, string> Meta { get; set; }

        internal IEnumerable<Item> Files()
        {
            foreach (var d in Dependencies)
            {
                yield return new Item { ArtifactId = d.ArtifactId, Sha256 = d.Sha256, ByteLength = d.ByteLength };
            }
            yield return this;
        }

        // A permission change can invalidate offline handles without changing the release or bytes.
        internal bool Matches(Item other) => other != null && other.PublicOffline == PublicOffline &&
            other.ContainerId == ContainerId && Address == other.Address &&
            Dependencies.Select(d => (d.ArtifactId, d.Sha256, d.ByteLength))
                .SequenceEqual(other.Dependencies.Select(d => (d.ArtifactId, d.Sha256, d.ByteLength))) &&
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

    /// <summary>Describes one address in a container release.</summary>
    public sealed class CatalogEntry
    {
        /// <summary>Container that controls access and release promotion for this item.</summary>
        public string ContainerId => _item.ContainerId;
        /// <summary>Container display name supplied by the server.</summary>
        public string Name => _item.Name;
        /// <summary>Publication notes for the selected release.</summary>
        public string Notes => _item.Notes;
        /// <summary>Server-assigned release number within this container.</summary>
        public int Version => _item.Version;
        /// <summary>Server identifier for the root ZIP in this release.</summary>
        public string ArtifactId => _item.ArtifactId;
        /// <summary>ZIP bytes of the root and all its dependencies.</summary>
        public long ByteLength => _item.TotalBytes;
        /// <summary>Whether this Production entry can be reopened without a server check.</summary>
        public bool PublicOffline => _item.PublicOffline;
        /// <summary>Returns whether all required files are present for the current entry.</summary>
        public bool IsInstalled => _client.IsInstalled(_item);
        /// <summary>Read-only view of the content exposed by this catalog entry.</summary>
        public IReadOnlyList<ContentInfo> Entries => Array.AsReadOnly(_item.Entries.Select(e =>
            new ContentInfo(_client, _item, e)).ToArray());
        /// <summary>Metadata supplied by the publisher. Treat values as untrusted text.</summary>
        public IReadOnlyDictionary<string, string> Meta { get; }

        private readonly NebulaClient _client;
        private readonly Item _item;

        internal CatalogEntry(NebulaClient client, Item item)
        {
            _client = client;
            _item = item;
            Meta = new ReadOnlyDictionary<string, string>(item.Meta);
        }

        /// <summary>Verifies and caches the root and dependencies without loading Unity objects.</summary>
        public Task<InstalledContent> InstallAsync(IProgress<float> progress = null, CancellationToken ct = default) =>
            _client.InstallAsync(_item, progress, ct);
    }

    /// <summary>A verified installation that can open a session while its release remains accessible.</summary>
    public sealed class InstalledContent
    {
        private readonly NebulaClient _client;
        private readonly Item _item;

        internal InstalledContent(NebulaClient client, Item item)
        {
            _client = client;
            _item = item;
        }

        /// <summary>Checks access and mounts the installed bundles for loading.</summary>
        public Task<NebulaSession> OpenAsync(CancellationToken ct = default) => _client.OpenAsync(_item, ct);
    }

    /// <summary>Scoped to one account or app, platform, player compatibility ID and release channel.</summary>
    public sealed partial class NebulaClient : IDisposable
    {
        /// <summary>Maximum cache usage in bytes, including active expansions and transfers.</summary>
        public long CacheBudgetBytes
        {
            get => _budget;
            set
            {
                if (value < 0 || value > long.MaxValue - ArtifactCache.MaxBytes)
                {
                    throw new ArgumentOutOfRangeException(nameof(value));
                }
                _budget = value;
                if (_cache != null)
                {
                    _cache.Budget = value;
                }
            }
        }
        /// <summary>Current storage usage for this client scope, or zero before initialization.</summary>
        public long CachedBytes => _cache?.StoredBytes ?? 0;

        private readonly INebulaApi _api;
        private readonly string _target, _compatibility, _channel, _root, _query;
        private readonly SemaphoreSlim _gate = new SemaphoreSlim(1);
        private readonly IArtifactDownload _storage;
        private Dictionary<string, Item> _current = new Dictionary<string, Item>();
        private string _subject, _etag;
        private Dictionary<string, Item> _snapshot = new Dictionary<string, Item>();
        private long _budget = 1L * 1024 * 1024 * 1024;
        private ArtifactCache _cache;
        private bool _isDisposed;
        private int parallelism = 4;
        private TransferPolicy policy = new TransferPolicy();

        /// <summary>Creates a client for one identity, compatibility version, channel and target.</summary>
        public NebulaClient(string endpoint, string appKey, string compatibilityId,
            Channel channel = Channel.Production, string target = null)
            : this(PublicApi(endpoint, appKey, channel), compatibilityId, channel, target)
            {
            }

        /// <summary>Creates a client for one identity, compatibility version, channel and target.</summary>
        public NebulaClient(INebulaApi api, string compatibilityId, Channel channel = Channel.Production, string target = null)
            : this(api, compatibilityId, channel, target, DefaultRoot(), new ArtifactDownload())
            {
            }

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
            {
                throw new ArgumentException("Invalid Nebula channel, target or compatibility ID.");
            }
            _query = $"?channel={_channel}&target={_target}&compatibilityId={_compatibility}";
        }

        /// <summary>Uses settings and an optional session for the same endpoint. Defaults to public App access.</summary>
        public static NebulaClient Create(NebulaSettings settings, NebulaApi session = null, string target = null)
        {
            if (!settings)
            {
                throw new ArgumentNullException(nameof(settings));
            }
            settings.ValidateLimits();
            var api = session ?? PublicApi(settings.Endpoint, settings.PublicAppKey?.Trim(), settings.Channel);
            if (session != null && session.Endpoint != NebulaApi.NormalizeEndpoint(settings.Endpoint))
            {
                throw new ArgumentException("Session and settings must use the same endpoint.");
            }
            if (api.PublicCacheScope != null && settings.Channel != Channel.Production)
            {
                throw new ArgumentException("App keys can only read Production.");
            }
            var policy = new TransferPolicy(settings.RequestTimeoutSeconds, settings.RetryAttempts, settings.Logging);
            var client = new NebulaClient(api, settings.ContentCompatibilityVersion?.Trim(), settings.Channel,
                target, DefaultRoot(), new ArtifactDownload(policy.Timeout))
            {
                CacheBudgetBytes = settings.CacheSizeMiB * 1024L * 1024,
                parallelism = settings.ConcurrentDownloads,
                policy = policy
            };
            api.Policy = policy;
            return client;
        }

        /// <summary>Restores eligible local installations and establishes the cache scope on first use.</summary>
        public async Task InitializeAsync(CancellationToken ct = default)
        {
            await _gate.WaitAsync(ct);
            try
            {
                ThrowIfDisposed();
                if (_cache != null)
                {
                    return;
                }
                var api = _api as NebulaApi;
                _subject = api?.Player == null ? api?.PublicCacheScope : await api.Player.BootstrapAsync(_root, ct);
                ThrowIfDisposed();
                if (_subject == null)
                {
                    var me = await _api.SendAsync<IdentityView>("GET", "/me", ct: ct);
                    ThrowIfDisposed();
                    if (string.IsNullOrWhiteSpace(me?.SubjectId))
                    {
                        throw new InvalidDataException("Missing Nebula identity.");
                    }
                    _subject = me.SubjectId;
                }
                var scope = JsonConvert.SerializeObject(new[] { "bundles", _api.Endpoint, _subject, _channel, _target, _compatibility });
                var cache = new ArtifactCache(Path.Combine(_root, ArtifactCache.Digest(Encoding.UTF8.GetBytes(scope))))
                { Budget = CacheBudgetBytes };
                var installed = await cache.RecoverAsync(ct);
                ThrowIfDisposed();
                if (_channel == "Production")
                {
                    CheckUnique(installed);
                    _current = installed.ToDictionary(i => i.Address);
                    _snapshot = new Dictionary<string, Item>(_current);
                }
                _cache = cache;
            }
            finally
            {
                _gate.Release();
            }
        }

        /// <summary>Refreshes the full catalog and reconciles withdrawn public installations.</summary>
        public async Task<IReadOnlyDictionary<string, CatalogEntry>> RefreshAsync(CancellationToken ct = default)
        {
            await InitializeAsync(ct);
            using var observation = await ObserveAsync(ct);
            return await RefreshObservedAsync(ct);
        }

        /// <summary>Refreshes one container and returns its entries keyed by address.</summary>
        public async Task<IReadOnlyDictionary<string, CatalogEntry>> GetContainerAsync(string containerId, CancellationToken ct = default)
        {
            ValidateId(containerId);
            await InitializeAsync(ct);
            using var observation = await ObserveAsync(ct);
            try
            {
                ThrowIfDisposed();
                var response = await _api.SendAsync<Snapshot>("GET", "/catalog/" + containerId + _query, ct: ct);
                ThrowIfDisposed();
                if (response?.Items == null)
                {
                    throw new InvalidDataException("Missing container items.");
                }
                var items = response.Items.Where(i => !IsAddressless(i)).ToArray();
                var next = _current.Where(p => p.Value.ContainerId != containerId).ToDictionary(p => p.Key, p => p.Value);
                foreach (var item in items)
                {
                    Validate(item);
                    if (item.ContainerId != containerId || item.PublicOffline && _channel != "Production" ||
                        !next.TryAdd(item.Address, item))
                    {
                        throw new InvalidDataException("Unexpected container, address or offline scope.");
                    }
                }
                CheckUnique(next.Values);
                if (!IsConsistent(items))
                {
                    throw new InvalidDataException("Mixed container revisions.");
                }
                _cache.ReconcilePublic(i => i.ContainerId != containerId ||
                    next.TryGetValue(i.Address, out var current) && current.ContainerId == containerId && current.PublicOffline,
                    items);
                _etag = null;
                _current = next;
                return items.ToDictionary(i => i.Address, i => new CatalogEntry(this, i));
            }
            catch (NebulaException ex) when (ex.Status == 401 || ex.Status == 403 || ex.Status == 404)
            {
                Revoke(ex.Status, containerId);
                throw;
            }
        }

        /// <summary>Ends client access. Release active instances and leases first.</summary>
        public void Dispose()
        {
            _isDisposed = true;
            _current.Clear();
            _snapshot.Clear();
        }

        internal static string DefaultRoot()
        {
#if UNITY_EDITOR
            return Path.GetFullPath("Library/Nebula/Cache");
#else
            return Path.Combine(Application.persistentDataPath, "Nebula");
#endif
        }

        internal static void Validate(Item item)
        {
            ValidateId(item?.ContainerId);
            if (item.Entries == null || item.Entries.Length != 1 || item.Dependencies == null || item.Dependencies.Any(d => d == null) || item.Entries.Any(e => e == null))
            {
                throw new InvalidDataException("Invalid entry map.");
            }
            foreach (var e in item.Entries)
            {
                e.Validate();
            }
            var hashes = new HashSet<string>();
            var ids = new HashSet<Guid>();
            foreach (var file in item.Files())
            {
                if (!Guid.TryParseExact(file.ArtifactId, "D", out var id) || id == Guid.Empty || !ids.Add(id) ||
                    file.ByteLength <= 0 || file.ByteLength > ArtifactCache.MaxBytes ||
                    !Regex.IsMatch(file.Sha256 ?? "", @"\A[a-f0-9]{64}\z") || !hashes.Add(file.Sha256))
                {
                    throw new InvalidDataException("Invalid or repeated bundle descriptor.");
                }
            }
            if (!Guid.TryParseExact(item.ReleaseId, "D", out var release) || release == Guid.Empty ||
                item.Version < 1 || string.IsNullOrWhiteSpace(item.Name) || item.Meta == null)
            {
                throw new InvalidDataException("Invalid catalog entry.");
            }
        }

        internal async Task<InstalledContent> InstallAsync(Item item, IProgress<float> progress, CancellationToken ct,
            HashSet<string> verified = null)
        {
            await _gate.WaitAsync(ct);
            try
            {
                return await InstallLockedAsync(item, progress, ct, verified);
            }
            finally
            {
                _gate.Release();
            }
        }

        internal async Task<NebulaSession> OpenAsync(Item item, CancellationToken ct)
        {
            RequireCurrent(item);
            if (!item.PublicOffline || _channel != "Production")
            {
                await GetContainerAsync(item.ContainerId, ct);
            }
            RequireCurrent(item);
            using var reservation = _cache.Reserve(new[] { item });
            var leases = new List<(string Hash, string Path, Action Close)>();
            try
            {
                foreach (var file in item.Files())
                {
                    var lease = await _cache.LeaseAsync(file, ct);
                    leases.Add((file.Sha256, Path.Combine(lease.Path, "content"), lease.Close));
                    RequireCurrent(item);
                }
                if (item.PublicOffline)
                {
                    _cache.RecordVerified(item);
                }
                return await NebulaSession.OpenAsync(leases, item.Entries[0].Entry, () => IsCurrent(item), ct);
            }
            catch
            {
                foreach (var lease in leases)
                {
                    lease.Close();
                }
                throw;
            }
        }

        private static NebulaApi PublicApi(string endpoint, string appKey, Channel channel)
        {
            if (string.IsNullOrWhiteSpace(appKey) || !appKey.StartsWith("app_", StringComparison.Ordinal) || appKey.Length == 4)
            {
                throw new ArgumentException("Supply a public App key. For account sessions or grants pass a NebulaApi.", nameof(appKey));
            }
            if (channel != Channel.Production)
            {
                throw new ArgumentException("App keys can only read Production.", nameof(channel));
            }
            return new NebulaApi(endpoint, appKey);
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

        private async Task<IDisposable> ObserveAsync(CancellationToken ct)
        {
            await _gate.WaitAsync(ct);
            try
            {
                await _cache.CatalogGate.WaitAsync(ct);
                return new CatalogObservation(_gate, _cache.CatalogGate);
            }
            catch
            {
                _gate.Release();
                throw;
            }
        }

        // Caller holds both the client and cache-scope catalog gates.
        private async Task<IReadOnlyDictionary<string, CatalogEntry>> RefreshObservedAsync(CancellationToken ct)
        {
            try
            {
                ThrowIfDisposed();
                Snapshot result;
                string newTag = null;
                if (_api is IConditionalNebulaApi conditional)
                {
                    if (_etag != null && !_cache.CanReuseSnapshot(_snapshot.Values))
                    {
                        _etag = null;
                    }
                    var response = await conditional.GetAsync<Snapshot>("/catalog" + _query, _etag, ct);
                    ThrowIfDisposed();
                    if (response.NotModified)
                    {
                        if (_etag == null)
                        {
                            throw new InvalidDataException("No known snapshot for this ETag.");
                        }
                        return Catalog;
                    }
                    result = response.Value;
                    newTag = response.ETag;
                }
                else
                {
                    result = await _api.SendAsync<Snapshot>("GET", "/catalog" + _query, ct: ct);
                }
                ThrowIfDisposed();
                if (result?.Items == null || !result.Complete || result.Target != _target ||
                    result.Channel != _channel || result.CompatibilityId != _compatibility)
                {
                    throw new InvalidDataException("Incomplete catalog or mismatched scope.");
                }
                var next = new Dictionary<string, Item>();

                foreach (var item in result.Items)
                {
                    if (IsAddressless(item))
                    {
                        continue;
                    }
                    Validate(item);
                    if (!next.TryAdd(item.Address, item))
                    {
                        throw new InvalidDataException("Duplicate address.");
                    }
                    if (item.PublicOffline && _channel != "Production")
                    {
                        throw new InvalidDataException("Invalid offline scope.");
                    }
                }
                CheckUnique(next.Values);
                if (!IsConsistent(next.Values))
                {
                    throw new InvalidDataException("Mixed releases in catalog.");
                }
                _cache.ReconcilePublic(i => next.TryGetValue(i.Address, out var item) && i.ContainerId == item.ContainerId && item.PublicOffline, next.Values);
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
        }

        // Older deployments can still list releases with no addressable roots.
        private static bool IsAddressless(Item item) => item?.Entries?.Length == 0;

        private static void ValidateId(string id)
        {
            if (!Regex.IsMatch(id ?? "", @"\A[A-Za-z0-9_-]{1,128}\z"))
            {
                throw new InvalidDataException("Invalid container ID.");
            }
        }

        private bool IsCurrent(Item item) => !_isDisposed && _cache != null && !_cache.IsRevoked(item) &&
            _current.TryGetValue(item.Address, out var current) && item.Matches(current);

        private void RequireCurrent(Item item)
        {
            ThrowIfDisposed();
            if (!IsCurrent(item))
            {
                throw new InvalidOperationException("Content changed or access ended. Refresh the catalog.");
            }
        }

        private void ThrowIfDisposed()
        {
            (_api as NebulaApi)?.Player?.CheckAccount();
            if (_isDisposed)
            {
                throw new ObjectDisposedException(nameof(NebulaClient));
            }
        }

        private void Revoke(int status, string id)
        {
            _etag = null;
            if (status == 401)
            {
                _current.Clear();
                _snapshot.Clear();
            }
            else
            {
                foreach (var map in new[] { _current, _snapshot })
                {
                    foreach (var entry in map.Values.Where(i => i.ContainerId == id).ToArray())
                    {
                        map.Remove(entry.Address);
                    }
                }
            }
            _cache?.ReconcilePublic(i => status != 401 && i.ContainerId != id);
        }

        private async Task<InstalledContent> InstallLockedAsync(Item item, IProgress<float> progress,
            CancellationToken ct, HashSet<string> verified)
        {
            try
            {
                RequireCurrent(item);
                using var reservation = _cache.Reserve(new[] { item });
                foreach (var file in item.Files())
                {
                    // A batch reservation pins files already verified for a previous root.
                    if (file != item && verified?.Contains(file.Sha256) == true)
                    {
                        continue;
                    }
                    await _cache.InstallAsync(file, async (path, token) =>
                    {
                        bool renewed = false;
                        int attempt = 0;
                        while (true)
                        {
                            RequireCurrent(item);
                            var grant = await _api.SendAsync<DownloadGrant>("POST", "/artifacts/" + file.ArtifactId + "/download",
                                new { channel = _channel, target = _target, compatibilityId = _compatibility }, ct: token);
                            RequireCurrent(item);
                            if (grant == null || grant.ArtifactId != file.ArtifactId || grant.ByteLength != file.ByteLength ||
                                grant.Sha256 != file.Sha256 || grant.ExpiresAt <= DateTimeOffset.UtcNow ||
                                !Uri.TryCreate(grant.Url, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
                                uri.UserInfo != "" || uri.Fragment != "")
                            {
                                throw new InvalidDataException("Invalid or expired download grant.");
                            }
                            try
                            {
                                await _storage.DownloadAsync(grant, path, progress, token);
                                break;
                            }
                            catch (StorageExpiredException) when (!renewed)
                            {
                                renewed = true;
                            }
                            catch (TransferException ex) when (policy.CanRetry(attempt, ex.Status, ex.After))
                            {
                                await policy.WaitAsync(attempt++, ex.After, token);
                            }
                        }
                    }, ct, () => RequireCurrent(item));
                    verified?.Add(file.Sha256);
                }
                RequireCurrent(item);
                progress?.Report(1f);
                return new InstalledContent(this, item);
            }
            catch (NebulaException ex) when (ex.Status == 409 && ex.Code == "staleArtifact")
            {
                // A channel moved while we were installing. Preserve the previous working installation.
                _etag = null;
                _current.Remove(item.Address);
                throw;
            }
            catch (NebulaException ex) when (item.PublicOffline && (ex.Status == 403 || ex.Status == 404))
            {
                // Older servers also deny grants for retired artifacts. Confirm the scope
                // before discarding unrelated public installations. Fail closed if unavailable.
                _etag = null;
                try
                {
                    await _cache.CatalogGate.WaitAsync(ct);
                    try
                    {
                        await RefreshObservedAsync(ct);
                    }
                    finally
                    {
                        _cache.CatalogGate.Release();
                    }
                }
                catch
                {
                    Revoke(ex.Status, item.ContainerId);
                    throw;
                }
                if (_current.TryGetValue(item.Address, out var current) && current.Matches(item))
                {
                    _etag = null;
                    _current.Remove(item.Address);
                    _snapshot.Remove(item.Address);
                    _cache.ReconcilePublic(i => i.Address != item.Address);
                }
                throw;
            }
            catch (NebulaException ex) when (ex.Status == 401 || ex.Status == 403 || ex.Status == 404)
            {
                Revoke(ex.Status, item.ContainerId);
                throw;
            }
        }
    }

    internal sealed class CatalogObservation : IDisposable
    {
        private readonly SemaphoreSlim client, scope;

        internal CatalogObservation(SemaphoreSlim client, SemaphoreSlim scope) => (this.client, this.scope) = (client, scope);

        public void Dispose()
        {
            scope.Release();
            client.Release();
        }
    }
}
