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
        // Never hold the process-wide metadata lock across HTTP, hashing or ZIP extraction.
        // Queued installers of one digest can reuse the writer's successful verification.
        private sealed class Transfer : IDisposable
        {
            private static readonly Dictionary<string, Transfer> Active = new Dictionary<string, Transfer>();
            private readonly SemaphoreSlim mutex = new SemaphoreSlim(1);
            private readonly string key;
            private int count;
            internal long VerifiedLength = -1;

            private Transfer(string key) => this.key = key;

            internal static async Task<Transfer> EnterAsync(string key, CancellationToken ct)
            {
                Transfer transfer;
                lock (Sync)
                {
                    if (!Active.TryGetValue(key, out transfer)) Active.Add(key, transfer = new Transfer(key));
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
                lock (Sync)
                {
                    if (--count != 0) return;
                    Active.Remove(key);
                    mutex.Dispose();
                }
            }

            public void Dispose()
            {
                mutex.Release();
                Drop();
            }
        }

        // Entries are temporary files or expansion directories. Keep the reservation until the
        // new bytes are visible to Trim as a committed archive or a registered extraction.
        private static readonly Dictionary<string, long> InFlight = new Dictionary<string, long>();
        private bool InScope(string path) => Path.GetDirectoryName(path) == _root;
        private long ActiveBytes => Open.Values.Where(r => InScope(r.Directory)).Sum(r => r.Bytes);

        private void Admit(string path, long required)
        {
            lock (Sync)
            {
                Trim(required);
                InFlight.Add(path, required);
            }
        }

        // Each live identity scope watches its own item instances. A revocation from any client
        // invalidates old public descriptors, including installers currently waiting on storage.
        // Fresh authenticated responses have new descriptor identities.
        private sealed class PublicPolicy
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
                if (!item.PublicOffline || flags.TryGetValue(item, out _)) return;
                flags.Add(item, new Flag { Superseded = recovered });
                observed.Add(new WeakReference<Item>(item));
            }

            internal void Reconcile(Func<Item, bool> allow, Dictionary<string, Item> updates)
            {
                observed.RemoveAll(reference =>
                {
                    if (!reference.TryGetTarget(out var item)) return true;
                    var flag = flags.GetValue(item, _ => new Flag());
                    if (!allow(item))
                    {
                        flag.Revoked = true;
                        return true;
                    }
                    // Older handles can read their files without moving the offline pointer.
                    // A fresh rollback is authoritative even when its version number is lower.
                    if (updates != null && updates.TryGetValue(item.Address, out var current))
                        flag.Superseded = !item.Matches(current);
                    return false;
                });
            }

            internal bool Superseded(Item item) => flags.TryGetValue(item, out var flag) && flag.Superseded;

            internal bool IsRevoked(Item item) => flags.TryGetValue(item, out var flag) && flag.Revoked;
        }

        private readonly PublicPolicy policy;
        internal SemaphoreSlim CatalogGate => policy.CatalogGate;
        private static readonly Dictionary<string, WeakReference<PublicPolicy>> Policies =
            new Dictionary<string, WeakReference<PublicPolicy>>();

        private static PublicPolicy SharedPolicy(string root)
        {
            lock (Sync)
            {
                if (Policies.TryGetValue(root, out var weak) && weak.TryGetTarget(out var current)) return current;
                foreach (var dead in Policies.Where(p => !p.Value.TryGetTarget(out _)).Select(p => p.Key).ToArray())
                    Policies.Remove(dead);
                var created = new PublicPolicy();
                Policies[root] = new WeakReference<PublicPolicy>(created);
                return created;
            }
        }

        // Another client may have observed a promotion since this client saved its ETag.
        // On rollback the old ETag can match again, so request fresh descriptor identities.
        internal bool CanReuseSnapshot(IEnumerable<Item> items)
        {
            lock (Sync) return !items.Any(i => policy.IsRevoked(i) || policy.Superseded(i));
        }

        internal bool IsRevoked(Item item)
        {
            lock (Sync) return policy.IsRevoked(item);
        }

        private void CheckAuthorization(Item item)
        {
            policy.Watch(item);
            if (policy.IsRevoked(item))
                throw new InvalidOperationException("Public access ended. Refresh the catalog.");
        }
    }
}
