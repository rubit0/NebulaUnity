using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using Nebula.Shared;
using Newtonsoft.Json;
using UnityEditor;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Scripting;

namespace Nebula.Editor
{
    /// <summary>Maps a target and address to an ordered set of bundle digests.</summary>
    [Preserve]
    public sealed class BundleBinding
    {
        /// <summary>Unity build target identifier used by the deployment.</summary>
        public string Target { get; set; }
        /// <summary>Stable address used to resolve this item across releases.</summary>
        public string Address { get; set; }
        /// <summary>SHA-256 digest of the transferred bytes.</summary>
        public string Sha256 { get; set; }
        /// <summary>Dependency digests in load order, excluding the root bundle.</summary>
        public string[] Dependencies { get; set; }
    }

    /// <summary>One verified ZIP ready for upload or reuse.</summary>
    [Preserve]
    public sealed class StagedFile
    {
        /// <summary>SHA-256 digest of the transferred bytes.</summary>
        public string Sha256 { get; set; }
        /// <summary>Length of the transferred payload in bytes.</summary>
        public long ByteLength { get; set; }

        /// <summary>Absolute path to the ZIP beside the staged descriptor.</summary>
        [JsonIgnore] public string ZipPath { get; internal set; }

        /// <summary>Unity build target identifier used by the deployment.</summary>
        [JsonIgnore] public string Target { get; internal set; }

        /// <summary>Player compatibility identifier used when building this target.</summary>
        [JsonIgnore] public string CompatibilityId { get; internal set; }
    }

    /// <summary>All files and address bindings staged for a single target.</summary>
    [Preserve]
    public sealed class StagedArtifact
    {
        /// <summary>Container that controls access and release promotion for this item.</summary>
        [JsonProperty] public string ContainerId { get; private set; }

        /// <summary>Unity build target identifier used by the deployment.</summary>
        [JsonProperty] public string Target { get; private set; }

        /// <summary>Player compatibility identifier used when building this target.</summary>
        [JsonProperty] public string CompatibilityId { get; private set; }

        /// <summary>Distinct ZIP files required by this target.</summary>
        [JsonProperty] public StagedFile[] Files { get; private set; }

        /// <summary>Root and dependency assignments for each address.</summary>
        [JsonProperty] public BundleBinding[] Bindings { get; private set; }

        /// <summary>Published entries shared across the release's targets.</summary>
        [JsonProperty] public ContentEntry[] Entries { get; private set; }

        /// <summary>Digest of authoring inputs used to detect stale staging.</summary>
        [JsonProperty] public string SourceFingerprint { get; private set; }

        /// <summary>Absolute path to the staged artifact descriptor.</summary>
        [JsonIgnore] public string DescriptorPath { get; private set; }

        /// <summary>Combined size of all distinct staged ZIPs in bytes.</summary>
        [JsonIgnore] public long ByteLength => Files.Sum(f => f.ByteLength);

        private StagedArtifact()
        {
        }

        /// <summary>Reads a staged descriptor and resolves its adjacent ZIP paths.</summary>
        public static StagedArtifact Load(string descriptorPath)
        {
            var item = JsonConvert.DeserializeObject<StagedArtifact>(File.ReadAllText(descriptorPath))
                ?? throw new InvalidDataException("Empty artifact descriptor.");
            item.DescriptorPath = Path.GetFullPath(descriptorPath);
            item.Validate();
            return item;
        }

