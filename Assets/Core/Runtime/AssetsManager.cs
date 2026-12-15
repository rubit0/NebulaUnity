using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nebula.Runtime.API;
using Nebula.Runtime.API.Dtos;
using Nebula.Runtime.Misc;
using Nebula.Shared;
using Nebula.Shared.API;
using Nebula.Shared.API.Dtos;
using UnityEngine;

namespace Nebula.Runtime
{
    /// <summary>Owns one catalog, its cache and loaded bundles. Call from the Unity main thread.</summary>
    public class AssetsManager
    {
        private readonly AssetCache _cache;
        private readonly AssetsWebservice _client;
        private readonly Func<Task<WebResponse<List<AssetDto>>>> _fetch;
        private readonly Func<string, string, Task<WebResponse>> _download;
        private readonly SemaphoreSlim _operations = new(1, 1);
        private readonly Dictionary<string, LoadedBundle> _loaded = new();
        private readonly List<AssetDto> _available = new();
        private readonly List<AssetDto> _updates = new();
        private AssetsIndex _index = new();
        private Task _initialization;
        private int _session;

        public bool IsInitialized { get; private set; }
        public bool IsAuthenticated => _client.IsAuthenticated;
        public RuntimePlatform PackagePlatform { get; }
        public IReadOnlyList<Asset> LoadedAssets => _loaded.Values.Select(b => b.Asset).ToList();
        public IReadOnlyList<Asset> LoadedAssetBundle => LoadedAssets;
        public IReadOnlyList<Asset> LocalAssets => _index.Assets;
        public IReadOnlyList<AssetDto> AvailableRemoteAssets => _available;
        public IReadOnlyList<AssetDto> UpdateableAssets => _updates;

        public AssetsManager(NebulaSettings settings) : this(settings, DefaultPlatform()) { }

        /// <summary>Override the package platform, for example when previewing a player build in the Editor.</summary>
        public AssetsManager(NebulaSettings settings, RuntimePlatform packagePlatform)
            : this(settings, packagePlatform, AssetManagementUtils.Cache, null, null) { }

