using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;

namespace Nebula.Runtime
{
    public sealed class InsufficientStorageException : IOException
    {
        public long RequiredBytes { get; }
        public long AvailableBytes { get; }
        internal InsufficientStorageException(long required, long available)
            : base($"Nebula needs {required} bytes, but only {available} bytes are available.")
        {
            RequiredBytes = required;
            AvailableBytes = available;
        }
    }

    internal sealed class Retention
    {
        public string[] Digests = Array.Empty<string>();
        public DateTimeOffset? Expires;
    }

    internal sealed class LocalCatalog
    {
        public int Schema = 1;
        public Dictionary<string, Item> Public = new Dictionary<string, Item>();
        public Dictionary<string, Retention> Sets = new Dictionary<string, Retention>();
    }

    internal sealed partial class ArtifactCache
    {
        private sealed class Registration
        {
            internal string Directory;
            internal int Count;
            internal long Bytes;
            internal long ArchiveLength;
        }

        // Clients for the same scope share extraction and lifetime. Unity operations enter on its main thread.
        private static readonly Dictionary<string, Registration> Open = new Dictionary<string, Registration>();
        private static readonly object Sync = new object();
        private string IndexPath => Path.Combine(_root, "local.json");
        private string FileFor(Item item) => Path.Combine(_root, item.Sha256 + ".zip");
        internal long Budget { get; set; } = 1L * 1024 * 1024 * 1024;
        internal Func<DateTimeOffset> Now = () => DateTimeOffset.UtcNow;

        internal bool Has(Item item) => item.Files().All(HasFile);

        internal bool HasFile(Item item)
        {
            var file = new FileInfo(FileFor(item));
            return file.Exists && file.Length == item.ByteLength;
        }

        private LocalCatalog Read()
        {
            if (!File.Exists(IndexPath)) return new LocalCatalog();
            try
            {
                var state = JsonConvert.DeserializeObject<LocalCatalog>(File.ReadAllText(IndexPath));
                if (state?.Schema != 1 || state.Public == null || state.Sets == null ||
                    state.Sets.Any(p => p.Value?.Digests == null)) throw new InvalidDataException("Invalid local Nebula index.");
                return state;
            }
            catch (JsonException ex) { throw new InvalidDataException("Could not read the local Nebula index.", ex); }
        }

        private void Save(LocalCatalog state)
        {
            var temp = IndexPath + ".tmp";
            try
            {
                File.WriteAllText(temp, JsonConvert.SerializeObject(state));
                if (File.Exists(IndexPath)) File.Replace(temp, IndexPath, null);
                else File.Move(temp, IndexPath);
            }
            finally { File.Delete(temp); }
        }

        internal Task<Item[]> RecoverAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            lock (Sync)
            {
                foreach (var staging in Directory.EnumerateFiles(_root, "*.zip.partial"))
                    if (!InFlight.ContainsKey(staging)) File.Delete(staging);
                File.Delete(IndexPath + ".tmp");
                foreach (var folder in Directory.EnumerateDirectories(_root, "open-*"))
                    if (Guid.TryParseExact(Path.GetFileName(folder).Substring(5), "N", out _) &&
                        !InFlight.ContainsKey(folder) && !Open.Values.Any(r => r.Directory == folder))
                        Directory.Delete(folder, true);
                var state = Read();
                var installed = state.Public.Select(p =>
                {
                    if (p.Value?.PublicOffline != true || p.Key != p.Value.Address)
                        throw new InvalidDataException("Invalid public installation index.");
                    NebulaClient.Validate(p.Value);
                    return p.Value;
                }).Where(Has).ToArray();
                foreach (var item in installed) policy.Watch(item, recovered: true);
                return Task.FromResult(installed);
            }
        }

        internal void ReconcilePublic(Func<Item,bool> allow, IEnumerable<Item> observed = null)
        {
            lock (Sync)
            {
                var updates = observed?.ToDictionary(i => i.Address);
                policy.Reconcile(allow, updates);
                if (updates != null)
                    foreach (var item in updates.Values) policy.Watch(item);
                var state = Read();
                var changed = false;
                foreach (var previous in state.Public.Values.ToArray())
                {
                    if (!allow(previous))
                    {
                        state.Public.Remove(previous.Address);
                        changed = true;
                    }
                    else if (updates != null && updates.TryGetValue(previous.Address, out var item) &&
                        previous.Matches(item) && !SameMetadata(previous, item))
                    {
                        // Container edits can leave the release and all file descriptors intact.
                        state.Public[item.Address] = item;
                        changed = true;
                    }
                }
                if (changed) Save(state);
            }
        }

        private static bool SameMetadata(Item previous, Item current) =>
            previous.Name == current.Name && previous.Notes == current.Notes &&
            previous.Meta != null && previous.Meta.Count == current.Meta.Count &&
            previous.Meta.All(p => current.Meta.TryGetValue(p.Key, out var value) && value == p.Value);

        internal void RecordVerified(Item item)
        {
            lock (Sync)
            {
                CheckAuthorization(item);
                if (policy.Superseded(item)) return;
                var state = Read();
                if (state.Public.TryGetValue(item.Address, out var previous) && previous.Matches(item)) return;
                state.Public[item.Address] = item;
                Save(state);
            }
        }

        private void Record(Item item)
        {
            if (item.PublicOffline && item.ContainerId != null) RecordVerified(item);
        }

        internal static void ValidateRetentionName(string name)
        {
            if (string.IsNullOrWhiteSpace(name) || name.Length > 128) throw new ArgumentException("Supply a retention name up to 128 characters.");
        }

