using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Nebula.Shared.V2;
using Unity.Loading;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Nebula.Runtime.V2
{
    /// <summary>A scoped view of a registered directory. Dispose leases before awaiting session disposal.</summary>
    public sealed class NebulaSession : IAsyncDisposable
    {
        // Registration and lifetime transitions run on Unity's main thread. A session owns its
        // authorization check and cache pin, even if other sessions share the physical directory.
        private static readonly Dictionary<string, Registration> Active = new Dictionary<string, Registration>();
        private readonly Registration registration;
        private readonly Func<bool> isAuthorized;
        private readonly Action onClosed;
        private readonly TaskCompletionSource<bool> closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        private int users;
        private bool closing;
        private bool exiting;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetRegistrations() => Active.Clear();

        private sealed class Registration
        {
            internal readonly string ContainerId;
            internal readonly string Path;
            internal readonly ContentDirectoryHandle Handle;
            internal readonly Dictionary<string, LoadableObjectId> Ids = new Dictionary<string, LoadableObjectId>();
            internal readonly Dictionary<LoadableObjectId, Slot> Slots = new Dictionary<LoadableObjectId, Slot>();
            internal int Sessions;

            internal Registration(string path, ContentDirectoryHandle handle, NebulaCatalog catalog)
            {
                ContainerId = catalog.ContainerId;
                Path = path;
                Handle = handle;
                if (catalog.Prefabs != null)
                    foreach (var entry in catalog.Prefabs) Ids.Add(entry.Key, entry.Prefab.LoadableObjectId);
                if (catalog.Assets != null)
                    foreach (var entry in catalog.Assets) Ids.Add(entry.Key, entry.Asset.LoadableObjectId);

                // Unity searches every directory in reverse order when resolving a Loadable.
                // Two unrelated keys are fine; two owners of the same exported object are not.
                var exposed = new HashSet<LoadableObjectId>(Ids.Values);
                foreach (var other in Active.Values)
                    if (exposed.Overlaps(other.Ids.Values))
                        throw new InvalidOperationException($"'{ContainerId}' and '{other.ContainerId}' export the same Unity object. Close one or assign a single owner.");
            }
        }

        private sealed class Slot
        {
            internal readonly Loadable<Object> Reference;
            private readonly TaskCompletionSource<Object> result = new TaskCompletionSource<Object>(TaskCreationOptions.RunContinuationsAsynchronously);
            internal Task<Object> Load => result.Task;
            internal int Users;

            internal Slot(LoadableObjectId id) => Reference = new Loadable<Object>(id);

            internal async Task BeginAsync()
            {
                try { result.TrySetResult(await Reference.LoadAsync()); }
                catch (Exception error) { result.TrySetException(error); }
            }
        }

        private NebulaSession(Registration registration, Func<bool> isAuthorized, Action onClosed)
        {
            this.registration = registration;
            this.isAuthorized = isAuthorized;
            this.onClosed = onClosed;
            registration.Sessions++;
        }

        internal static NebulaSession Open(string directory, string containerId, Func<bool> isAuthorized, Action onClosed = null)
        {
            if (isAuthorized == null || !isAuthorized()) throw new UnauthorizedAccessException();
            if (!Application.isPlaying) throw new InvalidOperationException("Enter Play Mode before opening a Nebula session.");
            directory = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!Directory.Exists(directory)) throw new DirectoryNotFoundException(directory);
            if (Active.TryGetValue(containerId, out var current))
            {
                if (current.Path != directory)
                    throw new InvalidOperationException($"Close the previous revision of '{containerId}' before opening this one.");
                return new NebulaSession(current, isAuthorized, onClosed);
            }

            foreach (var active in Active.Values)
                if (active.Path == directory)
                    throw new InvalidDataException("A registered directory belongs to another container.");
            var handle = ContentLoadManager.RegisterContentDirectory(directory);
            if (!handle.IsValid) throw new InvalidDataException("Unity could not register this Content Directory.");
            try
            {
                var catalogs = ContentLoadManager.GetRootAssets<NebulaCatalog>(handle);
                if (catalogs == null || catalogs.Length != 1 || !catalogs[0])
                    throw new InvalidDataException("Expected one Nebula catalog root.");
                catalogs[0].Validate(containerId);
                var registration = new Registration(directory, handle, catalogs[0]);
                if (!isAuthorized()) throw new UnauthorizedAccessException();
                Active.Add(containerId, registration);
                return new NebulaSession(registration, isAuthorized, onClosed);
            }
            catch
            {
                ContentLoadManager.UnregisterContentDirectory(handle);
                throw;
            }
        }

        private void EnsureAvailable(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (closing) throw new ObjectDisposedException(nameof(NebulaSession));
            if (!isAuthorized()) throw new UnauthorizedAccessException();
        }

        public Task<NebulaPrefab> LoadAsync(string key, CancellationToken ct = default) =>
            LoadCoreAsync<GameObject, NebulaPrefab>(key, ct, (value, release) => new NebulaPrefab(value, release));

        public Task<NebulaAsset<T>> LoadAsync<T>(string key, CancellationToken ct = default) where T : Object =>
            LoadCoreAsync<T, NebulaAsset<T>>(key, ct, (value, release) => new NebulaAsset<T>(value, release));

        private async Task<TLease> LoadCoreAsync<T, TLease>(string key, CancellationToken ct, Func<T, Action, TLease> lease)
            where T : Object
        {
            await Awaitable.MainThreadAsync();
            EnsureAvailable(ct);
            if (!registration.Ids.TryGetValue(key, out var id)) throw new KeyNotFoundException($"Unknown asset key '{key}'.");
            var first = !registration.Slots.TryGetValue(id, out var slot);
            if (first)
            {
                slot = new Slot(id);
                registration.Slots.Add(id, slot);
            }
            users++;
            slot.Users++;
            if (first) _ = slot.BeginAsync();
            try
            {
                // A cancelled caller stops waiting without cancelling the shared Unity operation.
                if (ct.CanBeCanceled && !slot.Load.IsCompleted)
                {
                    var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    using (ct.Register(() => cancelled.TrySetResult(true)))
                        await Task.WhenAny(slot.Load, cancelled.Task);
                    ct.ThrowIfCancellationRequested();
                }
                var value = await slot.Load;
                EnsureAvailable(ct);
                if (!value) throw new InvalidDataException($"Unity could not load asset '{key}'.");
                if (!(value is T typed))
                    throw new InvalidCastException($"'{key}' contains {value.GetType().Name}, expected {typeof(T).Name}.");
                return lease(typed, () => Release(id, slot));
            }
            catch
            {
                if (slot.Load.IsCompleted) Release(id, slot);
                else _ = ReleaseAfterLoadAsync(id, slot);
                throw;
            }
        }

        private async Task ReleaseAfterLoadAsync(LoadableObjectId id, Slot slot)
        {
            try { await slot.Load; }
            catch (Exception) { /* The cancelled waiter no longer observes the shared load. */ }
            Release(id, slot);
        }

        private void Release(LoadableObjectId id, Slot slot)
        {
            if (--slot.Users == 0)
            {
                registration.Slots.Remove(id);
                if (slot.Reference.Status != LoadableStatus.None) slot.Reference.Release();
            }
            users--;
            TryClose();
        }

        public async Task<NebulaInstance> InstantiateAsync(string key, Transform parent = null, CancellationToken ct = default)
        {
            await Awaitable.MainThreadAsync();
            var prefab = await LoadAsync(key, ct);
            try
            {
                EnsureAvailable(ct);
                return new NebulaInstance(Object.Instantiate(prefab.Value, parent), prefab);
            }
            catch
            {
                await prefab.DisposeAsync();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Awaitable.MainThreadAsync();
            closing = true;
            TryClose();
            await closed.Task;
        }

        private void TryClose()
        {
            if (!closing || users != 0 || exiting) return;
            exiting = true;
            try
            {
                if (--registration.Sessions == 0)
                {
                    ContentLoadManager.UnregisterContentDirectory(registration.Handle);
                    Active.Remove(registration.ContainerId);
                }
                onClosed?.Invoke();
                closed.TrySetResult(true);
            }
            catch (Exception error) { closed.TrySetException(error); }
        }
    }

    /// <summary>Retain the lease while using the asset, including any scenes or instances it owns.</summary>
    public class NebulaAsset<T> : IAsyncDisposable where T : Object
    {
        public T Value { get; private set; }
        private Action release;
        private NebulaSession owner;

        internal NebulaAsset<T> Own(NebulaSession session)
        {
            owner = session;
            return this;
        }

        internal NebulaAsset(T value, Action release)
        {
            Value = value;
            this.release = release;
        }

        public async ValueTask DisposeAsync()
        {
            await Awaitable.MainThreadAsync();
            var callback = release;
            release = null;
            Value = null;
            callback?.Invoke();
            if (owner != null) await owner.DisposeAsync();
        }
    }

    public sealed class NebulaPrefab : NebulaAsset<GameObject>
    {
        internal NebulaPrefab(GameObject value, Action release) : base(value, release) { }
    }

    /// <summary>Disposes the clone before releasing its source prefab.</summary>
    public sealed class NebulaInstance : IAsyncDisposable
    {
        public GameObject Value { get; private set; }
        private readonly NebulaPrefab prefab;
        private Task destruction;

        internal NebulaInstance Own(NebulaSession session)
        {
            prefab.Own(session);
            return this;
        }

        internal NebulaInstance(GameObject value, NebulaPrefab prefab)
        {
            Value = value;
            this.prefab = prefab;
        }

        public async ValueTask DisposeAsync()
        {
            await Awaitable.MainThreadAsync();
            destruction ??= DestroyAsync();
            await destruction;
        }

        private async Task DestroyAsync()
        {
            var instance = Value;
            Value = null;
            if (instance)
            {
                if (Application.isPlaying)
                {
                    Object.Destroy(instance);
                    while (instance) await Awaitable.NextFrameAsync();
                }
                else Object.DestroyImmediate(instance);
            }
            await prefab.DisposeAsync();
        }
    }
}
