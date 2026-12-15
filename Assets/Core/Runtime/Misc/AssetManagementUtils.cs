using System;
using System.IO;
using System.Threading.Tasks;
using Nebula.Shared.API;
using UnityEngine;
using UnityEngine.Networking;

namespace Nebula.Runtime.Misc
{
    public static class AssetManagementUtils
    {
        internal static AssetCache Cache => new(GetAssetsContainerPath());

        public static string GetAssetsContainerPath() => Path.Combine(
            Application.isEditor ? Path.GetDirectoryName(Application.dataPath) : Application.persistentDataPath,
            "AssetContainers");

        public static Task InitAssetContainersDirectory() => Cache.Initialize();

        public static async Task ClearAllAssets()
        {
            var cache = Cache;
            if (Directory.Exists(cache.Root)) Directory.Delete(cache.Root, true);
            await cache.Initialize();
        }

        public static AssetBundle LoadBundle(string assetId) => AssetBundle.LoadFromFile(Cache.BundlePath(assetId));

        public static Task<AssetBundle> LoadBundleAsync(string assetId, string assetBundleName = null) =>
            LoadFile(Cache.BundlePath(assetId, string.IsNullOrEmpty(assetBundleName) ? null : assetBundleName));

        internal static async Task<AssetBundle> LoadFile(string path)
        {
            if (!File.Exists(path)) throw new FileNotFoundException("Missing AssetBundle.", path);
            var request = AssetBundle.LoadFromFileAsync(path);
            await request;
            return request.assetBundle ? request.assetBundle :
                throw new InvalidDataException($"Unity could not load bundle '{Path.GetFileName(path)}'.");
        }

        public static Task StoreAssetsIndex(AssetsIndex index) => Cache.Store(index);
        public static Task<AssetsIndex> LoadAssetsIndex() => Cache.Read();
        public static void DeleteAsset(string assetId) => Cache.Delete(assetId);

        public static async Task<bool> DownloadAsset(string assetId, string blobUrl)
        {
            try
            {
                return (await Cache.DownloadAndInstall(assetId, blobUrl, DownloadToFile)).IsSuccess;
            }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
            {
                Debug.LogError($"Cannot install bundle: {e.Message}");
                return false;
            }
        }

        internal static async Task<WebResponse> DownloadToFile(string url, string path)
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            var result = await DownloadFile(url);
            if (result.IsSuccess) File.WriteAllBytes(path, result.Content);
            return new WebResponse { IsSuccess = result.IsSuccess, StatusCode = result.StatusCode, ErrorMessage = result.ErrorMessage };
#else
            var request = new UnityWebRequest(url, UnityWebRequest.kHttpVerbGET,
                new DownloadHandlerFile(path) { removeFileOnAbort = true }, null);
            return await NebulaHttp.Send(request, null);
#endif
        }

        public static async Task<WebResponse<byte[]>> DownloadFile(string url)
        {
            using var request = UnityWebRequest.Get(url);
            await request.SendWebRequest();
            var result = request.result == UnityWebRequest.Result.Success
                ? WebResponse<byte[]>.Success(request.downloadHandler.data)
                : WebResponse<byte[]>.Failed(request.error);
            result.StatusCode = request.responseCode;
            return result;
        }
    }
}
