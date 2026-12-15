using System;
using System.IO;
using System.Linq;
using Nebula.Editor.V2;
using Nebula.Shared.V2;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine.UIElements;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Nebula.Tests
{
    public sealed class WorkspaceTests
    {
        [Test]
        public void ExamplesUsePublicAddressAndRejectIncompleteEntries()
        {
            var prefab = new GameObject();
            var data = new TextAsset("example");
            try
            {
                var row = new NebulaPublication.Item { Address = "decor/chair", Key = "internal" };
                Assert.IsNull(NebulaWorkspace.UsageExample(row));
                row.Source = prefab;
                Assert.AreEqual("await using var instance = await client.InstantiateAsync(\"decor/chair\");",
                    NebulaWorkspace.UsageExample(row));
                row.Source = data;
                StringAssert.Contains("LoadAsync<UnityEngine.Object>", NebulaWorkspace.UsageExample(row));
                row.Address = "invalid address";
                Assert.IsNull(NebulaWorkspace.UsageExample(row));
            }
            finally { Object.DestroyImmediate(prefab); Object.DestroyImmediate(data); }
        }

        [Test]
        public void SearchKeepsInspectorOnVisibleEntriesOnly()
        {
            var window = ScriptableObject.CreateInstance<NebulaWorkspace>();
            var publication = ScriptableObject.CreateInstance<NebulaPublication>();
            try
            {
                publication.Items.Add(new NebulaPublication.Item { Address = "gallery/first" });
                publication.Items.Add(new NebulaPublication.Item { Address = "gallery/second" });
                window.ShowUtility();
                var root = window.rootVisualElement;
                root.Q<ObjectField>("publication").value = publication;
                var search = root.Q<ToolbarSearchField>("search");
                search.value = "second";
                Assert.AreEqual("gallery/second", root.Q<TextField>("address").value);
                search.value = "absent";
                Assert.AreEqual(DisplayStyle.None, root.Q<VisualElement>("inspector").style.display.value);
                search.value = "";
                Assert.AreEqual("gallery/first", root.Q<TextField>("address").value);
            }
            finally { window.Close(); Object.DestroyImmediate(publication); }
        }

        private sealed class RejectExample : PublicationExtension
        {
            public override string Validate(NebulaPublication.Item item) =>
                item.Kind == "Example" ? "Choose a production kind." : null;
        }

        [Test]
        public void AuthoringKeepsMetadataOutOfRuntimeCatalog()
        {
            var id = "workspace" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets", id);
            var extension = new RejectExample();
            try
            {
                var definition = ScriptableObject.CreateInstance<NebulaPublication>();
                definition.ContainerId = "gallery";
                AssetDatabase.CreateAsset(definition, "Assets/" + id + "/Test.asset");
                var fixture = AssetDatabase.LoadAssetAtPath<TextAsset>("Assets/Tests/Fixtures/Demo.txt");
                var row = definition.Add(fixture);
                row.Address = "gallery/demo";
                row.Key = "Demo File";
                row.Metadata = "label=Demo\nsource=a=b";
                row.Kind = "Example";
                row.Tags = new[] { "local" };
                Assert.That(definition.Validate(), Is.Empty);
                Assert.That(row.Describe().Meta["source"], Is.EqualTo("a=b"));
                var before = definition.Fingerprint();
                row.Metadata = "label=Changed";
                Assert.That(definition.Fingerprint(), Is.Not.EqualTo(before));
                var generated = definition.PrepareCatalog();
                Assert.That(generated.Assets.Single().Key, Is.EqualTo("Demo File"));
                Assert.That(LoadableObjectIdEditorUtility.LoadableObjectIdToObject(
                    generated.Assets[0].Asset.LoadableObjectId), Is.EqualTo(fixture));
                Assert.That(EditorJsonUtility.ToJson(generated), Does.Not.Contain("label=Changed"));
                Assert.That(definition.PrepareCatalog(), Is.SameAs(generated));
                PublicationExtensions.Register(extension);
                Assert.That(definition.Validate().Single().Message, Is.EqualTo("Choose a production kind."));
                PublicationExtensions.Unregister(extension);
                var duplicate = definition.Add(fixture);
                duplicate.Address = row.Address;
                Assert.That(definition.Validate().Single().Index, Is.EqualTo(1));
                row.Metadata = "invalid";
                Assert.Throws<InvalidDataException>(() => row.Describe());
            }
            finally
            {
                PublicationExtensions.Unregister(extension);
                AssetDatabase.DeleteAsset("Assets/" + id);
            }
        }

        [Test]
        public void ReviewSeparatesScopeAndActions()
        {
            var user = new IdentityView
            {
                Kind = "User", Permissions = new[] { "publish", "promoteDev" }, ContainerIds = new[] { "gallery" }
            };
            Assert.That(NebulaWorkspace.Allowed(user, "publish", "gallery"));
            Assert.That(NebulaWorkspace.Allowed(user, "promoteDev", "gallery"));
            Assert.That(NebulaWorkspace.Allowed(user, "promoteDev", "private"), Is.False);
            Assert.That(NebulaWorkspace.Allowed(user, "promoteProduction", "gallery"), Is.False);
            Assert.That(NebulaWorkspace.Allowed(null, "publish", "gallery"), Is.False);
            var old = new[] { new ContentEntry { Address = "a", Entry = "one" }, new ContentEntry { Address = "b", Entry = "two" } };
            var next = new[] { new ContentEntry { Address = "a", Entry = "one", Kind = "new" }, new ContentEntry { Address = "c", Entry = "three" } };
            Assert.That(NebulaWorkspace.Changes(old, next), Is.EqualTo("1 added, 1 edited, 1 removed"));
        }

        [Test]
        public void PreflightMeasuresEscapedEntriesAndUtf8DraftBytes()
        {
            var entries = Enumerable.Range(0, 100).Select(i => new ContentEntry
            {
                Address = "a" + i, Entry = "e" + i, Meta = { ["title"] = new string('界', 1024) }
            }).ToArray();
            Assert.Throws<InvalidDataException>(() => NebulaPublisher.CheckSize(entries, new { entries }));
            Assert.Throws<InvalidDataException>(() =>
                NebulaPublisher.CheckSize(Array.Empty<ContentEntry>(), new { notes = new string('界', 720000) }));
        }
    }
}
