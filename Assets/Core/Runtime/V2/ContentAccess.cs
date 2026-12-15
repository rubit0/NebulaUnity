using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nebula.Shared.V2;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Nebula.Runtime.V2
{
    internal sealed class Resolution
    {
        public Item[] Items { get; set; }
        public string[] Missing { get; set; }
    }

    /// <summary>A logical entry. Downloading any entry installs the containing artifact once.</summary>
    public sealed class ContentInfo
    {
        private readonly NebulaClient _owner;
        internal readonly Item Package;
        public string Address { get; }
        public string Entry { get; }
        public string Kind { get; }
        public IReadOnlyList<string> Tags { get; }
        public IReadOnlyDictionary<string,string> Meta { get; }
        public string ContainerId => Package.ContainerId;
        public string ArtifactId => Package.ArtifactId;
        public long PackageBytes => Package.ByteLength;
        public bool IsInstalled => _owner.IsInstalled(Package);
        public bool PublicOffline => Package.PublicOffline;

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

        public Task<InstalledContent> InstallAsync(IProgress<float> progress = null, CancellationToken ct = default) =>
            _owner.InstallAsync(Package, progress, ct);

        /// <summary>Open this exact catalog revision. Refresh the selection if the release changed.</summary>
        public Task<ContentHandle> AcquireAsync(CancellationToken ct = default) =>
            _owner.OpenEntryAsync(this, ct);

        public async Task<NebulaAsset<T>> LoadAsync<T>(CancellationToken ct = default) where T : Object =>
            await NebulaClient.LoadOwnedAsync<T>(await AcquireAsync(ct), ct);

        public async Task<NebulaInstance> InstantiateAsync(Transform parent = null, CancellationToken ct = default) =>
            await NebulaClient.InstantiateOwnedAsync(await AcquireAsync(ct), parent, ct);
    }

    public sealed class ContentBatch
    {
        public IReadOnlyDictionary<string,ContentInfo> Found { get; }
        public IReadOnlyList<string> Missing { get; }
        public long DownloadBytes { get; }
        public long PackageBytes { get; }
        internal readonly Item[] Packages;

        internal ContentBatch(Dictionary<string,ContentInfo> found, string[] missing)
        {
            Found = new ReadOnlyDictionary<string,ContentInfo>(found);
            Missing = Array.AsReadOnly(missing);
            var unique = found.Values.GroupBy(v => v.ArtifactId).Select(g => g.First()).ToArray();
            Packages = unique.Select(i => i.Package).ToArray();
            PackageBytes = unique.Sum(i => i.PackageBytes);
            // The index needs every logical artifact, but storage is keyed by ZIP digest.
            DownloadBytes = unique.Where(i => !i.IsInstalled).GroupBy(i => i.Package.Sha256)
                .Sum(group => group.First().PackageBytes);
        }

        internal void RequireComplete()
        {
            if (Missing.Count > 0) throw new KeyNotFoundException("Unavailable content: " + string.Join(", ", Missing));
        }
    }

    /// <summary>Retain the directory while resolving a typed root or preparing a scene reference.</summary>
    public sealed class ContentHandle : IAsyncDisposable
    {
        public ContentInfo Info { get; }
        internal NebulaSession Session { get; }
        internal ContentHandle(ContentInfo info, NebulaSession session) => (Info, Session) = (info, session);
        public Task<NebulaAsset<T>> LoadAsync<T>(CancellationToken ct = default) where T : Object =>
            Session.LoadAsync<T>(Info.Entry, ct);
        public Task<NebulaInstance> InstantiateAsync(Transform parent = null, CancellationToken ct = default) =>
            Session.InstantiateAsync(Info.Entry, parent, ct);
        public ValueTask DisposeAsync() => Session.DisposeAsync();
    }

    public sealed class ContentPreload<T> : IAsyncDisposable where T : Object
    {
        private readonly Dictionary<string, NebulaAsset<T>> _assets = new Dictionary<string, NebulaAsset<T>>();
        public T this[string address] => _assets[address].Value;
        internal void Add(string address, NebulaAsset<T> lease) => _assets.Add(address, lease);
        public async ValueTask DisposeAsync()
        {
            var leases = _assets.Values.ToArray();
            _assets.Clear();
            foreach (var lease in leases) await lease.DisposeAsync();
        }
    }

    public sealed partial class NebulaClient
    {
        /// <summary>Complete refresh snapshot, or public local installations after cold initialization.</summary>
        public IReadOnlyDictionary<string,CatalogEntry> Catalog => new ReadOnlyDictionary<string,CatalogEntry>(
            _snapshot.ToDictionary(p => p.Key, p => new CatalogEntry(this, p.Value)));

        public IReadOnlyList<ContentInfo> Find(string kind = null, string tag = null)
        {
            ThrowIfDisposed();
            return _snapshot.Values.SelectMany(i => i.Entries.Where(e =>
                    (kind == null || e.Kind == kind) && (tag == null || e.Tags.Contains(tag)))
                .Select(e => new ContentInfo(this, i, e))).OrderBy(i => i.Address, StringComparer.Ordinal).ToArray();
        }

        internal bool IsInstalled(Item item) => Current(item) && _cache != null && _cache.Has(item);
        public bool IsInstalled(string address) => Local(address)?.IsInstalled == true;

        private ContentInfo Local(string address)
        {
            ThrowIfDisposed();
            if (!ContentEntry.IsAddress(address)) throw new ArgumentException("Expected a stable content address.", nameof(address));
            foreach (var item in _current.Values)
            {
                var entry = item.Entries.FirstOrDefault(e => e.Address == address);
                if (entry != null) return new ContentInfo(this, item, entry);
            }
            return null;
        }

        private static void CheckUnique(IEnumerable<Item> items)
        {
            var addresses = new HashSet<string>(StringComparer.Ordinal);
            var packages = new HashSet<string>(StringComparer.Ordinal);
            var lengths = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var item in items)
            {
                if (!packages.Add(item.ArtifactId)) throw new InvalidDataException("Duplicate package.");
                if (lengths.TryGetValue(item.Sha256, out var length) && length != item.ByteLength)
                    throw new InvalidDataException("Conflicting lengths for the same digest.");
                lengths[item.Sha256] = item.ByteLength;
                foreach (var entry in item.Entries)
                    if (!addresses.Add(entry.Address)) throw new InvalidDataException("Ambiguous content address.");
            }
        }

        private static string[] Batch(IEnumerable<string> addresses)
        {
            var values = (addresses ?? throw new ArgumentNullException(nameof(addresses)))
                .Distinct(StringComparer.Ordinal).Take(257).ToArray();
            if (values.Length < 1 || values.Length > 256 || values.Any(a => !ContentEntry.IsAddress(a)))
                throw new ArgumentException("Supply 1–256 distinct valid addresses.", nameof(addresses));
            return values;
        }

        /// <summary>Resolve a batch online without replacing the complete discovery snapshot.</summary>
        public async Task<ContentBatch> ResolveAsync(IEnumerable<string> addresses, CancellationToken ct = default)
        {
            var requested = Batch(addresses);
            await InitializeAsync(ct);
            await _gate.WaitAsync(ct);
            try
            {
                ThrowIfDisposed();
                var result = await _api.SendAsync<Resolution>("POST", "/content/resolve",
                    new { channel = _channel, target = _target, compatibilityId = _compatibility, addresses = requested }, ct: ct);
                ThrowIfDisposed();
                if (result?.Items == null || result.Missing == null) throw new InvalidDataException("Incomplete resolution.");
                var next = new Dictionary<string, Item>(_current);
                var remaining = new HashSet<string>(requested, StringComparer.Ordinal);
                var found = new Dictionary<string, ContentInfo>(StringComparer.Ordinal);
                var containers = new HashSet<string>();
                foreach (var item in result.Items)
                {
                    Validate(item);
                    if (item.PublicOffline && _channel != "Production" || !containers.Add(item.ContainerId))
                        throw new InvalidDataException("Unexpected resolution scope.");
                    var matched = false;
                    foreach (var e in item.Entries)
                    {
                        if (!remaining.Remove(e.Address)) continue;
                        matched = true;
                        found.Add(e.Address, new ContentInfo(this, item, e));
                    }
                    if (!matched) throw new InvalidDataException("Resolution returned an unrelated package.");
                    next[item.ContainerId] = item;
                }
                foreach (var missing in result.Missing)
                    if (!remaining.Remove(missing)) throw new InvalidDataException("Invalid missing address list.");
                if (remaining.Count != 0) throw new InvalidDataException("Missing resolution results.");
                CheckUnique(next.Values);
                // Missing addresses do not identify revoked packages. Only explicit policy
                // changes in returned items can invalidate offline access in a partial response.
                _cache.ReconcilePublic(i => !containers.Contains(i.ContainerId) || next[i.ContainerId].PublicOffline,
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
            finally { _gate.Release(); }
        }

        private async Task<ContentBatch> PlanAsync(IEnumerable<string> addresses, CancellationToken ct)
        {
            var requested = Batch(addresses);
            await InitializeAsync(ct);
            var found = new Dictionary<string, ContentInfo>(StringComparer.Ordinal);
            foreach (var address in requested)
            {
                var info = Local(address);
                if (info == null) return await ResolveAsync(requested, ct);
                found.Add(address, info);
            }
            return new ContentBatch(found, Array.Empty<string>());
        }

        public Task<long> GetDownloadSizeAsync(string address, CancellationToken ct = default) =>
            GetDownloadSizeAsync(new[] { address }, ct);

        public async Task<long> GetDownloadSizeAsync(IEnumerable<string> addresses, CancellationToken ct = default)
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
            foreach (var package in plan.Packages)
            {
                await InstallAsync(package, null, ct);
                complete += package.ByteLength;
                progress?.Report((float)complete / plan.PackageBytes);
            }
        }

        public Task DownloadAsync(string address, IProgress<float> progress = null, CancellationToken ct = default) =>
            DownloadAsync(new[] { address }, progress, ct);

        public async Task DownloadAsync(IEnumerable<string> addresses, IProgress<float> progress = null, CancellationToken ct = default) =>
            await DownloadPlanAsync(await PlanAsync(addresses, ct), progress, ct);

        public Task RetainAsync(string name, string address, DateTimeOffset? expires = null, CancellationToken ct = default) =>
            RetainAsync(name, new[] { address }, expires, ct);

        public async Task RetainAsync(string name, IEnumerable<string> addresses, DateTimeOffset? expires = null,
            CancellationToken ct = default)
        {
            ArtifactCache.ValidateRetentionName(name);
            var plan = await PlanAsync(addresses, ct);
            using var reservation = _cache.Reserve(plan.Packages);
            await DownloadPlanAsync(plan, null, ct);
            _cache.SetRetention(name, plan.Packages, expires);
        }

        public async Task ReleaseRetentionAsync(string name, CancellationToken ct = default)
        {
            await InitializeAsync(ct);
            _cache.SetRetention(name, Array.Empty<Item>(), null);
        }

        public async Task<long> TrimAsync(bool removeAllUnpinned = false, CancellationToken ct = default)
        {
            await InitializeAsync(ct);
            return _cache.Trim(0, removeAllUnpinned);
        }

        internal async Task<ContentHandle> OpenEntryAsync(ContentInfo info, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            RequireCurrent(info.Package);
            using var reservation = _cache.Reserve(new[] { info.Package });
            // LeaseAsync verifies on the first open and shares the directory while leases remain.
            if (!info.IsInstalled) await info.InstallAsync(ct: ct);
            return new ContentHandle(info, await OpenAsync(info.Package, ct));
        }

        public async Task<ContentHandle> AcquireAsync(string address, CancellationToken ct = default)
        {
            var plan = await PlanAsync(new[] { address }, ct);
            plan.RequireComplete();
            return await OpenEntryAsync(plan.Found[address], ct);
        }

        internal static async Task<NebulaAsset<T>> LoadOwnedAsync<T>(ContentHandle handle, CancellationToken ct) where T : Object
        {
            try { return (await handle.LoadAsync<T>(ct)).Own(handle.Session); }
            catch { await handle.DisposeAsync(); throw; }
        }

        public async Task<NebulaAsset<T>> LoadAsync<T>(string address, CancellationToken ct = default) where T : Object =>
            await LoadOwnedAsync<T>(await AcquireAsync(address, ct), ct);

        public async Task<NebulaInstance> InstantiateAsync(string address, Transform parent = null, CancellationToken ct = default)
            => await InstantiateOwnedAsync(await AcquireAsync(address, ct), parent, ct);

        internal static async Task<NebulaInstance> InstantiateOwnedAsync(ContentHandle handle, Transform parent, CancellationToken ct)
        {
            try { return (await handle.InstantiateAsync(parent, ct)).Own(handle.Session); }
            catch { await handle.DisposeAsync(); throw; }
        }

        public async Task<ContentPreload<T>> PreloadAsync<T>(IEnumerable<string> addresses, CancellationToken ct = default) where T : Object
        {
            var plan = await PlanAsync(addresses, ct);
            plan.RequireComplete();
            var preload = new ContentPreload<T>();
            try
            {
                foreach (var pair in plan.Found)
                    preload.Add(pair.Key, await LoadOwnedAsync<T>(await OpenEntryAsync(pair.Value, ct), ct));
                return preload;
            }
            catch { await preload.DisposeAsync(); throw; }
        }
    }
}
