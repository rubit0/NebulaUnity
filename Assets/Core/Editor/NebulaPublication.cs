using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Nebula.Shared;
using Newtonsoft.Json;
using UnityEditor;
using UnityEngine.UIElements;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Nebula.Editor
{
    /// <summary>Editor-only authoring data.</summary>
    [CreateAssetMenu(menuName = "Nebula/Publication", fileName = "Publication")]
    public sealed class NebulaPublication : ScriptableObject
    {
        [Serializable]
        public sealed class Item
        {
            public Object Source;
            public string Address;
            public string Key;
            public string Kind;
            public string[] Tags = Array.Empty<string>();
            [TextArea] public string Metadata = "";

            public ContentEntry Describe()
            {
                var meta = new SortedDictionary<string, string>(StringComparer.Ordinal);
                foreach (var line in (Metadata ?? "").Split('\n'))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    int separator = line.IndexOf('=');
                    if (separator <= 0) throw new InvalidDataException("Use one key=value pair per metadata line.");
                    var key = line.Substring(0, separator).Trim();
                    if (key.Length == 0 || meta.ContainsKey(key))
                        throw new InvalidDataException("Use unique, nonempty metadata keys.");
                    meta.Add(key, line.Substring(separator + 1).Trim());
                }
                var entry = new ContentEntry
                {
                    Address = Address, Entry = Key, Kind = Kind ?? "", Tags = Tags ?? Array.Empty<string>(),
                    Meta = new Dictionary<string, string>(meta, StringComparer.Ordinal)
                };
                entry.Validate();
                return entry;
            }
        }

        public string ContainerId;
        public List<Item> Items = new List<Item>();

        public Item Add(Object source)
        {
            CheckSource(source);
            var slug = Regex.Replace(source.name.ToLowerInvariant(), @"[^a-z0-9_-]+", "-").Trim('-', '_');
            if (string.IsNullOrEmpty(slug)) slug = "item";
            if (slug.Length > 140) slug = slug.Substring(0, 140);
            var id = slug;
            for (int i = 2; Items.Any(x => x != null && (x.Address == id || x.Key == id)); i++)
                id = slug + "-" + i;
            var item = new Item { Source = source, Key = id, Address = id };
            Items.Add(item);
            return item;
        }

        internal static void CheckSource(Object source)
        {
            if (!source || !EditorUtility.IsPersistent(source) || source is MonoScript || source is Component ||
                source is NebulaPublication || source is DefaultAsset ||
                source is Nebula.Shared.NebulaSettings ||
                !AssetDatabase.IsMainAsset(source))
                throw new InvalidDataException("Choose a saved main runtime asset in the Project window.");
            if (source is SceneAsset)
                throw new InvalidDataException("Use a Nebula Scene Reference asset to point at a scene.");
            if (source is GameObject go && !PrefabUtility.IsPartOfPrefabAsset(go))
                throw new InvalidDataException("Save the GameObject as a prefab first.");
            if (source is NebulaSceneReference scene && !AssetDatabase.LoadAssetAtPath<SceneAsset>(AssetDatabase.GUIDToAssetPath(scene.SceneGuid ?? "")))
                throw new InvalidDataException("Assign a valid scene to the scene reference.");
        }

        public IReadOnlyList<PublicationIssue> Validate()
        {
            var issues = new List<PublicationIssue>();
            try { StagedArtifact.CheckContainer(ContainerId); }
            catch (ArgumentException) { issues.Add(new PublicationIssue(-1, "Choose or enter a valid container ID.")); }
            if (Items == null || Items.Count == 0 || Items.Count > 512)
                issues.Add(new PublicationIssue(-1, "Add between 1 and 512 assets."));
            var addresses = new HashSet<string>(StringComparer.Ordinal);
            var sources = new HashSet<string>();
            var keys = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < (Items?.Count ?? 0); i++)
            {
                var item = Items[i];
                try
                {
                    if (item == null) throw new InvalidDataException("Remove this empty entry.");
                    CheckSource(item.Source);
                    item.Describe();
                    if (!addresses.Add(item.Address)) throw new InvalidDataException("Choose a unique address.");
                    if (!keys.Add(item.Key)) throw new InvalidDataException("Choose a unique load key.");
                    if (!sources.Add(AssetDatabase.GetAssetPath(item.Source))) throw new InvalidDataException("Each source can only be published once.");
                    foreach (var extension in PublicationExtensions.All)
                    {
                        var message = extension.Validate(item);
                        if (!string.IsNullOrEmpty(message)) issues.Add(new PublicationIssue(i, message));
                    }
                }
                catch (Exception ex) { issues.Add(new PublicationIssue(i, ex.Message)); }
            }
            return issues;
        }

        public static string DependencyFingerprint(Object source)
        {
            CheckSource(source);
            var path = AssetDatabase.GetAssetPath(source);
            var dependency = AssetDatabase.GetAssetDependencyHash(path).ToString();
            if (source is NebulaSceneReference scene)
            {
                var scenePath = AssetDatabase.GUIDToAssetPath(scene.SceneGuid);
                dependency += ":" + scenePath + ":" + AssetDatabase.GetAssetDependencyHash(scenePath);
            }
            return Hash128.Compute(AssetDatabase.AssetPathToGUID(path) + ":" + dependency).ToString();
        }

        internal string Fingerprint()
        {
            var rows = Items.Select(item => new { entry = item.Describe(), dependency = DependencyFingerprint(item.Source) });
            return Hash128.Compute(JsonConvert.SerializeObject(new { ContainerId, rows })).ToString();
        }

        internal static string EntrySignature(IEnumerable<ContentEntry> entries) =>
            JsonConvert.SerializeObject((entries ?? Array.Empty<ContentEntry>()).OrderBy(e => e.Address, StringComparer.Ordinal)
                .Select(e => new { e.Address, e.Entry, Kind = e.Kind ?? "", Tags = (e.Tags ?? Array.Empty<string>()).OrderBy(s => s, StringComparer.Ordinal),
                    Meta = (e.Meta ?? new Dictionary<string,string>()).OrderBy(pair => pair.Key, StringComparer.Ordinal) }));
    }

    [CustomEditor(typeof(NebulaSceneReference))]
    internal sealed class SceneReferenceInspector : UnityEditor.Editor
    {
        public override UnityEngine.UIElements.VisualElement CreateInspectorGUI()
        {
            var scene = (NebulaSceneReference)target;
            var picker = new UnityEditor.UIElements.ObjectField("Scene")
            {
                objectType = typeof(SceneAsset), allowSceneObjects = false,
                value = AssetDatabase.LoadAssetAtPath<SceneAsset>(AssetDatabase.GUIDToAssetPath(scene.SceneGuid ?? ""))
            };
            picker.RegisterValueChangedCallback(change =>
            {
                Undo.RecordObject(scene, "Select Nebula scene");
                scene.ScenePath = AssetDatabase.GetAssetPath(change.newValue);
                scene.SceneGuid = AssetDatabase.AssetPathToGUID(scene.ScenePath);
                EditorUtility.SetDirty(scene);
            });
            return picker;
        }
    }

    public sealed class PublicationIssue
    {
        public int Index { get; }
        public string Message { get; }
        internal PublicationIssue(int index, string message) { Index = index; Message = message; }
    }

    /// <summary>Implement in an Editor assembly and register at startup to extend local authoring.</summary>
    public abstract class PublicationExtension
    {
        public virtual Texture Preview(Object source) => null;
        public virtual IEnumerable<string> Kinds(Object source) => Array.Empty<string>();
        public virtual string Validate(NebulaPublication.Item item) => null;
    }

    public static class PublicationExtensions
    {
        internal static readonly List<PublicationExtension> All = new List<PublicationExtension>();
        public static void Register(PublicationExtension extension)
        {
            if (extension == null) throw new ArgumentNullException(nameof(extension));
            if (!All.Contains(extension)) All.Add(extension);
        }
        public static void Unregister(PublicationExtension extension) => All.Remove(extension);
    }
}
