using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;

namespace Nebula.Runtime
{
    /// <summary>The cache cannot admit the requested files without removing active or retained content.</summary>
    public sealed class InsufficientStorageException : IOException
    {
        /// <summary>Bytes needed for the pending cache operation.</summary>
        public long RequiredBytes { get; }
        /// <summary>Bytes available after eligible files have been evicted.</summary>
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
        public string[] Digests { get; set; } = Array.Empty<string>();
        public DateTimeOffset? Expires { get; set; }
    }

    internal sealed class LocalCatalog
    {
        public int Schema { get; set; } = 1;
        public Dictionary<string, Item> Public { get; set; } = new Dictionary<string, Item>();
        public Dictionary<string, Retention> Sets { get; set; } = new Dictionary<string, Retention>();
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

        private string IndexPath => Path.Combine(_root, "local.json");
        internal long Budget { get; set; } = 1L * 1024 * 1024 * 1024;
        internal long StoredBytes
        {
            get
            {
                lock (Sync)
                {
                    return new DirectoryInfo(_root).EnumerateFiles("*.zip").Sum(f => f.Length) + ActiveBytes;
                }
            }
        }

        // Clients for the same scope share extraction and lifetime. Unity operations enter on its main thread.
        private static readonly Dictionary<string, Registration> openRegistrations = new Dictionary<string, Registration>();
        internal static readonly object Sync = new object();
        internal Func<DateTimeOffset> Now = () => DateTimeOffset.UtcNow;
        internal static readonly Dictionary<string, int> Pending = new Dictionary<string, int>();

        internal bool Has(Item item) => item.Files().All(HasFile);

        internal bool HasFile(Item item)
        {
            var file = new FileInfo(FileFor(item));
            return file.Exists && file.Length == item.ByteLength;
        }

        internal Task<Item[]> RecoverAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            lock (Sync)
            {
                foreach (var staging in Directory.EnumerateFiles(_root, "*.zip.partial"))
                {
                    if (!inFlight.ContainsKey(staging))
                    {
                        File.Delete(staging);
                    }
                }
                File.Delete(IndexPath + ".tmp");
                foreach (var folder in Directory.EnumerateDirectories(_root, "open-*"))
                {
                    if (Guid.TryParseExact(Path.GetFileName(folder).Substring(5), "N", out _) &&
                        !inFlight.ContainsKey(folder) && !openRegistrations.Values.Any(r => r.Directory == folder))
                    {
                        Directory.Delete(folder, true);
                    }
                }
                var state = Read();
                var installed = state.Public.Select(p =>
                {
                    if (p.Value?.PublicOffline != true || p.Key != p.Value.Address)
                    {
                        throw new InvalidDataException("Invalid public installation index.");
                    }
                    NebulaClient.Validate(p.Value);
                    return p.Value;
                }).Where(Has).ToArray();
                foreach (var item in installed)
                {
                    policy.Watch(item, recovered: true);
                }
                return Task.FromResult(installed);
            }
        }

