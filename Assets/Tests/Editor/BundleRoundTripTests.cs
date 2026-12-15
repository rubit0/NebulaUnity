using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Nebula.Editor;
using Nebula.Runtime;
using Nebula.Runtime.Misc;
using Nebula.Shared;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Nebula.Tests
{
    // Requires an installed player module. No remote credentials, API calls or shared cache.
    public class BundleRoundTripTests
    {
        [Test, Explicit("Builds AssetBundles for the active player target.")]
        public async Task BuildInstallLoadAndUnload()
        {
            var target = EditorUserBuildSettings.activeBuildTarget;
            var platform = NebulaPackageBuilder.GetPlatform(target);
            var id = "nebula" + Guid.NewGuid().ToString("N");
            var dependency = id + ".shared";
            var cache = new AssetCache(Path.Combine(Application.temporaryCachePath, id));
            var settings = ScriptableObject.CreateInstance<NebulaSettings>();
            settings.Endpoint = "https://nebula.invalid";
            var manager = new AssetsManager(settings, platform, cache, null, null);
            try
            {
                await manager.InitAsync();
                var archive = Path.Combine(cache.Root, "test.zip");
                // Stable fixtures avoid racing Unity Search while it indexes transient assets.
                var builds = new[]
                {
                    new AssetBundleBuild { assetBundleName = id, assetNames = new[] { "Assets/Tests/Fixtures/Demo.txt" } },
                    new AssetBundleBuild { assetBundleName = dependency, assetNames = new[] { "Assets/Tests/Fixtures/Shared.txt" } }
                };
                NebulaPackageBuilder.BuildBundles(builds, target, archive);
                await cache.Install(id, archive);
                var asset = new Asset { Id = id, Platform = platform.ToString() };
                // A failed main load must release dependencies and leave the manager retryable.
                var path = cache.BundlePath(id);
                File.Move(path, path + ".saved");
                try
                {
                    await manager.LoadAsset(asset);
                    Assert.Fail("Missing main bundle accepted.");
                }
                catch (FileNotFoundException) { }
                Assert.That(manager.LoadedAssets, Is.Empty);
                Assert.That(AssetBundle.GetAllLoadedAssetBundles().Any(b => b.name == dependency), Is.False);
                File.Move(path + ".saved", path);
                var demo = await manager.LoadAssetAsync<TextAsset>(asset, "Demo");
                Assert.That(demo.text, Is.EqualTo("hello"));
                var main = await manager.LoadAsset(asset);
                Assert.That(main.LoadAsset<TextAsset>("Demo"), Is.SameAs(demo));
                Assert.That(await manager.LoadAsset(asset), Is.SameAs(main));
                Assert.That(manager.LoadedAssets.Count, Is.EqualTo(1));
                Assert.That(AssetBundle.GetAllLoadedAssetBundles().Any(b => b.name == dependency), Is.True);
                manager.UnloadAsset(asset);
                Assert.That(AssetBundle.GetAllLoadedAssetBundles().Any(b => b.name == id || b.name == dependency), Is.False);
                Assert.That(manager.LoadedAssets, Is.Empty);
            }
            finally
            {
                manager.UnloadAll();
                Object.DestroyImmediate(settings);
                if (Directory.Exists(cache.Root)) Directory.Delete(cache.Root, true);
            }
        }
    }
}
