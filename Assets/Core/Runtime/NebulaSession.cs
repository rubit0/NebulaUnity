using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Nebula.Runtime
{
    /// <summary>One root and its dependencies. The main thread owns the pool and lease counts.</summary>
    public sealed class NebulaSession : IAsyncDisposable
    {
        private sealed class Mount
        {
            internal string Hash;
            internal Task<AssetBundle> Loading;
            internal Task<Object> Root;
            internal Action Close;
            internal int References;
        }

        private static readonly Dictionary<string, Mount> activeMounts = new Dictionary<string, Mount>();
        private readonly List<Mount> mounts = new List<Mount>();
        private readonly List<Action> pins = new List<Action>();
        private readonly Func<bool> isAuthorized;
        private readonly string entry;
        private readonly TaskCompletionSource<bool> closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        private int users;
        private bool isClosing, isExiting;

        private NebulaSession(string entry, Func<bool> authorized)
        {
            this.entry = entry;
            isAuthorized = authorized;
        }

        /// <summary>Loads the session's root by Unity entry key and returns a lease.</summary>
        public Task<NebulaPrefab> LoadAsync(string key, CancellationToken ct = default) =>
            LoadCoreAsync<GameObject, NebulaPrefab>(key, ct, (value, release) => new NebulaPrefab(value, release));

        /// <summary>Loads the session's root by Unity entry key and returns a lease.</summary>
        public Task<NebulaAsset<T>> LoadAsync<T>(string key, CancellationToken ct = default) where T : Object =>
            LoadCoreAsync<T, NebulaAsset<T>>(key, ct, (value, release) => new NebulaAsset<T>(value, release));

        /// <summary>Spawns a prefab and keeps its dependencies alive until the instance is disposed.</summary>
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

        /// <summary>Stops new loads and waits for outstanding leases before releasing the bundles.</summary>
        public async ValueTask DisposeAsync()
        {
            await Awaitable.MainThreadAsync();
            isClosing = true;
            TryClose();
            await closed.Task;
        }

        internal static async Task<NebulaSession> OpenAsync(List<(string Hash, string Path, Action Close)> files,
            string entry, Func<bool> authorized, CancellationToken ct)
        {
            await Awaitable.MainThreadAsync();
            if (!Application.isPlaying)
            {
                throw new InvalidOperationException("Enter Play Mode before opening a Nebula session.");
            }
            var session = new NebulaSession(entry, authorized);
            try
            {
                for (int i = 0; i < files.Count; i++)
                {
                    session.EnsureAvailable(ct);
                    var file = files[i];
                    if (!activeMounts.TryGetValue(file.Hash, out var mount))
                    {
                        mount = new Mount { Hash = file.Hash, Loading = MountAsync(file.Path), Close = file.Close };
                        activeMounts.Add(file.Hash, mount);
                        // The pool owns the first backing file until the final client releases it.
                        files[i] = (file.Hash, file.Path, () => { }
                        );
                    }
                    else
                    {
                        session.pins.Add(file.Close);
                    }
                    mount.References++;
                    session.mounts.Add(mount);
                    await mount.Loading;
                }
                session.EnsureAvailable(ct);
                return session;
            }
            catch
            {
                await session.DisposeAsync();
                throw;
            }
        }

        private static async Task<AssetBundle> MountAsync(string path)
        {
            var request = AssetBundle.LoadFromFileAsync(path);
            await request;
            return request.assetBundle ? request.assetBundle :
                throw new InvalidDataException("Unity rejected the bundle. Check the target or close a conflicting live revision.");
        }

        private static async Task<Object> LoadRootAsync(AssetBundle bundle)
        {
            var request = bundle.LoadAssetAsync<Object>("root");
            await request;
            return request.asset;
        }

        private void EnsureAvailable(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (isClosing)
            {
                throw new ObjectDisposedException(nameof(NebulaSession));
            }
            if (!isAuthorized())
            {
                throw new UnauthorizedAccessException();
            }
        }

        private async Task<TLease> LoadCoreAsync<T, TLease>(string key, CancellationToken ct, Func<T, Action, TLease> lease)
            where T : Object
        {
            await Awaitable.MainThreadAsync();
            EnsureAvailable(ct);
            if (entry != key)
            {
                throw new KeyNotFoundException($"Unknown asset key '{key}'.");
            }
            users++;
            try
            {
                var mount = mounts[mounts.Count - 1];
                var value = await (mount.Root ??= LoadRootAsync(mount.Loading.Result));
                EnsureAvailable(ct);
                if (!value)
                {
                    throw new InvalidDataException($"Unity could not load asset '{key}'.");
                }
                if (!(value is T typed))
                {
                    throw new InvalidCastException($"'{key}' contains {value.GetType().Name}, expected {typeof(T).Name}.");
                }
                return lease(typed, Release);
            }
            catch
            {
                Release();
                throw;
            }
        }

        private void Release()
        {
            users--;
            TryClose();
        }

        private void TryClose()
        {
            if (!isClosing || users != 0 || isExiting)
            {
                return;
            }
            isExiting = true;
            try
            {
                for (int i = mounts.Count - 1; i >= 0; i--)
                {
                    var mount = mounts[i];
                    if (--mount.References != 0)
                    {
                        continue;
                    }
                    activeMounts.Remove(mount.Hash);
                    if (mount.Loading.Status == TaskStatus.RanToCompletion)
                    {
                        mount.Loading.Result.Unload(true);
                    }
                    mount.Close();
                }
                mounts.Clear();
                foreach (var close in pins)
                {
                    close();
                }
                pins.Clear();
                closed.TrySetResult(true);
            }
            catch (Exception error)
            {
                closed.TrySetException(error);
            }
        }
    }

    /// <summary>Retain the lease while using the asset, including any scenes or instances it owns.</summary>
    public class NebulaAsset<T> : IAsyncDisposable where T : Object
    {
        /// <summary>The loaded Unity object. Its lifetime ends with this lease.</summary>
        public T Value { get; private set; }

        private Action release;
        private NebulaSession owner;

        internal NebulaAsset(T value, Action release)
        {
            Value = value;
            this.release = release;
        }

        /// <summary>Releases this asset and any session owned by the lease.</summary>
        public async ValueTask DisposeAsync()
        {
            await Awaitable.MainThreadAsync();
            var callback = release;
            release = null;
            Value = null;
            callback?.Invoke();
            if (owner != null)
            {
                await owner.DisposeAsync();
            }
        }

        internal NebulaAsset<T> Own(NebulaSession session)
        {
            owner = session;
            return this;
        }
    }

    /// <summary>Keeps a prefab and its shared dependencies loaded until disposal.</summary>
    public sealed class NebulaPrefab : NebulaAsset<GameObject>
    {
        internal NebulaPrefab(GameObject value, Action release) : base(value, release)
        {
        }
    }

    /// <summary>Disposes the clone before releasing its source prefab.</summary>
    public sealed class NebulaInstance : IAsyncDisposable
    {
        /// <summary>The spawned object. Keep the instance lease until this object is no longer needed.</summary>
        public GameObject Value { get; private set; }

        private readonly NebulaPrefab prefab;
        private Task destruction;

        internal NebulaInstance(GameObject value, NebulaPrefab prefab)
        {
            Value = value;
            this.prefab = prefab;
        }

        /// <summary>Destroys the spawned object before releasing its prefab lease.</summary>
        public async ValueTask DisposeAsync()
        {
            await Awaitable.MainThreadAsync();
            destruction ??= DestroyAsync();
            await destruction;
        }

        internal NebulaInstance Own(NebulaSession session)
        {
            prefab.Own(session);
            return this;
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
                    while (instance)
                    {
                        await Awaitable.NextFrameAsync();
                    }
                }
                else
                {
                    Object.DestroyImmediate(instance);
                }
            }
            await prefab.DisposeAsync();
        }
    }
}