        internal void SetRetention(string name, IEnumerable<Item> items, DateTimeOffset? expires)
        {
            ValidateRetentionName(name);
            lock (Sync)
            {
                var state = Read();
                var hashes = items.SelectMany(i => i.Files()).Select(item =>
                {
                    if (!Has(item)) throw new InvalidOperationException("Download the package before retaining it.");
                    return item.Sha256;
                }).Distinct().ToArray();
                if (hashes.Length == 0 || expires <= Now()) state.Sets.Remove(name);
                else state.Sets[name] = new Retention { Digests = hashes, Expires = expires };
                Save(state);
            }
        }

        internal IDisposable Reserve(IEnumerable<Item> items)
        {
            lock (Sync)
            {
                var paths = new HashSet<string>();
                LocalCatalog state = null;
                foreach (var item in items)
                {
                    foreach (var file in item.Files()) paths.Add(FileFor(file));
                    // A failed update must leave the previous offline pointer usable.
                    if (item.ContainerId != null && item.PublicOffline &&
                        (state ??= Read()).Public.TryGetValue(item.Address, out var previous))
                        foreach (var file in previous.Files()) paths.Add(FileFor(file));
                }
                return new Reservation(paths.ToArray());
            }
        }

        private sealed class Reservation : IDisposable
        {
            private readonly string[] _paths;
            internal Reservation(string[] paths)
            {
                _paths = paths;
                lock (Sync)
                    foreach (var path in _paths)
                    {
                        Pending.TryGetValue(path, out var count);
                        Pending[path] = count + 1;
                    }
            }
            public void Dispose()
            {
                lock (Sync)
                    foreach (var path in _paths)
                        if (--Pending[path] == 0) Pending.Remove(path);
            }
        }

        private static readonly Dictionary<string,int> Pending = new Dictionary<string,int>();

        internal long StoredBytes
        {
            get
            {
                lock (Sync) return new DirectoryInfo(_root).EnumerateFiles("*.zip").Sum(f => f.Length) + ActiveBytes;
            }
        }

        private long FreeBytes()
        {
            try
            {
                var root = Path.GetPathRoot(Path.GetFullPath(_root));
                return new DriveInfo(root).AvailableFreeSpace;
            }
            catch (Exception ex) when (ex is IOException || ex is ArgumentException ||
                ex is NotSupportedException || ex is UnauthorizedAccessException) { return long.MaxValue; }
        }

        // Never evict active or retained revisions. Decide feasibility before removing any files.
        internal long Trim(long required, bool all = false)
        {
            lock (Sync)
            {
                var state = Read();
                var expired = state.Sets.Where(p => p.Value.Expires <= Now()).ToArray();
                var lowPriority = new HashSet<string>(expired.SelectMany(p => p.Value.Digests));
                foreach (var p in expired) state.Sets.Remove(p.Key);
                var retained = new HashSet<string>(state.Sets.Values.SelectMany(s => s.Digests));
                var files = new DirectoryInfo(_root).GetFiles("*.zip");
                var total = files.Sum(f => f.Length) + ActiveBytes +
                    InFlight.Where(p => InScope(p.Key)).Sum(p => p.Value);
                // Other scopes share device storage. Conservatively allow for their writes too.
                var free = Math.Max(0, FreeBytes() - InFlight.Values.Sum());
                var candidates = files.Where(f => !Open.ContainsKey(f.FullName) && !Pending.ContainsKey(f.FullName) &&
                    !retained.Contains(Path.GetFileNameWithoutExtension(f.Name)))
                    .OrderByDescending(f => lowPriority.Contains(Path.GetFileNameWithoutExtension(f.Name)))
                    .ThenBy(f => f.LastWriteTimeUtc).ToArray();
                long reclaimable = candidates.Sum(f => f.Length);
                long available = Math.Max(0, Math.Min(Budget - total, free) + reclaimable);
                if (required > available) throw new InsufficientStorageException(required, available);
                long freed = 0;
                long needed = all ? reclaimable : Math.Max(total + required - Budget, required - free);
                foreach (var file in candidates)
                {
                    if (freed >= needed) break;
                    freed += file.Length;
                    file.Delete();
                }
                if (expired.Length != 0 || freed != 0)
                {
                    foreach (var id in state.Public.Where(p => !Has(p.Value)).Select(p => p.Key).ToArray())
                        state.Public.Remove(id);
                    Save(state);
                }
                return freed;
            }
        }

        internal async Task<(string Path, Action Close)> LeaseAsync(Item item, CancellationToken ct)
        {
            var key = FileFor(item);
            using var pending = Reserve(new[] { item });
            using var transfer = await Transfer.EnterAsync(key, ct);
            lock (Sync)
            {
                CheckAuthorization(item);
                if (Open.TryGetValue(key, out var registration))
                {
                    if (registration.ArchiveLength != item.ByteLength)
                        throw new InvalidDataException("Conflicting lengths for the same digest.");
                    registration.Count++;
                    return (registration.Directory, Closer(key));
                }
            }
            var directory = await ExtractAsync(item, ct, true);
            return (directory, Closer(key));
        }

        private static Action Closer(string key)
        {
            int released = 0;
            return () =>
            {
                if (Interlocked.Exchange(ref released, 1) == 0) Release(key);
            };
        }

        private static void Release(string key)
        {
            lock (Sync)
            {
                var registration = Open[key];
                if (--registration.Count != 0) return;
                Open.Remove(key);
                if (Directory.Exists(registration.Directory)) Directory.Delete(registration.Directory, true);
            }
        }
    }
}
