using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using Nebula.Shared;
using UnityEditor;
using UnityEngine;

namespace Nebula.Editor
{
    /// <summary>Build a Nebula zip locally without credentials, network access or changes to importer labels.</summary>
    public static class NebulaPackageBuilder
    {
        public static RuntimePlatform GetPlatform(BuildTarget target) => target switch
        {
            BuildTarget.iOS => RuntimePlatform.IPhonePlayer,
            BuildTarget.Android => RuntimePlatform.Android,
            BuildTarget.WebGL => RuntimePlatform.WebGLPlayer,
            BuildTarget.VisionOS => RuntimePlatform.VisionOS,
            _ => throw new ArgumentOutOfRangeException(nameof(target), target, "Unsupported Nebula build target.")
        };

        /// <summary>Write a new zip to outputPath. Existing files are never overwritten.</summary>
        public static void Build(AssetProxy proxy, BuildTarget target, string outputPath)
        {
            if (!proxy) throw new ArgumentNullException(nameof(proxy));
            BuildBundles(Collect(proxy), target, outputPath);
        }

        internal static void BuildBundles(AssetBundleBuild[] builds, BuildTarget target, string outputPath)
        {
            if (File.Exists(outputPath)) throw new IOException($"Package already exists: {outputPath}");
            GetPlatform(target);
            if (!BuildPipeline.IsBuildTargetSupported(BuildPipeline.GetBuildTargetGroup(target), target))
                throw new InvalidOperationException($"Install the Unity build module for {target}.");
            var temp = Path.Combine("Library", "Nebula", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temp);
            try
            {
                var manifest = BuildPipeline.BuildAssetBundles(temp, builds, BuildAssetBundleOptions.StrictMode | BuildAssetBundleOptions.ChunkBasedCompression, target);
                if (!manifest) throw new InvalidOperationException($"AssetBundle build failed for {target}.");
                var names = manifest.GetAllAssetBundles();
                if (builds.Any(build => !names.Contains(build.assetBundleName, StringComparer.OrdinalIgnoreCase)))
                    throw new InvalidDataException($"Unity omitted a required bundle for {target}.");

                var zip = Path.Combine(temp, ".package.zip");
                WriteArchive(temp, builds[0].assetBundleName, names, zip);
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath)));
                File.Move(zip, outputPath);
            }
            finally
            {
                if (Directory.Exists(temp)) Directory.Delete(temp, true);
            }
        }

        internal static AssetBundleBuild[] Collect(AssetProxy proxy)
        {
            if (!PackageLayout.IsBundleName(proxy.Id))
                throw new ArgumentException("The proxy must have a valid container ID.");
            var path = AssetDatabase.GetAssetPath(proxy);
            if (string.IsNullOrEmpty(path)) throw new ArgumentException("Save the proxy in the folder to publish.");
            var folder = Path.GetDirectoryName(path).Replace('\\', '/');
            var builds = new List<AssetBundleBuild>();
            var dependencies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var name in proxy.Dependencies ?? new List<string>())
            {
                if (!PackageLayout.IsBundleName(name) || name.Equals(proxy.Id, StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException($"Invalid dependency '{name}'.");
                if (!dependencies.Add(name)) continue;
                builds.Add(Definition(name, AssetDatabase.GetAssetPathsFromAssetBundle(name)));
            }

            var assets = AssetDatabase.FindAssets("", new[] { folder }).Select(AssetDatabase.GUIDToAssetPath)
                .Where(p => p != path && !dependencies.Contains(AssetDatabase.GetImplicitAssetBundleName(p)));
            builds.Insert(0, Definition(proxy.Id, assets));
            return builds.ToArray();
        }

        private static AssetBundleBuild Definition(string name, IEnumerable<string> paths)
        {
            var files = paths.Where(p => !AssetDatabase.IsValidFolder(p) &&
                !p.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) &&
                AssetDatabase.GetMainAssetTypeAtPath(p) != typeof(AssetProxy)).Distinct().ToArray();
            if (files.Length == 0) throw new InvalidOperationException($"Bundle '{name}' is missing or empty.");
            return new AssetBundleBuild { assetBundleName = name, assetNames = files };
        }

        internal static void WriteArchive(string folder, string id, string[] names, string output)
        {
            if (!PackageLayout.IsBundleName(id) || !names.Contains(id, StringComparer.OrdinalIgnoreCase) ||
                names.Any(n => !PackageLayout.IsBundleName(n)))
                throw new InvalidDataException("Invalid package manifest.");
            using var zip = ZipFile.Open(output, ZipArchiveMode.Create);
            var dependencies = new List<string>();
            foreach (var name in names)
            {
                var main = name.Equals(id, StringComparison.OrdinalIgnoreCase);
                zip.CreateEntryFromFile(Path.Combine(folder, name), main ? id : name, System.IO.Compression.CompressionLevel.NoCompression);
                if (!main) dependencies.Add(name);
            }
            if (dependencies.Count == 0) return;
            using var writer = new StreamWriter(zip.CreateEntry(PackageLayout.DependenciesFile).Open());
            writer.Write(string.Join(",", dependencies));
        }
    }
}