        internal static StagedArtifact Stage(string containerId, string target, string compatibilityId,
            string destination, ContentEntry[] entries, string fingerprint,
            Dictionary<string, string> roots, Func<string, string[]> dependencies)
        {
            Directory.CreateDirectory(destination);
            var item = new StagedArtifact
            {
                ContainerId = containerId,
                Target = target,
                CompatibilityId = compatibilityId,
                Entries = entries,
                SourceFingerprint = fingerprint,
                DescriptorPath = Path.GetFullPath(Path.Combine(destination, "artifact.json"))
            };
            item.CheckProfile();
            var hashes = new Dictionary<string, string>();
            var files = new Dictionary<string, StagedFile>();
            string Pack(string path)
            {
                if (hashes.TryGetValue(path, out var existing))
                {
                    return existing;
                }
                var temp = Path.Combine(destination, Guid.NewGuid().ToString("N") + ".tmp");
                try
                {
                    using (var zip = ZipFile.Open(temp, ZipArchiveMode.Create))
                    {
                        var entry = zip.CreateEntry("content", System.IO.Compression.CompressionLevel.NoCompression);
                        entry.LastWriteTime = new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
                        using var input = File.OpenRead(path);
                        using var output = entry.Open();
                        input.CopyTo(output);
                    }
                    var digest = Hash(temp, default);
                    if (files.TryAdd(digest, new StagedFile { Sha256 = digest, ByteLength = new FileInfo(temp).Length }))
                    {
                        File.Move(temp, Path.Combine(destination, digest + ".zip"));
                    }
                    return hashes[path] = digest;
                }
                finally
                {
                    File.Delete(temp);
                }
            }

            item.Bindings = entries.Select(e => new BundleBinding
            {
                Target = target,
                Address = e.Address,
                Sha256 = Pack(roots[e.Address]),
                Dependencies = dependencies(roots[e.Address]).Select(Pack).Distinct().ToArray()
            }).ToArray();
            item.Files = files.Values.OrderBy(f => f.Sha256, StringComparer.Ordinal).ToArray();
            item.Validate();
            using var writer = new StreamWriter(new FileStream(item.DescriptorPath, FileMode.CreateNew));
            writer.Write(JsonConvert.SerializeObject(item, Formatting.Indented));
            return item;
        }

        internal static void CheckContainer(string id)
        {
            if (!Regex.IsMatch(id ?? "", @"\A[A-Za-z0-9_-]{1,128}\z"))
            {
                throw new ArgumentException("Invalid Nebula container ID.");
            }
        }

        internal static void CheckCompatibility(string id)
        {
            if (!Regex.IsMatch(id ?? "", @"\A[A-Za-z0-9_-][A-Za-z0-9_.-]{0,127}\z"))
            {
                throw new ArgumentException("Specify the compatibility ID of the intended player build.");
            }
        }

        internal void Verify(CancellationToken ct)
        {
            Validate();
            foreach (var file in Files)
            {
                if (new FileInfo(file.ZipPath).Length != file.ByteLength || Hash(file.ZipPath, ct) != file.Sha256)
                {
                    throw new InvalidDataException($"Staged ZIP changed for {Target}. Rebuild before publishing.");
                }
            }
        }

        private void CheckProfile()
        {
            Entries ??= Array.Empty<ContentEntry>();
            if (Entries.Length == 0 || Entries.Length > 512 || Entries.Any(e => e == null) ||
                Entries.Select(e => e.Address).Distinct().Count() != Entries.Length ||
                Entries.Select(e => e.Entry).Distinct().Count() != Entries.Length)
            {
                throw new InvalidDataException("A publication must have at most 512 distinct addresses and keys.");
            }
            foreach (var entry in Entries)
            {
                entry.Validate();
            }
            CheckContainer(ContainerId);
            CheckCompatibility(CompatibilityId);
            if (Target != "Android" && Target != "iOS" && Target != "WebGL" && Target != "VisionOS")
            {
                throw new ArgumentException($"Unsupported Nebula target '{Target}'.");
            }
        }

        private void Validate()
        {
            CheckProfile();
            if (Files == null || Bindings?.Length != Entries.Length)
            {
                throw new InvalidDataException("Rebuild this target as AssetBundles.");
            }
            var hashes = new HashSet<string>();
            foreach (var file in Files)
            {
                if (file == null || file.ByteLength <= 0 || file.ByteLength > 2L * 1024 * 1024 * 1024 ||
                    !Regex.IsMatch(file.Sha256 ?? "", @"\A[a-f0-9]{64}\z") || !hashes.Add(file.Sha256))
                {
                    throw new InvalidDataException("Invalid or repeated staged bundle.");
                }
                file.Target = Target;
                file.CompatibilityId = CompatibilityId;
                file.ZipPath = Path.Combine(Path.GetDirectoryName(DescriptorPath), file.Sha256 + ".zip");
            }
            var addresses = new HashSet<string>(Entries.Select(e => e.Address));
            var used = new HashSet<string>();
            foreach (var b in Bindings)
            {
                if (b?.Target != Target || !addresses.Remove(b.Address) || b.Dependencies == null ||
                    b.Dependencies.Append(b.Sha256).Distinct().Count() != b.Dependencies.Length + 1)
                {
                    throw new InvalidDataException("Invalid address binding.");
                }
                used.Add(b.Sha256);
                used.UnionWith(b.Dependencies);
            }
            if (!used.SetEquals(hashes))
            {
                throw new InvalidDataException("Missing or unused staged bundle.");
            }
        }