        internal void ReconcilePublic(Func<Item, bool> allow, IEnumerable<Item> observed = null)
        {
            lock (Sync)
            {
                var updates = observed?.ToDictionary(i => i.Address);
                policy.Reconcile(allow, updates);
                if (updates != null)
                {
                    foreach (var item in updates.Values)
                    {
                        policy.Watch(item);
                    }
                }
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
                        previous.Matches(item) && !HasSameMetadata(previous, item))
                    {
                        // Container edits can leave the release and all file descriptors intact.
                        state.Public[item.Address] = item;
                        changed = true;
                    }
                }
                if (changed)
                {
                    Save(state);
                }
            }
        }

        internal void RecordVerified(Item item)
        {
            lock (Sync)
            {
                CheckAuthorization(item);
                if (policy.IsSuperseded(item))
                {
                    return;
                }
                var state = Read();
                if (state.Public.TryGetValue(item.Address, out var previous) && previous.Matches(item))
                {
                    return;
                }
                state.Public[item.Address] = item;
                Save(state);
            }
        }

        internal static void ValidateRetentionName(string name)
        {
            if (string.IsNullOrWhiteSpace(name) || name.Length > 128)
            {
                throw new ArgumentException("Supply a retention name up to 128 characters.");
            }
        }

        internal void SetRetention(string name, IEnumerable<Item> items, DateTimeOffset? expires)
        {
            ValidateRetentionName(name);
            lock (Sync)
            {
                var state = Read();
                var hashes = items.SelectMany(i => i.Files()).Select(item =>
                {
                    if (!Has(item))
                    {
                        throw new InvalidOperationException("Download the package before retaining it.");
                    }
                    return item.Sha256;
                }).Distinct().ToArray();
                if (hashes.Length == 0 || expires <= Now())
                {
                    state.Sets.Remove(name);
                }
                else
                {
                    state.Sets[name] = new Retention { Digests = hashes, Expires = expires };
                }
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
                    foreach (var file in item.Files())
                    {
                        paths.Add(FileFor(file));
                    }
                    // A failed update must leave the previous offline pointer usable.
                    if (item.ContainerId != null && item.PublicOffline &&
                        (state ??= Read()).Public.TryGetValue(item.Address, out var previous))
                    {
                        foreach (var file in previous.Files())
                        {
                            paths.Add(FileFor(file));
                        }
                    }
                }
                return new CacheReservation(paths.ToArray());
            }
        }

        // Never evict active or retained revisions. Decide feasibility before removing any files.
        internal long Trim(long required, bool all = false)
        {
            lock (Sync)
            {
                var state = Read();
                var expired = state.Sets.Where(p => p.Value.Expires <= Now()).ToArray();
                var lowPriority = new HashSet<string>(expired.SelectMany(p => p.Value.Digests));
                foreach (var p in expired)
                {
                    state.Sets.Remove(p.Key);
                }
                var retained = new HashSet<string>(state.Sets.Values.SelectMany(s => s.Digests));
                var files = new DirectoryInfo(_root).GetFiles("*.zip");
                var total = files.Sum(f => f.Length) + ActiveBytes +
                    inFlight.Where(p => IsInScope(p.Key)).Sum(p => p.Value);
                // Other scopes share device storage. Conservatively allow for their writes too.
                var free = Math.Max(0, FreeBytes() - inFlight.Values.Sum());
                var candidates = files.Where(f => !openRegistrations.ContainsKey(f.FullName) && !Pending.ContainsKey(f.FullName) &&
                    !retained.Contains(Path.GetFileNameWithoutExtension(f.Name)))
                    .OrderByDescending(f => lowPriority.Contains(Path.GetFileNameWithoutExtension(f.Name)))
                    .ThenBy(f => f.LastWriteTimeUtc).ToArray();
                long reclaimable = candidates.Sum(f => f.Length);
                long available = Math.Max(0, Math.Min(Budget - total, free) + reclaimable);
                if (required > available)
                {
                    throw new InsufficientStorageException(required, available);
                }
                long freed = 0;
                long needed = all ? reclaimable : Math.Max(total + required - Budget, required - free);
                foreach (var file in candidates)
                {
                    if (freed >= needed)
                    {
                        break;
                    }
                    freed += file.Length;
                    file.Delete();
                }
                if (expired.Length != 0 || freed != 0)
                {
                    foreach (var id in state.Public.Where(p => !Has(p.Value)).Select(p => p.Key).ToArray())
                    {
                        state.Public.Remove(id);
                    }
                    Save(state);
                }
                return freed;
            }
        }

        internal async Task<(string Path, Action Close)> LeaseAsync(Item item, CancellationToken ct)
        {
            var key = FileFor(item);
            using var pending = Reserve(new[] { item });
            using var transfer = await CacheTransfer.EnterAsync(key, ct);
            lock (Sync)
            {
                CheckAuthorization(item);
                if (openRegistrations.TryGetValue(key, out var registration))
                {
                    if (registration.ArchiveLength != item.ByteLength)
                    {
                        throw new InvalidDataException("Conflicting lengths for the same digest.");
                    }
                    registration.Count++;
                    return (registration.Directory, Closer(key));
                }
            }
            var directory = await ExtractAsync(item, ct, true);
            return (directory, Closer(key));
        }

        private string FileFor(Item item) => Path.Combine(_root, item.Sha256 + ".zip");

        private LocalCatalog Read()
        {
            if (!File.Exists(IndexPath))
            {
                return new LocalCatalog();
            }
            try
            {
                var state = JsonConvert.DeserializeObject<LocalCatalog>(File.ReadAllText(IndexPath));
                if (state?.Schema != 1 || state.Public == null || state.Sets == null ||
                    state.Sets.Any(p => p.Value?.Digests == null))
                {
                    throw new InvalidDataException("Invalid local Nebula index.");
                }
                return state;
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException("Could not read the local Nebula index.", ex);
            }
        }

        private void Save(LocalCatalog state)
        {
            var temp = IndexPath + ".tmp";
            try
            {
                File.WriteAllText(temp, JsonConvert.SerializeObject(state));
                if (File.Exists(IndexPath))
                {
                    File.Replace(temp, IndexPath, null);
                }
                else
                {
                    File.Move(temp, IndexPath);
                }
            }
            finally
            {
                File.Delete(temp);
            }
        }

        private static bool HasSameMetadata(Item previous, Item current) =>
            previous.Name == current.Name && previous.Notes == current.Notes &&
            previous.Meta != null && previous.Meta.Count == current.Meta.Count &&
            previous.Meta.All(p => current.Meta.TryGetValue(p.Key, out var value) && value == p.Value);

        private void Record(Item item)
        {
            if (item.PublicOffline && item.ContainerId != null)
            {
                RecordVerified(item);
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
                ex is NotSupportedException || ex is UnauthorizedAccessException)
            {
                return long.MaxValue;
            }
        }

        private static Action Closer(string key)
        {
            int released = 0;
            return () =>
            {
                if (Interlocked.Exchange(ref released, 1) == 0)
                {
                    Release(key);
                }
            };
        }

        private static void Release(string key)
        {
            lock (Sync)
            {
                var registration = openRegistrations[key];
                if (--registration.Count != 0)
                {
                    return;
                }
                openRegistrations.Remove(key);
                if (Directory.Exists(registration.Directory))
                {
                    Directory.Delete(registration.Directory, true);
                }
            }
        }
    }

    internal sealed class CacheReservation : IDisposable
    {
        private readonly string[] _paths;

        internal CacheReservation(string[] paths)
        {
            _paths = paths;
            lock (ArtifactCache.Sync)
            {
                foreach (var path in _paths)
                {
                    ArtifactCache.Pending.TryGetValue(path, out var count);
                    ArtifactCache.Pending[path] = count + 1;
                }
            }
        }

        public void Dispose()
        {
            lock (ArtifactCache.Sync)
            {
                foreach (var path in _paths)
                {
                    if (--ArtifactCache.Pending[path] == 0)
                    {
                        ArtifactCache.Pending.Remove(path);
                    }
                }
            }
        }
    }
}
