using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nebula.Shared;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Nebula.Runtime
{
    internal sealed class Resolution
    {
        public Item[] Items { get; set; }
        public string[] Missing { get; set; }
    }

    /// <summary>A logical entry. Downloads include the root and its shared dependencies.</summary>
    public sealed class ContentInfo
    {
        /// <summary>Stable address used to resolve this item across releases.</summary>
        public string Address { get; }
        /// <summary>Unity load key inside the root bundle.</summary>
        public string Entry { get; }
        /// <summary>Optional application-defined label for filtering content.</summary>
        public string Kind { get; }
        /// <summary>Application labels associated with this entry.</summary>
        public IReadOnlyList<string> Tags { get; }
        /// <summary>Metadata supplied by the publisher. Treat values as untrusted text.</summary>
        public IReadOnlyDictionary<string, string> Meta { get; }
        /// <summary>Container that controls access and release promotion for this item.</summary>
        public string ContainerId => Package.ContainerId;
        /// <summary>Server identifier for the root ZIP in this release.</summary>
        public string ArtifactId => Package.ArtifactId;
        /// <summary>Total ZIP bytes for the root and its dependencies.</summary>
        public long PackageBytes => Package.TotalBytes;
        /// <summary>Returns whether all required files are present for the current entry.</summary>
        public bool IsInstalled => _owner.IsInstalled(Package);
        /// <summary>Whether this Production entry can be reopened without a server check.</summary>
        public bool PublicOffline => Package.PublicOffline;

        private readonly NebulaClient _owner;
        internal readonly Item Package;

        internal ContentInfo(NebulaClient owner, Item package, ContentEntry entry)
        {
            _owner = owner;
            Package = package;
            Address = entry.Address;
            Entry = entry.Entry;
            Kind = entry.Kind;
            Tags = Array.AsReadOnly(entry.Tags);
            Meta = new ReadOnlyDictionary<string, string>(entry.Meta);
        }

        /// <summary>Verifies and caches the root and dependencies without loading Unity objects.</summary>
        public Task<InstalledContent> InstallAsync(IProgress<float> progress = null, CancellationToken ct = default) =>
            _owner.InstallAsync(Package, progress, ct);

        /// <summary>Open this exact catalog revision. Refresh the selection if the release changed.</summary>
        public Task<ContentHandle> AcquireAsync(CancellationToken ct = default) =>
            _owner.OpenEntryAsync(this, ct);

        /// <summary>Loads the requested Unity type. Dispose the returned lease after its last use.</summary>
        public async Task<NebulaAsset<T>> LoadAsync<T>(CancellationToken ct = default) where T : Object =>
            await NebulaClient.LoadOwnedAsync<T>(await AcquireAsync(ct), ct);

        /// <summary>Spawns a prefab and keeps its dependencies alive until the instance is disposed.</summary>
        public async Task<NebulaInstance> InstantiateAsync(Transform parent = null, CancellationToken ct = default) =>
            await NebulaClient.InstantiateOwnedAsync(await AcquireAsync(ct), parent, ct);

        internal bool HasFile(Item file) => _owner.HasFile(file);
    }

    /// <summary>Results for a set of requested addresses with shared downloads counted once.</summary>
    public sealed class ContentBatch
    {
        /// <summary>Accessible entries keyed by the requested address.</summary>
        public IReadOnlyDictionary<string, ContentInfo> Found { get; }
        /// <summary>Requested identifiers that were unavailable to this identity.</summary>
        public IReadOnlyList<string> Missing { get; }
        /// <summary>Bytes still needed for the batch, counting each missing ZIP once.</summary>
        public long DownloadBytes { get; }
        /// <summary>Total bytes of distinct ZIPs in the batch, including cached files.</summary>
        public long PackageBytes { get; }

        internal readonly Item[] Packages;

        internal ContentBatch(Dictionary<string, ContentInfo> found, string[] missing)
        {
            Found = new ReadOnlyDictionary<string, ContentInfo>(found);
            Missing = Array.AsReadOnly(missing);
            Packages = found.Values.Select(i => i.Package).ToArray();
            PackageBytes = Packages.SelectMany(i => i.Files()).GroupBy(f => f.Sha256).Sum(g => g.First().ByteLength);
            DownloadBytes = found.Values.SelectMany(info => info.Package.Files().Where(f => !info.HasFile(f)))
                .GroupBy(f => f.Sha256).Sum(g => g.First().ByteLength);
        }

        internal void RequireComplete()
        {
            if (Missing.Count > 0)
            {
                throw new KeyNotFoundException("Unavailable content: " + string.Join(", ", Missing));
            }
        }
    }

    /// <summary>Retain the bundles while resolving a typed root or preparing a scene reference.</summary>
    public sealed class ContentHandle : IAsyncDisposable
    {
        /// <summary>The entry and release held open by this handle.</summary>
        public ContentInfo Info { get; }
        internal NebulaSession Session { get; }

        internal ContentHandle(ContentInfo info, NebulaSession session) => (Info, Session) = (info, session);

        /// <summary>Loads the requested Unity type. Dispose the returned lease after its last use.</summary>
        public Task<NebulaAsset<T>> LoadAsync<T>(CancellationToken ct = default) where T : Object =>
            Session.LoadAsync<T>(Info.Entry, ct);

        /// <summary>Spawns a prefab and keeps its dependencies alive until the instance is disposed.</summary>
        public Task<NebulaInstance> InstantiateAsync(Transform parent = null, CancellationToken ct = default) =>
            Session.InstantiateAsync(Info.Entry, parent, ct);

        /// <summary>Closes the handle after its dependent leases have drained.</summary>
        public ValueTask DisposeAsync() => Session.DisposeAsync();
    }

    /// <summary>Owns the typed leases for a group of preloaded addresses.</summary>
    public sealed class ContentPreload<T> : IAsyncDisposable where T : Object
    {
        /// <summary>Returns the preloaded object while this group is alive.</summary>
        public T this[string address] => _assets[address].Value;

        private readonly Dictionary<string, NebulaAsset<T>> _assets = new Dictionary<string, NebulaAsset<T>>();

        /// <summary>Releases all leases acquired for this preload.</summary>
        public async ValueTask DisposeAsync()
        {
            var leases = _assets.Values.ToArray();
            _assets.Clear();
            foreach (var lease in leases)
            {
                await lease.DisposeAsync();
            }
        }

        internal void Add(string address, NebulaAsset<T> lease) => _assets.Add(address, lease);
    }

    public sealed partial class NebulaClient
    {
        /// <summary>Complete refresh snapshot, or public local installations after cold initialization.</summary>
        public IReadOnlyDictionary<string, CatalogEntry> Catalog => new ReadOnlyDictionary<string, CatalogEntry>(
            _snapshot.ToDictionary(p => p.Key, p => new CatalogEntry(this, p.Value)));

        /// <summary>Filters the current snapshot locally by optional kind and tag.</summary>
        public IReadOnlyList<ContentInfo> Find(string kind = null, string tag = null)
        {
            ThrowIfDisposed();
            return _snapshot.Values.SelectMany(i => i.Entries.Where(e =>
                    (kind == null || e.Kind == kind) && (tag == null || e.Tags.Contains(tag)))
                .Select(e => new ContentInfo(this, i, e))).OrderBy(i => i.Address, StringComparer.Ordinal).ToArray();
        }

        /// <summary>Returns whether all required files are present for the current entry.</summary>
        public bool IsInstalled(string address) => Local(address)?.IsInstalled == true;

        /// <summary>Resolve a batch online without replacing the complete discovery snapshot.</summary>
        public async Task<ContentBatch> ResolveAsync(IEnumerable<string> addresses, CancellationToken ct = default)
        {
            var requested = Batch(addresses);
            await InitializeAsync(ct);
            using var observation = await ObserveAsync(ct);
            try
            {
                ThrowIfDisposed();
                var result = await ResolvePagesAsync(requested, ct);
                var next = new Dictionary<string, Item>(_current);
                var found = new Dictionary<string, ContentInfo>(StringComparer.Ordinal);
                var protectedContainers = new HashSet<string>();
                foreach (var item in result.Items)
                {
                    found.Add(item.Address, new ContentInfo(this, item, item.Entries[0]));
                    if (!item.PublicOffline)
                    {
                        protectedContainers.Add(item.ContainerId);
                    }
                    next[item.Address] = item;
                }
                CheckUnique(next.Values);
                // Missing addresses do not identify revoked packages. Only explicit policy
                // changes in returned items can invalidate offline access in a partial response.
                _cache.ReconcilePublic(i => !protectedContainers.Contains(i.ContainerId) &&
                    (!found.TryGetValue(i.Address, out var update) || update.ContainerId == i.ContainerId && update.PublicOffline),
                    result.Items);
                _current = next;
                _etag = null;
                return new ContentBatch(found, result.Missing);
            }
            catch (NebulaException ex) when (ex.Status == 401 || ex.Status == 403)
            {
                Revoke(401, null);
                throw;
            }
        }

        /// <summary>Estimates missing ZIP bytes without transferring bundle data.</summary>
        public Task<long> GetDownloadSizeAsync(string address, CancellationToken ct = default) =>
            GetDownloadSizeBatchAsync(new[] { address }, ct);

        /// <summary>Estimates missing ZIP bytes without transferring bundle data.</summary>
        public Task<long> GetDownloadSizeAsync(IEnumerable<string> addresses, CancellationToken ct = default) =>
            GetDownloadSizeBatchAsync(addresses, ct);

        /// <summary>Installs the requested content without opening it. Progress ranges from zero to one.</summary>
        public Task DownloadAsync(string address, IProgress<float> progress = null, CancellationToken ct = default) =>
            DownloadBatchAsync(new[] { address }, progress, ct);

        /// <summary>Installs the requested content without opening it. Progress ranges from zero to one.</summary>
        public Task DownloadAsync(IEnumerable<string> addresses, IProgress<float> progress = null, CancellationToken ct = default) =>
            DownloadBatchAsync(addresses, progress, ct);

        /// <summary>Installs content and replaces the named retention set after all downloads succeed.</summary>
        public Task RetainAsync(string name, string address, DateTimeOffset? expires = null, CancellationToken ct = default) =>
            RetainBatchAsync(name, new[] { address }, expires, ct);

        /// <summary>Installs content and replaces the named retention set after all downloads succeed.</summary>
        public Task RetainAsync(string name, IEnumerable<string> addresses, DateTimeOffset? expires = null,
            CancellationToken ct = default) =>
            RetainBatchAsync(name, addresses, expires, ct);

        /// <summary>Removes one retention reason without deleting active files.</summary>
        public async Task ReleaseRetentionAsync(string name, CancellationToken ct = default)
        {
            await InitializeAsync(ct);
            _cache.SetRetention(name, Array.Empty<Item>(), null);
        }

        /// <summary>Evicts eligible cache files and returns the number of bytes removed.</summary>
        public async Task<long> TrimAsync(bool removeAllUnpinned = false, CancellationToken ct = default)
        {
            await InitializeAsync(ct);
            return _cache.Trim(0, removeAllUnpinned);
        }

        /// <summary>Opens the current entry and its dependencies for repeated loads.</summary>
        public async Task<ContentHandle> AcquireAsync(string address, CancellationToken ct = default)
        {
            var plan = await PlanAsync(new[] { address }, ct);
            plan.RequireComplete();
            return await OpenEntryAsync(plan.Found[address], ct);
        }

        /// <summary>Loads the requested Unity type. Dispose the returned lease after its last use.</summary>
        public async Task<NebulaAsset<T>> LoadAsync<T>(string address, CancellationToken ct = default) where T : Object =>
            await LoadOwnedAsync<T>(await AcquireAsync(address, ct), ct);

        /// <summary>Spawns a prefab and keeps its dependencies alive until the instance is disposed.</summary>
        public async Task<NebulaInstance> InstantiateAsync(string address, Transform parent = null, CancellationToken ct = default)
            => await InstantiateOwnedAsync(await AcquireAsync(address, ct), parent, ct);

        /// <summary>Loads a group of addresses and returns a single owner for their leases.</summary>
        public async Task<ContentPreload<T>> PreloadAsync<T>(IEnumerable<string> addresses, CancellationToken ct = default) where T : Object
        {
            var plan = await PlanAsync(addresses, ct);
            plan.RequireComplete();
            var preload = new ContentPreload<T>();
            try
            {
                foreach (var pair in plan.Found)
                {
                    preload.Add(pair.Key, await LoadOwnedAsync<T>(await OpenEntryAsync(pair.Value, ct), ct));
                }
                return preload;
            }
            catch
            {
                await preload.DisposeAsync();
                throw;
            }
        }

        internal bool HasFile(Item file) => _cache.HasFile(file);

        internal bool IsInstalled(Item item) => IsCurrent(item) && _cache != null && _cache.Has(item);

        internal async Task<ContentHandle> OpenEntryAsync(ContentInfo info, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            RequireCurrent(info.Package);
            using var reservation = _cache.Reserve(new[] { info.Package });
            // LeaseAsync verifies on the first open and shares each bundle while leases remain.
            if (!info.IsInstalled)
            {
                await info.InstallAsync(ct: ct);
            }
            return new ContentHandle(info, await OpenAsync(info.Package, ct));
        }

        internal static async Task<NebulaAsset<T>> LoadOwnedAsync<T>(ContentHandle handle, CancellationToken ct) where T : Object
        {
            try
            {
                return (await handle.LoadAsync<T>(ct)).Own(handle.Session);
            }
            catch
            {
                await handle.DisposeAsync();
                throw;
            }
        }

        internal static async Task<NebulaInstance> InstantiateOwnedAsync(ContentHandle handle, Transform parent, CancellationToken ct)
        {
            try
            {
                return (await handle.InstantiateAsync(parent, ct)).Own(handle.Session);
            }
            catch
            {
                await handle.DisposeAsync();
                throw;
            }
        }

        private ContentInfo Local(string address)
        {
            ThrowIfDisposed();
            if (!ContentEntry.IsAddress(address))
            {
                throw new ArgumentException("Expected a stable content address.", nameof(address));
            }
            return _current.TryGetValue(address, out var item) ? new ContentInfo(this, item, item.Entries[0]) : null;
        }

        private static void CheckUnique(IEnumerable<Item> items)
        {
            var addresses = new HashSet<string>(StringComparer.Ordinal);
            var ids = new Dictionary<string, string>();
            var lengths = new Dictionary<string, long>();
            foreach (var item in items)
            {
                if (!addresses.Add(item.Address))
                {
                    throw new InvalidDataException("Ambiguous content address.");
                }
                foreach (var file in item.Files())
                {
                    if (lengths.TryGetValue(file.Sha256, out var length) && length != file.ByteLength ||
                        ids.TryGetValue(file.ArtifactId, out var hash) && hash != file.Sha256)
                    {
                        throw new InvalidDataException("Conflicting bundle descriptors.");
                    }
                    lengths[file.Sha256] = file.ByteLength;
                    ids[file.ArtifactId] = file.Sha256;
                }
            }
        }

        private static string[] Batch(IEnumerable<string> addresses)
        {
            var values = (addresses ?? throw new ArgumentNullException(nameof(addresses)))
                .Distinct(StringComparer.Ordinal).ToArray();
            if (values.Length < 1 || values.Any(a => !ContentEntry.IsAddress(a)))
            {
                throw new ArgumentException("Supply at least one valid address.", nameof(addresses));
            }
            return values;
        }

        private static bool IsConsistent(IEnumerable<Item> items)
        {
            var releases = new Dictionary<string, (string, bool)>();
            foreach (var item in items)
            {
                var revision = (item.ReleaseId, item.PublicOffline);
                if (releases.TryGetValue(item.ContainerId, out var previous) && previous != revision)
                {
                    return false;
                }
                releases[item.ContainerId] = revision;
            }
            return true;
        }

        // Keep pages private until the complete operation agrees on a release for each container.
        private async Task<Resolution> ResolvePagesAsync(string[] addresses, CancellationToken ct)
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                var items = new List<Item>();
                var missing = new List<string>();
                for (int offset = 0; offset < addresses.Length; offset += 256)
                {
                    ct.ThrowIfCancellationRequested();
                    var page = addresses.Skip(offset).Take(256).ToArray();
                    var result = await _api.SendAsync<Resolution>("POST", "/content/resolve",
                        new { channel = _channel, target = _target, compatibilityId = _compatibility, addresses = page }, ct: ct);
                    ThrowIfDisposed();
                    if (result?.Items == null || result.Missing == null)
                    {
                        throw new InvalidDataException("Incomplete resolution.");
                    }
                    var remaining = new HashSet<string>(page);
                    foreach (var item in result.Items)
                    {
                        Validate(item);
                        if (!remaining.Remove(item.Address) || item.PublicOffline && _channel != "Production")
                        {
                            throw new InvalidDataException("Unexpected item in resolution.");
                        }
                        items.Add(item);
                    }
                    foreach (var address in result.Missing)
                    {
                        if (!remaining.Remove(address))
                        {
                            throw new InvalidDataException("Unexpected missing address.");
                        }
                        missing.Add(address);
                    }
                    if (remaining.Count != 0)
                    {
                        throw new InvalidDataException("Incomplete page.");
                    }
                    // Revocations from a validated page must survive a later failure or cancellation.
                    var protectedIds = result.Items.Where(i => !i.PublicOffline).Select(i => i.ContainerId).ToHashSet();
                    if (protectedIds.Count != 0)
                    {
                        _etag = null;
                        _cache.ReconcilePublic(i => !protectedIds.Contains(i.ContainerId));
                    }
                }
                ct.ThrowIfCancellationRequested();
                if (IsConsistent(items))
                {
                    return new Resolution { Items = items.ToArray(), Missing = missing.ToArray() };
                }
                if (addresses.Length <= 256)
                {
                    throw new InvalidDataException("Mixed releases in one response.");
                }
            }
            throw new InvalidOperationException("Releases changed during lookup. Retry this batch.");
        }

        private async Task<ContentBatch> PlanAsync(IEnumerable<string> addresses, CancellationToken ct)
        {
            var requested = Batch(addresses);
            await InitializeAsync(ct);
            var found = new Dictionary<string, ContentInfo>(StringComparer.Ordinal);
            foreach (var address in requested)
            {
                var info = Local(address);
                if (info == null)
                {
                    return await ResolveAsync(requested, ct);
                }
                found.Add(address, info);
            }
            if (!IsConsistent(found.Values.Select(i => i.Package)))
            {
                return await ResolveAsync(requested, ct);
            }
            return new ContentBatch(found, Array.Empty<string>());
        }

        private async Task<long> GetDownloadSizeBatchAsync(IEnumerable<string> addresses, CancellationToken ct)
        {
            var plan = await PlanAsync(addresses, ct);
            plan.RequireComplete();
            return plan.DownloadBytes;
        }

        private async Task DownloadPlanAsync(ContentBatch plan, IProgress<float> progress, CancellationToken ct)
        {
            plan.RequireComplete();
            using var reservation = _cache.Reserve(plan.Packages);
            _cache.Trim(plan.DownloadBytes);
            long complete = 0;
            var verified = new HashSet<string>();
            var total = plan.Packages.Sum(p => p.TotalBytes);
            var packages = plan.Packages.ToArray();
            int next = 0;
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            async Task Worker()
            {
                while (next < packages.Length)
                {
                    stop.Token.ThrowIfCancellationRequested();
                    var package = packages[next++];
                    try
                    {
                        await InstallLockedAsync(package, null, stop.Token, verified);
                    }
                    catch
                    {
                        stop.Cancel();
                        throw;
                    }
                    complete += package.TotalBytes;
                    progress?.Report((float)complete / total);
                }
            }

            // Serialize catalog changes while bounded workers share the batch reservation.
            await _gate.WaitAsync(ct);
            try
            {
                await Task.WhenAll(Enumerable.Range(0, Math.Min(parallelism, packages.Length)).Select(_ => Worker()));
            }
            finally
            {
                _gate.Release();
            }
        }

        private async Task DownloadBatchAsync(IEnumerable<string> addresses, IProgress<float> progress, CancellationToken ct) =>
            await DownloadPlanAsync(await PlanAsync(addresses, ct), progress, ct);

        private async Task RetainBatchAsync(string name, IEnumerable<string> addresses, DateTimeOffset? expires, CancellationToken ct)
        {
            ArtifactCache.ValidateRetentionName(name);
            var plan = await PlanAsync(addresses, ct);
            using var reservation = _cache.Reserve(plan.Packages);
            await DownloadPlanAsync(plan, null, ct);
            _cache.SetRetention(name, plan.Packages, expires);
        }
    }
}