        private static string Hash(string path, CancellationToken ct)
        {
            using var file = File.OpenRead(path);
            using var hash = SHA256.Create();
            var buffer = new byte[81920];
            int count;
            while ((count = file.Read(buffer, 0, buffer.Length)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                hash.TransformBlock(buffer, 0, count, buffer, 0);
            }
            hash.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            return BitConverter.ToString(hash.Hash).Replace("-", "").ToLowerInvariant();
        }
    }

    /// <summary>Build and stage a single catalog for the active build profile.</summary>
    public static class BundleBuilder
    {
        /// <summary>Batch mode entry point. Supply -buildTarget, -nebulaPublication and -nebulaCompatibility.</summary>
        [Preserve]
        public static void BuildFromCommandLine()
        {
            var args = Environment.GetCommandLineArgs();
            string Required(string name)
            {
                var index = Array.IndexOf(args, name);
                if (index < 0 || index + 1 >= args.Length || string.IsNullOrWhiteSpace(args[index + 1]) ||
                    args[index + 1].StartsWith("-", StringComparison.Ordinal))
                {
                    throw new ArgumentException($"Missing {name} argument.");
                }
                return args[index + 1];
            }

            var path = Required("-nebulaPublication");
            var target = EditorUserBuildSettings.activeBuildTarget;
            var compatibility = Required("-nebulaCompatibility");
            var publication = AssetDatabase.LoadAssetAtPath<NebulaPublication>(path);
            var artifact = Build(publication, target, compatibility);
            Debug.Log("NEBULA_ARTIFACT=" + artifact.DescriptorPath);
        }

        /// <summary>Builds and stages a publication for the active Unity target.</summary>
        public static StagedArtifact Build(NebulaPublication publication, BuildTarget target, string compatibilityId)
        {
            if (!publication)
            {
                throw new ArgumentNullException(nameof(publication));
            }
            if (target != EditorUserBuildSettings.activeBuildTarget)
            {
                throw new InvalidOperationException($"Activate the {target} build profile before building content.");
            }
            StagedArtifact.CheckCompatibility(compatibilityId);
            var wire = target switch
            {
                BuildTarget.Android => "Android",
                BuildTarget.iOS => "iOS",
                BuildTarget.WebGL => "WebGL",
                BuildTarget.VisionOS => "VisionOS",
                _ => throw new ArgumentException($"Unsupported Nebula target {target}.")
            };
            var errors = publication.Validate();
            if (errors.Count != 0)
            {
                throw new InvalidDataException(errors[0].Message);
            }
            var job = Path.Combine("Library", "Nebula", "Builds", Guid.NewGuid().ToString("N"));
            return BuildAt(publication, wire, compatibilityId, job);
        }