        internal AssetsManager(NebulaSettings settings, RuntimePlatform platform, AssetCache cache,
            Func<Task<WebResponse<List<AssetDto>>>> fetch, Func<string, string, Task<WebResponse>> download)
        {
            if (!settings) throw new ArgumentNullException(nameof(settings));
            if (!Uri.TryCreate(settings.Endpoint, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
                throw new ArgumentException("NebulaSettings.Endpoint must be an absolute HTTP or HTTPS URL.", nameof(settings));
            _client = new AssetsWebservice(settings.Endpoint);
            _cache = cache;
            _fetch = fetch ?? _client.GetAllAssets;
            _download = download ?? AssetManagementUtils.DownloadToFile;
            PackagePlatform = platform;
        }

        private static RuntimePlatform DefaultPlatform()
        {
#if UNITY_EDITOR && UNITY_IOS
            return RuntimePlatform.IPhonePlayer;
#elif UNITY_EDITOR && UNITY_ANDROID
            return RuntimePlatform.Android;
#elif UNITY_EDITOR && UNITY_WEBGL
            return RuntimePlatform.WebGLPlayer;
#elif UNITY_EDITOR && UNITY_VISIONOS
            return RuntimePlatform.VisionOS;
#else
            return Application.platform;
#endif
        }

        /// <summary>Initialize local storage and retain the original first-run auto-fetch behavior.</summary>
        public Task Init() => InitAsync(true);

        /// <summary>Initialize once. By default network access is deferred until FetchAsync or SyncAsync.</summary>
        public Task InitAsync(bool fetchIfEmpty = false)
        {
            if (_initialization == null || _initialization.IsFaulted || _initialization.IsCanceled)
                _initialization = Initialize(fetchIfEmpty);
            return _initialization;
        }

        private async Task Initialize(bool fetchIfEmpty)
        {
            await _cache.Initialize();
            _index = await _cache.Read();
            if (fetchIfEmpty && IsAuthenticated && _index.Assets.Count == 0)
                LogFailure(await FetchCore());
            IsInitialized = true;
        }

        private void RequireInit()
        {
            if (!IsInitialized)
                throw new InvalidOperationException("Await AssetsManager.InitAsync() or Init() first.");
        }

        private async Task<T> Serialized<T>(Func<Task<T>> operation)
        {
            RequireInit();
            await _operations.WaitAsync();
            try { return await operation(); }
            finally { _operations.Release(); }
        }

        public async Task<bool> LoginUser(string email, string password) =>
            (await LoginAsync(email, password)).IsSuccess;

        /// <summary>Sign in and persist the token. The result exposes the HTTP status without returning credentials.</summary>
        public async Task<WebResponse> LoginAsync(string email, string password)
        {
            RequireInit();
            var response = await _client.Login(new LoginDto { Email = email, Password = password });
            if (response.IsSuccess) ResetCatalog();
            return new WebResponse
            {
                IsSuccess = response.IsSuccess, ErrorMessage = response.ErrorMessage, StatusCode = response.StatusCode
            };
        }

        public void LoginUser(string authToken)
        {
            RequireInit();
            _client.OverrideAuthToken(authToken);
            ResetCatalog();
        }

        public void LogoutUser()
        {
            RequireInit();
            _client.Logout();
            ResetCatalog();
        }

        private void ResetCatalog()
        {
            _session++;
            _available.Clear();
            _updates.Clear();
        }

        public bool TryGetLocalAsset(string id, out Asset asset)
        {
            asset = _index.Assets.FirstOrDefault(a => a.Id == id);
            return asset != null;
        }

        private static void LogFailure(WebResponse result)
        {
            if (!result.IsSuccess) Debug.LogError(result.ErrorMessage);
        }

        public async Task Fetch() => LogFailure(await FetchAsync());

        /// <summary>Refresh the diff. A failed request never authorizes pruning the cache.</summary>
        public Task<WebResponse> FetchAsync() => Serialized(FetchCore);

        private async Task<WebResponse> FetchCore()
        {
            if (!IsAuthenticated) return WebResponse.Failed("Sign in before fetching assets.");
            var session = _session;
            var response = await _fetch();
            if (session != _session) return WebResponse.Failed("Authentication changed during fetch.");
            if (!response.IsSuccess)
            {
                if (response.StatusCode == 401)
                {
                    _client.OverrideAuthToken(null);
                    ResetCatalog();
                }
                return new WebResponse
                {
                    ErrorMessage = response.ErrorMessage ?? "Cannot fetch assets.", StatusCode = response.StatusCode
                };
            }

            var remote = response.Content;
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (remote == null || remote.Any(a => !PackageLayout.IsBundleName(a?.Id) || !ids.Add(a.Id)))
                return WebResponse.Failed("The catalog contains missing, invalid or duplicate container IDs.");

            var local = _index.Assets.ToDictionary(a => a.Id, StringComparer.OrdinalIgnoreCase);
            var obsolete = local.Values.Where(a => !ids.Contains(a.Id)).ToList();
            var available = new List<AssetDto>();
            var updates = new List<AssetDto>();
            foreach (var dto in remote)
            {
                if (!local.TryGetValue(dto.Id, out var asset))
                    available.Add(dto);
                else if (asset.Id != dto.Id)
                    return WebResponse.Failed("Container ID changed case: " + dto.Id);
                else if (dto.Timestamp > asset.Timestamp || dto.Version != asset.Version ||
                         asset.Platform != PackagePlatform.ToString() || !_cache.HasPackage(asset.Id))
                    updates.Add(dto);
            }

            if (obsolete.Count > 0)
            {
                try
                {
                    var next = new AssetsIndex { Assets = local.Values.Where(a => ids.Contains(a.Id)).ToList() };
                    foreach (var asset in obsolete) UnloadAsset(asset);
                    await _cache.Prune(obsolete, next);
                    _index.Assets.RemoveAll(a => !ids.Contains(a.Id));
                }
                catch (Exception e) when (IsStorageError(e))
                {
                    return WebResponse.Failed("Cannot prune the cache: " + e.Message);
                }
            }

            if (session != _session) return WebResponse.Failed("Authentication changed during fetch.");
            _available.Clear();
            _available.AddRange(available);
            _updates.Clear();
            _updates.AddRange(updates);
            return new WebResponse { IsSuccess = true, StatusCode = response.StatusCode };
        }

        public async Task Sync()
        {
            var result = await SyncAsync();
            if (result.FetchError != null) Debug.LogError(result.FetchError);
            foreach (var failure in result.Failures) Debug.LogError($"{failure.Key}: {failure.Value}");
        }

        /// <summary>Fetch once, then attempt each pending package once. Failed items remain pending.</summary>
        public Task<SyncResult> SyncAsync() => Serialized(async () =>
        {
            var result = new SyncResult();
            var fetch = await FetchCore();
            if (!fetch.IsSuccess)
            {
                result.FetchError = fetch.ErrorMessage;
                return result;
            }

            var session = _session;
            foreach (var dto in _available.Concat(_updates).ToArray())
            {
                if (session != _session)
                {
                    result.FetchError = "Authentication changed during sync.";
                    break;
                }
                result.Record(dto.Id, await DownloadCore(dto));
            }
            return result;
        });

        public async Task<bool> DownloadAsset(AssetDto assetDto)
        {
            var result = await DownloadAssetAsync(assetDto);
            if (!result.IsSuccess) Debug.LogError(result.ErrorMessage);
            return result.IsSuccess;
        }

        /// <summary>On success the returned local asset is ready to pass to LoadAsset.</summary>
        public Task<WebResponse<Asset>> DownloadAssetAsync(AssetDto assetDto) =>
            Serialized(() => DownloadCore(assetDto));

        /// <summary>Check availability without downloading or changing the cache.</summary>
        public WebResponse<PackageDto> ResolvePackage(AssetDto dto)
        {
            if (!PackageLayout.IsBundleName(dto?.Id)) return WebResponse<PackageDto>.Failed("Invalid container ID.");
            var platform = PackagePlatform.ToString();
            var matches = dto.Packages?.Where(p => p?.Platform == platform).ToArray();
            if (matches == null || matches.Length == 0)
                return WebResponse<PackageDto>.Failed($"No {platform} package for {dto.Id}.");
            if (matches.Length != 1)
                return WebResponse<PackageDto>.Failed($"Multiple {platform} packages for {dto.Id}.");
            if (!Uri.TryCreate(matches[0].BlobUrl, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
                return WebResponse<PackageDto>.Failed($"Invalid {platform} package URL for {dto.Id}.");
            return WebResponse<PackageDto>.Success(matches[0]);
        }

        private async Task<WebResponse<Asset>> DownloadCore(AssetDto dto)
        {
            var package = ResolvePackage(dto);
            if (!package.IsSuccess) return WebResponse<Asset>.Failed(package.ErrorMessage);
            if (_index.Assets.Any(a => a.Id != dto.Id && string.Equals(a.Id, dto.Id, StringComparison.OrdinalIgnoreCase)))
                return WebResponse<Asset>.Failed($"Container ID changed case: {dto.Id}.");
            var session = _session;
            var asset = new Asset
            {
                Id = dto.Id, Name = dto.Name, Version = dto.Version, Timestamp = dto.Timestamp,
                Notes = dto.Notes, MetaData = dto.Meta, Platform = package.Content.Platform
            };
            var next = new AssetsIndex { Assets = new List<Asset>(_index.Assets) };
            var index = next.Assets.FindIndex(a => a.Id == asset.Id);
            if (index < 0) next.Assets.Add(asset);
            else next.Assets[index] = asset;

            WebResponse file;
            try
            {
                file = await _cache.DownloadAndInstall(asset.Id, package.Content.BlobUrl, _download,
                    next, () => UnloadAsset(asset), () => session == _session);
                if (!file.IsSuccess)
                    return new WebResponse<Asset> { ErrorMessage = file.ErrorMessage, StatusCode = file.StatusCode };
            }
            catch (Exception e) when (IsStorageError(e))
            {
                return WebResponse<Asset>.Failed($"Cannot install {asset.Id}: {e.Message}");
            }
            // Preserve references held by existing callers after a successful update.
            if (index < 0) _index.Assets.Add(asset);
            else
            {
                var current = _index.Assets[index];
                current.Name = asset.Name;
                current.Platform = asset.Platform;
                current.Version = asset.Version;
                current.Timestamp = asset.Timestamp;
                current.Notes = asset.Notes;
                current.MetaData = asset.MetaData;
                asset = current;
            }
            _available.RemoveAll(a => a.Id == asset.Id);
            _updates.RemoveAll(a => a.Id == asset.Id);
            return new WebResponse<Asset> { IsSuccess = true, Content = asset, StatusCode = file.StatusCode };
        }

        private static bool IsStorageError(Exception e) =>
            e is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException;

        public Task<AssetBundle> LoadAsset(Asset asset) => Serialized(() => LoadCore(asset));

        private async Task<AssetBundle> LoadCore(Asset asset)
        {
            if (asset == null) throw new ArgumentNullException(nameof(asset));
            if (_loaded.TryGetValue(asset.Id, out var existing)) return existing.Main;
            if (TryGetLocalAsset(asset.Id, out var current)) asset = current;
            if (asset.Platform != null && asset.Platform != PackagePlatform.ToString())
                throw new InvalidOperationException($"Download {asset.Id} for {PackagePlatform} before loading it.");
            var loaded = await LoadedBundle.Open(_cache, asset);
            _loaded.Add(asset.Id, loaded);
            return loaded.Main;
        }

        /// <summary>Load one named object. Its lifetime follows the containing bundle.</summary>
        public Task<T> LoadAssetAsync<T>(Asset asset, string name) where T : UnityEngine.Object =>
            Serialized(async () =>
            {
                if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Specify an asset name.", nameof(name));
                var bundle = await LoadCore(asset);
                var request = bundle.LoadAssetAsync<T>(name);
                await request;
                return request.asset as T ?? throw new KeyNotFoundException($"Missing {typeof(T).Name} '{name}' in {asset.Id}.");
            });

        public Task<List<GameObject>> LoadAndInstantiateAll(Asset asset) =>
            Serialized(async () => await InstantiateAll(await LoadCore(asset)));

        public async Task<List<GameObject>> InstantiateAll(AssetBundle bundle)
        {
            if (!bundle) throw new ArgumentNullException(nameof(bundle));
            var request = bundle.LoadAllAssetsAsync<GameObject>();
            await request;
            return request.allAssets.OfType<GameObject>().Select(prefab => UnityEngine.Object.Instantiate(prefab)).ToList();
        }

        public void UnloadAsset(Asset asset)
        {
            if (asset == null) throw new ArgumentNullException(nameof(asset));
            if (_loaded.Remove(asset.Id, out var loaded)) loaded.Unload();
        }

        /// <summary>Release only bundles owned by this manager, including their instantiated objects.</summary>
        public void UnloadAll()
        {
            foreach (var loaded in _loaded.Values) loaded.Unload();
            _loaded.Clear();
        }
    }
}
