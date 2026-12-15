using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using Unity.Loading;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Nebula.Shared.V2
{
    /// <summary>The sole root asset for a Nebula Content Directory. Keys are local to this directory.</summary>
    [CreateAssetMenu(fileName = "NebulaCatalog", menuName = "Nebula/Content Catalog")]
    public sealed class NebulaCatalog : ScriptableObject
    {
        // Keep the original field names and types so existing prefab directories still load.
        [Serializable]
        public sealed class Entry
        {
            public string Key;
            public Loadable<GameObject> Prefab;
        }

        [Serializable]
        public sealed class AssetEntry
        {
            public string Key;
            public Loadable<Object> Asset;
        }

        public const int CurrentSchema = 1;
        public int SchemaVersion = CurrentSchema;
        public string ContainerId;
        public List<Entry> Prefabs = new List<Entry>();
        public List<AssetEntry> Assets = new List<AssetEntry>();

        public void Validate(string expectedContainerId)
        {
            if (SchemaVersion != CurrentSchema)
                throw new InvalidDataException($"Unsupported catalog schema {SchemaVersion}.");
            if (string.IsNullOrEmpty(ContainerId) || ContainerId != expectedContainerId ||
                !Regex.IsMatch(ContainerId, @"\A[A-Za-z0-9_-]{1,128}\z"))
                throw new InvalidDataException("The catalog must identify the expected container.");
            var count = (Prefabs?.Count ?? 0) + (Assets?.Count ?? 0);
            if (count < 1 || count > 512)
                throw new InvalidDataException("A catalog requires between 1 and 512 entries.");

            var keys = new HashSet<string>(StringComparer.Ordinal);
            void Check(string key, LoadableObjectId id)
            {
                if (string.IsNullOrWhiteSpace(key) || key.Length > 512 || key.Trim() != key || Regex.IsMatch(key, @"\p{Cc}"))
                    throw new InvalidDataException("Enter a nonblank Unity load key of at most 512 characters.");
                if (!keys.Add(key)) throw new InvalidDataException($"Duplicate catalog key '{key}'.");
                if (!id.IsValid) throw new InvalidDataException($"Assign an asset to '{key}'.");
            }

            if (Prefabs != null)
                foreach (var entry in Prefabs) Check(entry?.Key, entry?.Prefab?.LoadableObjectId ?? default);
            if (Assets != null)
                foreach (var entry in Assets) Check(entry?.Key, entry?.Asset?.LoadableObjectId ?? default);
        }
    }
}
