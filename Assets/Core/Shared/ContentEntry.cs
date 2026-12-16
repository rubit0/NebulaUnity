using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using UnityEngine.Scripting;

namespace Nebula.Shared
{
    /// <summary>Stable logical address mapped to a Unity load key in one immutable publication.</summary>
    [Serializable, Preserve]
    public sealed class ContentEntry
    {
        /// <summary>Stable address used to resolve this item across releases.</summary>
        [field: UnityEngine.SerializeField]
        public string Address { get; set; }

        /// <summary>Unity load key inside the root bundle.</summary>
        [field: UnityEngine.SerializeField]
        public string Entry { get; set; }

        /// <summary>Optional application-defined label for filtering content.</summary>
        [field: UnityEngine.SerializeField]
        public string Kind { get; set; } = "";

        /// <summary>Application labels associated with this entry.</summary>
        [field: UnityEngine.SerializeField]
        public string[] Tags { get; set; } = Array.Empty<string>();
        /// <summary>Metadata supplied by the publisher. Treat values as untrusted text.</summary>
        public Dictionary<string, string> Meta { get; set; } = new Dictionary<string, string>(StringComparer.Ordinal);

        /// <summary>Checks the length, characters and path segments of a content address.</summary>
        public static bool IsAddress(string value) =>
            !string.IsNullOrEmpty(value) && value.Length <= 160 &&
            Regex.IsMatch(value, @"\A[a-z0-9][a-z0-9_.-]*(/[a-z0-9][a-z0-9_.-]*)*\z");

        /// <summary>Rejects invalid addresses, entry keys, tags and metadata.</summary>
        public void Validate()
        {
            if (!IsAddress(Address))
            {
                throw new InvalidDataException("Use a lowercase address such as decor/chair, up to 160 characters.");
            }
            if (IsInvalidText(Entry, 512))
            {
                throw new InvalidDataException($"'{Address}' needs a Unity entry key of 1–512 characters.");
            }
            Kind ??= "";
            Tags ??= Array.Empty<string>();
            Meta ??= new Dictionary<string, string>(StringComparer.Ordinal);
            if (Kind.Length > 0 && IsInvalidText(Kind, 64))
            {
                throw new InvalidDataException($"'{Address}' has a blank or oversized kind.");
            }
            var tags = new HashSet<string>(StringComparer.Ordinal);
            if (Tags.Length > 32)
            {
                throw new InvalidDataException($"'{Address}' has more than 32 tags.");
            }
            foreach (var tag in Tags)
            {
                if (IsInvalidText(tag, 64) || !tags.Add(tag))
                {
                    throw new InvalidDataException($"'{Address}' requires distinct, nonblank tags up to 64 characters.");
                }
            }
            if (Meta.Count > 32)
            {
                throw new InvalidDataException($"'{Address}' has more than 32 metadata properties.");
            }
            foreach (var pair in Meta)
            {
                if (IsInvalidText(pair.Key, 64) || pair.Value == null || pair.Value.Length > 1024)
                {
                    throw new InvalidDataException($"'{Address}' has invalid metadata.");
                }
            }
        }

        internal static bool IsInvalidText(string value, int limit)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length > limit || value.Trim() != value)
            {
                return true;
            }
            foreach (var character in value)
            {
                if (char.IsControl(character))
                {
                    return true;
                }
            }
            return false;
        }
    }

    /// <summary>Use an explicit map so renaming enum members cannot silently rename published kinds.</summary>
    public sealed class KindMap<T> where T : struct, Enum
    {
        /// <summary>Returns the published label assigned to this enum value.</summary>
        public string this[T value] => _names[value];

        private readonly Dictionary<T, string> _names = new Dictionary<T, string>();
        private readonly Dictionary<string, T> _values = new Dictionary<string, T>(StringComparer.Ordinal);

        /// <summary>Builds a two-way lookup between stable kind labels and enum values.</summary>
        public KindMap(IEnumerable<KeyValuePair<T, string>> names)
        {
            foreach (var pair in names)
            {
                if (ContentEntry.IsInvalidText(pair.Value, 64))
                {
                    throw new ArgumentException("Supply nonblank kind names of up to 64 characters.");
                }
                _names.Add(pair.Key, pair.Value);
                _values.Add(pair.Value, pair.Key);
            }
        }

        /// <summary>Resolves a label to a registered enum value.</summary>
        public bool TryGet(string kind, out T value) => _values.TryGetValue(kind ?? "", out value);
    }
}