        internal static StagedArtifact BuildAt(NebulaPublication publication, string wire, string compatibilityId, string job)
        {
            var output = Path.Combine(job, "bundles");
            Directory.CreateDirectory(output);
            var roots = new Dictionary<string, string>();
            var builds = new List<AssetBundleBuild>();
            var paths = publication.Items.ToDictionary(i => AssetDatabase.GetAssetPath(i.Source));
            var owners = new Dictionary<string, SortedSet<string>>();
            var scenes = new Dictionary<string, string>();
            string Name(string id) => "nebula_" + Hash128.Compute(publication.ContainerId + "/" + id);
            foreach (var pair in paths)
            {
                var item = pair.Value;
                var sources = new List<string> { pair.Key };
                string sceneBundle = null;
                if (item.Source is NebulaSceneReference scene)
                {
                    var path = AssetDatabase.GUIDToAssetPath(scene.SceneGuid);
                    if (scene.ScenePath != path)
                    {
                        scene.ScenePath = path;
                        EditorUtility.SetDirty(scene);
                        AssetDatabase.SaveAssetIfDirty(scene);
                    }
                    sources.Add(path);
                    sceneBundle = Name("scene/" + path + "/" + AssetDatabase.GetAssetDependencyHash(path));
                    if (builds.All(b => b.assetBundleName != sceneBundle))
                    {
                        builds.Add(new AssetBundleBuild { assetBundleName = sceneBundle, assetNames = new[] { path } });
                    }
                }
                var name = Name("item/" + item.Address + "/" + NebulaPublication.DependencyFingerprint(item.Source));
                roots.Add(item.Address, Path.Combine(output, name));
                builds.Add(new AssetBundleBuild
                {
                    assetBundleName = name,
                    assetNames = new[] { pair.Key },
                    addressableNames = new[] { "root" }
                });
                if (sceneBundle != null)
                {
                    scenes[name] = sceneBundle;
                }
                foreach (var path in AssetDatabase.GetDependencies(sources.ToArray(), true))
                {
                    if (paths.ContainsKey(path) || !path.StartsWith("Assets/", StringComparison.Ordinal) ||
                        path.Contains("/Editor/") || path.EndsWith(".unity") || path.EndsWith(".cs") ||
                        path.EndsWith(".dll") || path.EndsWith(".asmdef") || AssetDatabase.IsValidFolder(path))
                    {
                        continue;
                    }
                    if (!owners.TryGetValue(path, out var set))
                    {
                        owners[path] = set = new SortedSet<string>(StringComparer.Ordinal);
                    }
                    set.Add(item.Address);
                }
            }
            // Only group assets required by exactly the same roots.
            foreach (var group in owners.Where(p => p.Value.Count > 1).GroupBy(p => string.Join("/", p.Value)))
            {
                var assets = group.Select(p => p.Key).OrderBy(p => p, StringComparer.Ordinal).ToArray();
                var revision = string.Join("/", assets.Select(p => AssetDatabase.GetAssetDependencyHash(p).ToString()));
                builds.Add(new AssetBundleBuild
                {
                    assetBundleName = Name("shared/" + group.Key + "/" + revision),
                    assetNames = assets
                });
            }

            var types = publication.Items.ToDictionary(i => roots[i.Address], i => i.Source.GetType());
            var entries = publication.Items.Select(item => item.Describe()).ToArray();
            var fingerprint = publication.Fingerprint();
            var container = publication.ContainerId;
            var manifest = BuildPipeline.BuildAssetBundles(output, builds.ToArray(),
                BuildAssetBundleOptions.ChunkBasedCompression | BuildAssetBundleOptions.StrictMode,
                EditorUserBuildSettings.activeBuildTarget);
            if (!manifest)
            {
                throw new InvalidDataException("AssetBundle build failed. Check the Unity Console.");
            }
            string[] Dependencies(string root)
            {
                var result = new List<string>();
                var visiting = new HashSet<string>();
                void Visit(string name)
                {
                    var path = Path.Combine(output, name);
                    if (result.Contains(path))
                    {
                        return;
                    }
                    if (!visiting.Add(name))
                    {
                        throw new InvalidDataException("Circular bundle reference: " + name);
                    }
                    foreach (var dep in manifest.GetDirectDependencies(name).OrderBy(d => d, StringComparer.Ordinal))
                    {
                        Visit(dep);
                    }
                    if (scenes.TryGetValue(name, out var scene))
                    {
                        Visit(scene);
                    }
                    visiting.Remove(name);
                    result.Add(path);
                }
                Visit(Path.GetFileName(root));
                result.RemoveAt(result.Count - 1);
                return result.ToArray();
            }
            try
            {
                ValidateRoots(types, Dependencies);
                return StagedArtifact.Stage(container, wire, compatibilityId, job, entries, fingerprint, roots, Dependencies);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(manifest);
                Directory.Delete(output, true);
            }
        }

        internal static void ValidateRoots(Dictionary<string, Type> types, Func<string, string[]> dependencies)
        {
            // Validate actual serialized output. Release dependencies after their last consumer.
            var plans = types.Keys.ToDictionary(root => root, root => dependencies(root).Append(root).ToArray());
            var remaining = plans.Values.SelectMany(p => p).GroupBy(p => p).ToDictionary(g => g.Key, g => g.Count());
            var mounted = new Dictionary<string, AssetBundle>();
            try
            {
                foreach (var plan in plans)
                {
                    foreach (var path in plan.Value)
                    {
                        if (mounted.ContainsKey(path))
                        {
                            continue;
                        }
                        var bundle = AssetBundle.LoadFromFile(path);
                        if (!bundle)
                        {
                            throw new InvalidDataException($"Cannot open built bundle {path}.");
                        }
                        mounted.Add(path, bundle);
                    }
                    var expected = types[plan.Key];
                    var asset = mounted[plan.Key].LoadAsset("root", expected);
                    if (!asset || !expected.IsInstanceOfType(asset))
                    {
                        throw new InvalidDataException($"Expected {expected.Name} at root of {plan.Key}.");
                    }
                    foreach (var path in plan.Value.Reverse())
                    {
                        if (--remaining[path] != 0)
                        {
                            continue;
                        }
                        mounted[path].Unload(true);
                        mounted.Remove(path);
                    }
                }
            }
            finally
            {
                foreach (var bundle in mounted.Values.Reverse())
                {
                    bundle.Unload(true);
                }
            }
        }
    }
}
