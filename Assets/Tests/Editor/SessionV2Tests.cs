using System;
using System.IO;
using System.Linq;
using System.Collections;
using System.Threading;
using System.Threading.Tasks;
using Nebula.Editor.V2;
using Nebula.Runtime.V2;
using Nebula.Shared.V2;
using NUnit.Framework;
using Unity.Loading;
using UnityEditor;
using UnityEngine.SceneManagement;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace Nebula.Tests
{
    public sealed class SessionV2Tests
    {
        [Test]
        public void InvalidCatalogAndUnauthorizedDirectoryAreRejected()
        {
            var catalog = ScriptableObject.CreateInstance<NebulaCatalog>();
            try
            {
                catalog.ContainerId = "gallery";
                Assert.Throws<InvalidDataException>(() => catalog.Validate("gallery"));
                catalog.Prefabs.Add(new NebulaCatalog.Entry { Key = "chair" });
                Assert.Throws<InvalidDataException>(() => catalog.Validate("gallery"));
                Assert.Throws<UnauthorizedAccessException>(() => NebulaSession.Open("absent", "gallery", () => false));
            }
            finally { Object.DestroyImmediate(catalog); }
        }

        [Test]
        public async Task DisposalDestroysCloneBeforeReturningItsLeaseExactlyOnce()
        {
            var clone = new GameObject("Nebula instance");
            var releases = 0;
            var lease = new NebulaPrefab(clone, () =>
            {
                Assert.That(!clone, Is.True);
                releases++;
            });
            var instance = new NebulaInstance(clone, lease);
            try
            {
                await instance.DisposeAsync();
                await instance.DisposeAsync();
                await lease.DisposeAsync();
                Assert.That(releases, Is.EqualTo(1));
            }
            finally { if (clone) Object.DestroyImmediate(clone); }
        }

    }

    public sealed class SessionV2RoundTripTests
    {
        private const string StateKey = "Nebula.Tests.SessionV2RoundTrip";
        private static string Root(string id) => Path.GetFullPath(Path.Combine("Library", "Nebula", id));

        [UnitySetUp]
        public IEnumerator BuildAndEnter()
        {
            if (!Application.isPlaying)
            {
                var id = "nebula" + Guid.NewGuid().ToString("N");
                SessionState.SetString(StateKey, id);
                Build(id);
            }
            yield return new EnterPlayMode();
        }

        [UnityTearDown]
        public IEnumerator ExitAndClean()
        {
            if (Application.isPlaying) yield return new ExitPlayMode();
            var id = SessionState.GetString(StateKey, "");
            SessionState.EraseString(StateKey);
            if (id.StartsWith("nebula", StringComparison.Ordinal) && Guid.TryParseExact(id.Substring(6), "N", out _) &&
                Directory.Exists(Root(id))) Directory.Delete(Root(id), true);
        }

        private static void Build(string id)
        {
            var assets = "Assets/" + id;
            var source = new GameObject("Chair");
            try
            {
                AssetDatabase.CreateFolder("Assets", id);
                // Both prefabs reference the same ordinary Unity dependency, but have different IDs.
                var mesh = new Mesh
                {
                    name = "Shared",
                    vertices = new[] { Vector3.zero, Vector3.up, Vector3.right },
                    triangles = new[] { 0, 1, 2 }
                };
                AssetDatabase.CreateAsset(mesh, assets + "/Shared.asset");
                source.AddComponent<MeshFilter>().sharedMesh = mesh;
                var chair = PrefabUtility.SaveAsPrefabAsset(source, assets + "/Chair.prefab");
                source.name = "Table";
                var table = PrefabUtility.SaveAsPrefabAsset(source, assets + "/Table.prefab");

                var scenePath = assets + "/Room.unity";
                // The Edit Mode runner owns an untitled scene. Never save or replace the user's scene.
                Assert.That(AssetDatabase.CopyAsset("Assets/Core/Samples/MainSample/SampleScene.unity", scenePath), Is.True);
                var scene = ScriptableObject.CreateInstance<NebulaSceneReference>();
                scene.Scene = LoadableSceneIdEditorUtility.CreateLoadableSceneId(scenePath);
                Assert.That(scene.Scene.IsValid, Is.True);
                AssetDatabase.CreateAsset(scene, assets + "/Room.asset");

                BuildCatalog(id, chair, scene, assets);
                BuildCatalog(id + "-second", table, null, assets);
                BuildCatalog(id + "-conflict", chair, null, assets);
            }
            finally
            {
                // Remove the source so loading must use the staged directories.
                if (source) Object.DestroyImmediate(source);
                if (AssetDatabase.IsValidFolder(assets)) AssetDatabase.DeleteAsset(assets);
            }
        }

        private static string StagePath(string containerId)
        {
            // Keep every staged package in the fixture root for teardown across domain reloads.
            return Path.Combine(Root(SessionState.GetString(StateKey, "")), containerId);
        }

        private static void BuildCatalog(string id, GameObject prefab, NebulaSceneReference scene, string assets)
        {
            var catalog = ScriptableObject.CreateInstance<NebulaCatalog>();
            var objectId = LoadableObjectIdEditorUtility.CreateLoadableObjectId(prefab);
            var entry = new NebulaCatalog.Entry { Prefab = new Loadable<GameObject>(objectId), Key = "chair" };
            catalog.ContainerId = id;
            catalog.Prefabs.Add(entry);
            if (scene)
            {
                Assert.Throws<InvalidDataException>(() => catalog.Validate("other"));
                catalog.SchemaVersion++;
                Assert.Throws<InvalidDataException>(() => catalog.Validate(id));
                catalog.SchemaVersion--;
                var room = new NebulaCatalog.AssetEntry
                {
                    Key = entry.Key, Asset = new Loadable<Object>(LoadableObjectIdEditorUtility.CreateLoadableObjectId(scene))
                };
                catalog.Assets.Add(room);
                Assert.Throws<InvalidDataException>(() => catalog.Validate(id));
                room.Key = "   ";
                Assert.Throws<InvalidDataException>(() => catalog.Validate(id));
                room.Key = "Scenes/Room";
                catalog.Assets.Add(new NebulaCatalog.AssetEntry { Key = "alias", Asset = new Loadable<Object>(objectId) });
            }
            AssetDatabase.CreateAsset(catalog, assets + "/" + id + ".asset");
            AssetDatabase.SaveAssetIfDirty(catalog);
            var root = StagePath(id);
            var output = Path.Combine(root, "content");
            ContentDirectoryBuilder.BuildDirectory(catalog, output);
            var target = EditorUserBuildSettings.activeBuildTarget switch
            {
                BuildTarget.iOS => "iOS",
                BuildTarget.Android => "Android",
                BuildTarget.WebGL => "WebGL",
                BuildTarget.VisionOS => "VisionOS",
                _ => throw new PlatformNotSupportedException("Use a supported Nebula build profile.")
            };
            StagedArtifact.Stage(id, target, "fixture", output, root);
        }

        [UnityTest, Explicit("Builds Content Directories and temporarily enters Play Mode for Unity registration.")]
        public IEnumerator BuildRegisterInstantiateAndDrain()
        {
            var id = SessionState.GetString(StateKey, "");
            Assert.That(id, Is.Not.Empty);
            var run = RegisterAndDrainAsync(id);
            while (!run.IsCompleted) yield return null;
            run.GetAwaiter().GetResult();
        }

        private static async Task<string> InstallAsync(string id)
        {
            var root = StagePath(id);
            var staged = StagedArtifact.Load(Path.Combine(root, "artifact.json"));
            var cache = new ArtifactCache(Path.Combine(root, "cache"));
            var item = new Item { ContainerId = id, Sha256 = staged.Sha256, ByteLength = staged.ByteLength };
            await cache.InstallAsync(item, (path, _) =>
            {
                File.Copy(staged.ZipPath, path);
                return Task.CompletedTask;
            }, default);
            return await cache.ExtractAsync(item, default);
        }

        private static async Task RegisterAndDrainAsync(string id)
        {
            var output = await InstallAsync(id);
            var second = await InstallAsync(id + "-second");
            var conflict = await InstallAsync(id + "-conflict");
            await Awaitable.MainThreadAsync();
            var allowed = true;
            var closed = 0;
            var before = ContentLoadManager.GetContentDirectories().Length;
            Assert.Throws<InvalidDataException>(() => NebulaSession.Open(output, "wrong", () => true));
            await using var session = NebulaSession.Open(output, id, () => allowed, () => closed++);
            await using var other = NebulaSession.Open(second, id + "-second", () => true);
            await using var duplicate = NebulaSession.Open(output, id, () => true);
            Assert.That(ContentLoadManager.GetContentDirectories().Length, Is.EqualTo(before + 2));
            Assert.Throws<InvalidOperationException>(() => NebulaSession.Open(second, id, () => true));
            Assert.Throws<InvalidOperationException>(() => NebulaSession.Open(conflict, id + "-conflict", () => true));
            Assert.That(ContentLoadManager.GetContentDirectories().Length, Is.EqualTo(before + 2));

            await using (var room = await session.LoadAsync<NebulaSceneReference>("Scenes/Room"))
            {
                Assert.That(room.Value.Scene.IsValid, Is.True);
                Assert.That(SceneManager.GetSceneByLoadableSceneId(room.Value.Scene).IsValid(), Is.False);
                try
                {
                    await using var unexpected = await session.LoadAsync<GameObject>("Scenes/Room");
                    Assert.Fail("Type mismatch accepted.");
                }
                catch (InvalidCastException) { }
                Assert.That(room.Value.Scene.IsValid, Is.True);
            }

            await using var lease = await session.LoadAsync("chair");
            await using var instance = await session.InstantiateAsync("chair");
            await using var alias = await duplicate.LoadAsync<GameObject>("alias");
            Assert.That(alias.Value, Is.SameAs(lease.Value));
            Assert.That(lease.Value.name, Is.EqualTo("Chair"));
            Assert.That(instance.Value, Is.Not.SameAs(lease.Value));

            var clones = new System.Collections.Generic.List<NebulaInstance>();
            try
            {
                for (int i = 0; i < 50; i++)
                {
                    var clone = await (i % 2 == 0 ? session : other).InstantiateAsync("chair");
                    clones.Add(clone);
                    Assert.That(clone.Value.name, Does.StartWith(i % 2 == 0 ? "Chair" : "Table"));
                    Assert.That(clone.Value.GetComponent<MeshFilter>().sharedMesh.vertexCount, Is.EqualTo(3));
                }
            }
            finally
            {
                var releases = clones.ConvertAll(clone => clone.DisposeAsync().AsTask());
                await Task.WhenAll(releases);
            }

            try
            {
                await using var unexpected = await session.LoadAsync("chair", new CancellationToken(true));
                Assert.Fail("Cancelled request succeeded.");
            }
            catch (OperationCanceledException) { }
            allowed = false;
            try
            {
                await using var unexpected = await session.InstantiateAsync("chair");
                Assert.Fail("Revoked request succeeded.");
            }
            catch (UnauthorizedAccessException) { }
            var drain = session.DisposeAsync().AsTask();
            Assert.That(drain.IsCompleted, Is.False);
            await lease.DisposeAsync();
            Assert.That(drain.IsCompleted, Is.False);
            await instance.DisposeAsync();
            await drain;
            await session.DisposeAsync();
            Assert.That(closed, Is.EqualTo(1));
            Assert.That(alias.Value.name, Is.EqualTo("Chair"));
            await alias.Own(duplicate).DisposeAsync();
            Assert.That(ContentLoadManager.GetContentDirectories().Length, Is.EqualTo(before + 1));
            await using var remaining = await other.InstantiateAsync("chair");
            Assert.That(remaining.Value.GetComponent<MeshFilter>().sharedMesh.vertexCount, Is.EqualTo(3));
            await remaining.Own(other).DisposeAsync();
            Assert.That(ContentLoadManager.GetContentDirectories().Length, Is.EqualTo(before));

            await OpenOfflineByAddressAsync(id);
            Assert.That(ContentLoadManager.GetContentDirectories().Length, Is.EqualTo(before));
        }

        private static async Task OpenOfflineByAddressAsync(string id)
        {
            var staged = StagedArtifact.Load(Path.Combine(StagePath(id), "artifact.json"));
            var api = new NebulaApi("https://example.invalid", "app_public");
            var root = Path.Combine(Root(id), "offline");
            var scope = Newtonsoft.Json.JsonConvert.SerializeObject(new[]
                { api.Endpoint, api.PublicCacheScope, "Production", staged.Target, "fixture" });
            var cache = new ArtifactCache(Path.Combine(root, ArtifactCache.Digest(System.Text.Encoding.UTF8.GetBytes(scope))));
            var item = new Item
            {
                ContainerId = id, Name = "Room", Version = 1, PublicOffline = true,
                ArtifactId = Guid.NewGuid().ToString(), ReleaseId = Guid.NewGuid().ToString(),
                ByteLength = staged.ByteLength, Sha256 = staged.Sha256, Meta = new System.Collections.Generic.Dictionary<string,string>(),
                Entries = new[]
                {
                    new ContentEntry { Address = "decor/chair", Entry = "chair" },
                    new ContentEntry { Address = "rooms/demo", Entry = "Scenes/Room" }
                }
            };
            await cache.InstallAsync(item, (path, _) =>
            {
                File.Copy(staged.ZipPath, path);
                return Task.CompletedTask;
            }, default);
            using var client = new NebulaClient(api, "fixture", Channel.Production, staged.Target, root, null);
            await client.InitializeAsync();
            Assert.That(client.IsInstalled("decor/chair"), Is.True);
            var entries = client.Find().ToDictionary(entry => entry.Address);
            await using var room = await entries["rooms/demo"].LoadAsync<NebulaSceneReference>();
            await using var secondChair = await entries["decor/chair"].InstantiateAsync();
            await using var chair = await client.InstantiateAsync("decor/chair");
            Assert.That(room.Value.Scene.IsValid, Is.True);
            Assert.That(chair.Value.name, Does.StartWith("Chair"));
            await room.DisposeAsync();
            Assert.That(chair.Value.GetComponent<MeshFilter>().sharedMesh.vertexCount, Is.EqualTo(3));
        }
    }
}
