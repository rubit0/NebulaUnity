using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using UnityEngine.Scripting;

namespace Nebula.Shared.V2
{
    /// <summary>Stable logical address mapped to a Unity load key in one immutable publication.</summary>
    [Serializable, Preserve]
    public sealed class ContentEntry
    {
        public string Address;
        public string Entry;
        public string Kind = "";
        public string[] Tags = Array.Empty<string>();
        [UnityEngine.SerializeField]
        public Dictionary<string, string> Meta = new Dictionary<string, string>(StringComparer.Ordinal);

        public static bool IsAddress(string value) =>
            !string.IsNullOrEmpty(value) && value.Length <= 160 &&
            Regex.IsMatch(value, @"\A[a-z0-9][a-z0-9_.-]*(/[a-z0-9][a-z0-9_.-]*)*\z");

        internal static bool InvalidText(string value, int limit)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length > limit || value.Trim() != value) return true;
            foreach (var character in value) if (char.IsControl(character)) return true;
            return false;
        }

        public void Validate()
        {
            if (!IsAddress(Address)) throw new InvalidDataException("Use a lowercase address such as decor/chair, up to 160 characters.");
            if (InvalidText(Entry, 512))
                throw new InvalidDataException($"'{Address}' needs a Unity entry key of 1–512 characters.");
            Kind ??= "";
            Tags ??= Array.Empty<string>();
            Meta ??= new Dictionary<string, string>(StringComparer.Ordinal);
            if (Kind.Length > 0 && InvalidText(Kind, 64))
                throw new InvalidDataException($"'{Address}' has a blank or oversized kind.");
            var tags = new HashSet<string>(StringComparer.Ordinal);
            if (Tags.Length > 32) throw new InvalidDataException($"'{Address}' has more than 32 tags.");
            foreach (var tag in Tags)
                if (InvalidText(tag, 64) || !tags.Add(tag))
                    throw new InvalidDataException($"'{Address}' requires distinct, nonblank tags up to 64 characters.");
            if (Meta.Count > 32) throw new InvalidDataException($"'{Address}' has more than 32 metadata properties.");
            foreach (var pair in Meta)
                if (InvalidText(pair.Key, 64) || pair.Value == null || pair.Value.Length > 1024)
                    throw new InvalidDataException($"'{Address}' has invalid metadata.");
        }
    }

    /// <summary>Use an explicit map so renaming enum members cannot silently rename published kinds.</summary>
    public sealed class KindMap<T> where T : struct, Enum
    {
        private readonly Dictionary<T, string> _names = new Dictionary<T, string>();
        private readonly Dictionary<string, T> _values = new Dictionary<string, T>(StringComparer.Ordinal);
        public KindMap(IEnumerable<KeyValuePair<T,string>> names)
        {
            foreach (var pair in names)
            {
                if (ContentEntry.InvalidText(pair.Value, 64))
                    throw new ArgumentException("Supply nonblank kind names of up to 64 characters.");
                _names.Add(pair.Key, pair.Value);
                _values.Add(pair.Value, pair.Key);
            }
        }
        public string this[T value] => _names[value];
        public bool TryGet(string kind, out T value) => _values.TryGetValue(kind ?? "", out value);
    }
}
