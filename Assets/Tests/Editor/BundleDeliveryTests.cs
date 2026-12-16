using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Nebula.Editor;
using Nebula.Runtime;
using Nebula.Shared;
using System.Threading;
using UnityEngine.SceneManagement;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace Nebula.Tests
{
    public sealed class BundleDeliveryTests
    {
        internal static string Root => Path.GetFullPath("Library/Nebula/" + SessionState.GetString(State, ""));

        private const string State = "Nebula.Tests.BundleDelivery";

        [UnitySetUp]
        public IEnumerator Prepare()
        {
            if (!Application.isPlaying)
            {
                var id = "test" + Guid.NewGuid().ToString("N");
                SessionState.SetString(State, id);
                AssetDatabase.CreateFolder("Assets", id);
                try
                {
                    Build("Assets/" + id);
                }
                finally
                {
                    AssetDatabase.DeleteAsset("Assets/" + id);
                }
            }
            yield return new EnterPlayMode();
        }

        [UnityTearDown]
        public IEnumerator Cleanup()
        {
            if (Application.isPlaying)
            {
                yield return new ExitPlayMode();
            }
            var id = SessionState.GetString(State, "");
            if (id.StartsWith("test", StringComparison.Ordinal) && Guid.TryParseExact(id.Substring(4), "N", out _) &&
                Directory.Exists(Root))
            {
                Directory.Delete(Root, true);
            }
            SessionState.EraseString(State);
        }

        [UnityTest, Explicit("Builds shared AssetBundles and enters Play Mode.")]
        public IEnumerator LoadSharedBundlesAndReopenOffline()
        {
            var task = VerifyAsync();
            while (!task.IsCompleted)
            {
                yield return null;
            }
            task.GetAwaiter().GetResult();
        }

        private static void Build(string folder)
        {
            var publication = ScriptableObject.CreateInstance<NebulaPublication>();
            publication.ContainerId = "test";
            AssetDatabase.CreateAsset(publication, folder + "/Shapes.asset");
            var shared = new Material(Shader.Find("Universal Render Pipeline/Lit"));
            AssetDatabase.CreateAsset(shared, folder + "/shared.mat");
            foreach (var key in new[] { "cube", "sphere", "cylinder" })
            {
                var path = folder + "/" + key + ".prefab";
                var source = GameObject.CreatePrimitive(Enum.Parse<PrimitiveType>(key, true));
                source.name = key;
                source.GetComponent<MeshRenderer>().sharedMaterial = shared;
                GameObject prefab;
                try
                {
                    prefab = PrefabUtility.SaveAsPrefabAsset(source, path);
                }
                finally
                {
                    Object.DestroyImmediate(source);
                }
                publication.Add(prefab);
            }
            var scenePath = folder + "/Sample.unity";
            // The test runner owns an unsaved scene. Do not modify or save it.
            Assert.IsTrue(AssetDatabase.CopyAsset("Assets/Core/Samples/MainSample/SampleScene.unity", scenePath));
            var scene = ScriptableObject.CreateInstance<NebulaSceneReference>();
            scene.SceneGuid = AssetDatabase.AssetPathToGUID(scenePath);
            AssetDatabase.CreateAsset(scene, folder + "/Sample.asset");
            publication.Add(scene).Address = "sample/scene";
            EditorUtility.SetDirty(publication);
            AssetDatabase.SaveAssets();
            Assert.IsEmpty(publication.Validate());
            var publicationPath = AssetDatabase.GetAssetPath(publication);
            var stage = BundleBuilder.BuildAt(publication, "iOS", "test", Root);
            Assert.AreEqual(4, stage.Bindings.Length);
            var first = stage.Bindings.Single(b => b.Address == "cube");
            Assert.IsNotEmpty(first.Dependencies);
            CollectionAssert.AreEqual(first.Dependencies, stage.Bindings.Single(b => b.Address == "sphere").Dependencies);

            var pathToCube = folder + "/cube.prefab";
            using (var edit = new PrefabUtility.EditPrefabContentsScope(pathToCube))
                edit.prefabContentsRoot.transform.localScale = Vector3.one * 2;
            var revised = AssetDatabase.LoadAssetAtPath<NebulaPublication>(publicationPath);
            Assert.IsEmpty(revised.Validate());
            BundleBuilder.BuildAt(revised, "iOS", "test", Root + "/revised");
        }

        private static async Task VerifyAsync()
        {
            var store = new BundleStore();
            var stage = store.Stage;
            var cube = stage.Bindings.Single(b => b.Address == "cube");
            var sphere = stage.Bindings.Single(b => b.Address == "sphere");
            var before = AssetBundle.GetAllLoadedAssetBundles().Count();
            for (int pass = 0; pass < 2; pass++)
            {
                store.Offline = pass == 1;
                using var client = store.Client();
                if (store.Offline)
                {
                    await client.InitializeAsync();
                }
                else
                {
                    await client.RefreshAsync();
                }
                var expected = stage.Files.Where(f => cube.Dependencies.Contains(f.Sha256) ||
                    f.Sha256 == cube.Sha256 || f.Sha256 == sphere.Sha256).Sum(f => f.ByteLength);
                Assert.AreEqual(store.Offline ? 0 : expected,
                    await client.GetDownloadSizeAsync(new[] { "cube", "sphere" }));
                await using var instance = await client.InstantiateAsync("cube");
                if (!store.Offline)
                {
                    CollectionAssert.AreEqual(cube.Dependencies.Append(cube.Sha256), store.Reads);
                    Assert.AreEqual(stage.Files.Single(f => f.Sha256 == sphere.Sha256).ByteLength,
                        await client.GetDownloadSizeAsync("sphere"));
                }
                var material = instance.Value.GetComponent<MeshRenderer>().sharedMaterial;
                Assert.IsTrue(material);
                var previews = await Task.WhenAll(client.LoadAsync<GameObject>("sphere"),
                    client.LoadAsync<GameObject>("sphere"));
                Assert.AreSame(previews[0].Value, previews[1].Value);
                await previews[0].DisposeAsync();
                Assert.AreSame(material, previews[1].Value.GetComponent<Renderer>().sharedMaterial);
                await previews[1].DisposeAsync();
                await using (var duplicate = await client.InstantiateAsync("cube", instance.Value.transform))
                {
                    Assert.AreNotSame(instance.Value, duplicate.Value);
                    Assert.AreSame(instance.Value.transform, duplicate.Value.transform.parent);
                }
                Assert.IsTrue(instance.Value && material);
                Assert.IsFalse(client.IsInstalled("cylinder"));
                CollectionAssert.AreEqual(cube.Dependencies.Append(cube.Sha256).Append(sphere.Sha256), store.Reads);
                await client.RetainAsync("favorites", new[] { "cube", "sphere" });
                if (store.Offline)
                {
                    Assert.Zero(await client.TrimAsync(true));
                }

                await using var handle = await client.AcquireAsync("cube");
                try
                {
                    await handle.LoadAsync<Texture2D>();
                    Assert.Fail("Unexpected type.");
                }
                catch (InvalidCastException)
                {
                }
                try
                {
                    await handle.LoadAsync<GameObject>(new CancellationToken(true));
                    Assert.Fail("Cancelled.");
                }
                catch (OperationCanceledException)
                {
                }
                var lease = await handle.LoadAsync<GameObject>();
                var drain = handle.DisposeAsync();
                Assert.IsFalse(drain.IsCompleted);
                await lease.DisposeAsync();
                await drain;
            }
            Assert.AreEqual(before, AssetBundle.GetAllLoadedAssetBundles().Count());
            store.Offline = false;
            using var online = store.Client();
            await online.RefreshAsync();
            await using var scene = await online.LoadAsync<NebulaSceneReference>("sample/scene");
            Assert.IsTrue(Application.CanStreamedLevelBeLoaded(scene.Value.ScenePath));
            var path = scene.Value.ScenePath;
            Assert.IsFalse(SceneManager.GetSceneByPath(path).isLoaded);
            var listeners = Object.FindObjectsByType<AudioListener>()
                .Where(listener => listener.enabled).ToArray();
            try
            {
                foreach (var listener in listeners)
                {
                    listener.enabled = false;
                }
                await SceneManager.LoadSceneAsync(path, LoadSceneMode.Additive);
                var loaded = SceneManager.GetSceneByPath(path);
                try
                {
                    Assert.IsTrue(loaded.GetRootGameObjects().Any(go => go.name == "DemoManager"));
                }
                finally
                {
                    await SceneManager.UnloadSceneAsync(loaded);
                }
            }
            finally
            {
                foreach (var listener in listeners)
                {
                    if (listener)
                    {
                        listener.enabled = true;
                    }
                }
            }
            Assert.IsFalse(SceneManager.GetSceneByPath(path).isLoaded);

            await online.TrimAsync(true);
            Assert.IsTrue(online.IsInstalled("cube") && online.IsInstalled("sphere"));
            Assert.IsFalse(online.IsInstalled("cylinder"));
            await using (var original = await online.LoadAsync<GameObject>("cube"))
            {
                var revised = new BundleStore("/revised");
                using var updated = revised.Client();
                await updated.RefreshAsync();
                await using var replacement = await updated.LoadAsync<GameObject>("cube");
                Assert.AreEqual(Vector3.one, original.Value.transform.localScale);
                Assert.AreEqual(Vector3.one * 2, replacement.Value.transform.localScale);
                Assert.AreSame(original.Value.GetComponent<Renderer>().sharedMaterial,
                    replacement.Value.GetComponent<Renderer>().sharedMaterial);
                Assert.AreEqual(1, revised.Reads.Count);
            }
            var cache = Directory.GetDirectories(Root + "/cache").Single();
            File.Delete(Path.Combine(cache, cube.Dependencies.First() + ".zip"));
            using var broken = store.Client();
            await broken.InitializeAsync();
            Assert.IsFalse(broken.Catalog.ContainsKey("cube"));
            Assert.IsFalse(broken.Catalog.ContainsKey("sphere"));
        }
    }

    // Exercise the real cache, registration and API with only HTTP replaced.
    internal sealed class BundleStore : INebulaApi, IArtifactDownload
    {
        public string Endpoint => "https://example.invalid/api";
        public bool Offline { get; set; }

        internal readonly StagedArtifact Stage;
        internal readonly List<string> Reads = new();
        private readonly Dictionary<string, BundleDescriptor> files;
        private readonly Item[] items;

        public BundleStore(string suffix = "")
        {
            Stage = StagedArtifact.Load(Path.Combine(BundleDeliveryTests.Root + suffix, "artifact.json"));
            files = Stage.Files.ToDictionary(f => f.Sha256, f => new BundleDescriptor
            {
                ArtifactId = Guid.NewGuid().ToString(),
                Sha256 = f.Sha256,
                ByteLength = f.ByteLength
            });
            var release = Guid.NewGuid().ToString();
            items = Stage.Bindings.Select(b => new Item
            {
                Name = "Shapes",
                ContainerId = "test",
                ReleaseId = release,
                PublicOffline = true,
                Version = 1,
                Meta = new Dictionary<string, string>(),
                Entries = new[] { Stage.Entries.Single(e => e.Address == b.Address) },
                ArtifactId = files[b.Sha256].ArtifactId,
                Sha256 = b.Sha256,
                ByteLength = files[b.Sha256].ByteLength,
                Dependencies = b.Dependencies.Select(d => files[d]).ToArray()
            }).ToArray();
        }

        public NebulaClient Client() => new NebulaClient(this, "test", Channel.Production, "iOS", BundleDeliveryTests.Root + "/cache", this);

        public Task<T> SendAsync<T>(string method, string path, object body = null, string key = null,
            string ifMatch = null, string uploadFile = null, IProgress<float> progress = null, CancellationToken ct = default)
        {
            if (path == "/me")
            {
                return Task.FromResult((T)(object)new IdentityView { SubjectId = "test" });
            }
            if (Offline)
            {
                throw new AssertionException("Unexpected network access");
            }
            if (path.StartsWith("/catalog?"))
            {
                return Task.FromResult((T)(object)new Snapshot
                {
                    Items = items,
                    Channel = "Production",
                    CompatibilityId = "test",
                    Target = "iOS",
                    Complete = true
                });
            }
            var d = files.Values.Single(f => path == "/artifacts/" + f.ArtifactId + "/download");
            return Task.FromResult((T)(object)new DownloadGrant
            {
                ArtifactId = d.ArtifactId,
                Sha256 = d.Sha256,
                ByteLength = d.ByteLength,
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(2),
                Url = "https://example.invalid/content"
            });
        }

        public Task DownloadAsync(DownloadGrant grant, string path, IProgress<float> progress, CancellationToken ct)
        {
            Assert.IsFalse(Offline);
            Reads.Add(grant.Sha256);
            File.Copy(Stage.Files.Single(f => f.Sha256 == grant.Sha256).ZipPath, path);
            return Task.CompletedTask;
        }
    }
}
