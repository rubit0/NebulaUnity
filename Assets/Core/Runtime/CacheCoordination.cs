using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Nebula.Runtime
{
    internal sealed partial class ArtifactCache
    {
        private long ActiveBytes => openRegistrations.Values.Where(r => IsInScope(r.Directory)).Sum(r => r.Bytes);
        internal SemaphoreSlim CatalogGate => policy.CatalogGate;

        // Entries are temporary files or expansion directories. Keep the reservation until the
        // new bytes are visible to Trim as a committed archive or a registered extraction.
        private static readonly Dictionary<string, long> inFlight = new Dictionary<string, long>();
        private readonly PublicPolicy policy;
        private static readonly Dictionary<string, WeakReference<PublicPolicy>> policies =
            new Dictionary<string, WeakReference<PublicPolicy>>();

        // Another client may have observed a promotion since this client saved its ETag.
        // On rollback the old ETag can match again, so request fresh descriptor identities.
        internal bool CanReuseSnapshot(IEnumerable<Item> items)
        {
            lock (Sync)
            {
                return !items.Any(i => policy.IsRevoked(i) || policy.IsSuperseded(i));
            }
        }

        internal bool IsRevoked(Item item)
        {
            lock (Sync)
            {
                return policy.IsRevoked(item);
            }
        }

        private bool IsInScope(string path) => Path.GetDirectoryName(path) == _root;

        private void Admit(string path, long required)
        {
            lock (Sync)
            {
                Trim(required);
                inFlight.Add(path, required);
            }
        }

        private static PublicPolicy SharedPolicy(string root)
        {
            lock (Sync)
            {
                if (policies.TryGetValue(root, out var weak) && weak.TryGetTarget(out var current))
                {
                    return current;
                }
                foreach (var dead in policies.Where(p => !p.Value.TryGetTarget(out _)).Select(p => p.Key).ToArray())
                {
                    policies.Remove(dead);
                }
                var created = new PublicPolicy();
                policies[root] = new WeakReference<PublicPolicy>(created);
                return created;
            }
        }

        private void CheckAuthorization(Item item)
        {
            policy.Watch(item);
            if (policy.IsRevoked(item))
            {
                throw new InvalidOperationException("Public access ended. Refresh the catalog.");
            }
        }
    }

    // Each live identity scope watches its own item instances. A revocation from any client
    // invalidates old public descriptors, including installers currently waiting on storage.
    // Fresh authenticated responses have new descriptor identities.
    internal sealed class PublicPolicy
    {
        private sealed class Flag
        {
            internal bool Revoked;
            internal bool Superseded;
        }

        // Serialize catalog observations across clients sharing this scope. Downloads remain independent.
        internal readonly SemaphoreSlim CatalogGate = new SemaphoreSlim(1, 1);
        private readonly List<WeakReference<Item>> observed = new List<WeakReference<Item>>();
        private readonly ConditionalWeakTable<Item, Flag> flags = new ConditionalWeakTable<Item, Flag>();

        internal void Watch(Item item, bool recovered = false)
        {
            if (!item.PublicOffline || flags.TryGetValue(item, out _))
            {
                return;
            }
            flags.Add(item, new Flag { Superseded = recovered });
            observed.Add(new WeakReference<Item>(item));
        }

        internal void Reconcile(Func<Item, bool> allow, Dictionary<string, Item> updates)
        {
            observed.RemoveAll(reference =>
            {
                if (!reference.TryGetTarget(out var item))
                {
                    return true;
                }
                var flag = flags.GetValue(item, _ => new Flag());
                if (!allow(item))
                {
                    flag.Revoked = true;
                    return true;
                }
                // Older handles can read their files without moving the offline pointer.
                // A fresh rollback is authoritative even when its version number is lower.
                if (updates != null && updates.TryGetValue(item.Address, out var current))
                {
                    flag.Superseded = !item.Matches(current);
                }
                return false;
            });
        }

        internal bool IsSuperseded(Item item) => flags.TryGetValue(item, out var flag) && flag.Superseded;

        internal bool IsRevoked(Item item) => flags.TryGetValue(item, out var flag) && flag.Revoked;
    }

    // Never hold the process-wide metadata lock across HTTP, hashing or ZIP extraction.
    // Queued installers of one digest can reuse the writer's successful verification.
    internal sealed class CacheTransfer : IDisposable
    {
        private static readonly Dictionary<string, CacheTransfer> activeTransfers = new Dictionary<string, CacheTransfer>();
        private readonly SemaphoreSlim mutex = new SemaphoreSlim(1);
        private readonly string key;
        private int count;
        internal long VerifiedLength = -1;

        private CacheTransfer(string key) => this.key = key;

        public void Dispose()
        {
            mutex.Release();
            Drop();
        }

        internal static async Task<CacheTransfer> EnterAsync(string key, CancellationToken ct)
        {
            CacheTransfer transfer;
            lock (ArtifactCache.Sync)
            {
                if (!activeTransfers.TryGetValue(key, out transfer))
                {
                    activeTransfers.Add(key, transfer = new CacheTransfer(key));
                }
                transfer.count++;
            }
            try
            {
                await transfer.mutex.WaitAsync(ct);
                return transfer;
            }
            catch
            {
                transfer.Drop();
                throw;
            }
        }

        private void Drop()
        {
            lock (ArtifactCache.Sync)
            {
                if (--count != 0)
                {
                    return;
                }
                activeTransfers.Remove(key);
                mutex.Dispose();
            }
        }
    }
}
