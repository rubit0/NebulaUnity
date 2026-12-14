using System;
using System.IO;
using System.Linq;

namespace Nebula.Shared
{
    /// <summary>Both the publisher and the cache use flat bundle names.</summary>
    public static class PackageLayout
    {
        public const string DependenciesFile = "content.txt";

        private static readonly char[] InvalidCharacters = Path.GetInvalidFileNameChars()
            .Concat(new[] { '/', '\\', ':', ',' }).ToArray();

        public static bool IsBundleName(string name) =>
            !string.IsNullOrWhiteSpace(name) && name == name.Trim() &&
            !name.StartsWith(".", StringComparison.Ordinal) && !name.EndsWith(".", StringComparison.Ordinal) &&
            name.IndexOfAny(InvalidCharacters) < 0 &&
            !string.Equals(name, DependenciesFile, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(name, "index.json", StringComparison.OrdinalIgnoreCase);

        public static string[] ParseDependencies(string content, string main)
        {
            var names = content.Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(name => name.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (names.Any(name => !IsBundleName(name) || string.Equals(name, main, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Invalid dependency name in " + DependenciesFile);
            return names;
        }
    }
}
