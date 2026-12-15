using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using Nebula.Shared.V2;
using Newtonsoft.Json;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEngine;
using UnityEngine.Scripting;

namespace Nebula.Editor.V2
{
    /// <summary>A portable artifact consists of artifact.json and content.zip in the same folder.</summary>
    [Preserve]
    public sealed class StagedArtifact
    {
        [JsonProperty] public string ContainerId { get; private set; }
        [JsonProperty] public string Target { get; private set; }
        [JsonProperty] public string CompatibilityId { get; private set; }
        [JsonProperty] public string Sha256 { get; private set; }
        [JsonProperty] public long ByteLength { get; private set; }
        [JsonProperty] public ContentEntry[] Entries { get; private set; } = Array.Empty<ContentEntry>();
        [JsonProperty] public string SourceFingerprint { get; private set; }
        [JsonIgnore] public string DescriptorPath { get; private set; }
        [JsonIgnore] public string ZipPath => Path.Combine(Path.GetDirectoryName(DescriptorPath), "content.zip");

        private StagedArtifact() { }

        public static StagedArtifact Load(string descriptorPath)
        {
            var item = JsonConvert.DeserializeObject<StagedArtifact>(File.ReadAllText(descriptorPath))
                ?? throw new InvalidDataException("Empty artifact descriptor.");
            item.DescriptorPath = Path.GetFullPath(descriptorPath);
            item.Validate();
            return item;
        }

        internal static StagedArtifact Stage(string containerId, string target, string compatibilityId,
            string directory, string destination, ContentEntry[] entries = null, string fingerprint = null)
        {
            var item = new StagedArtifact
            {
                ContainerId = containerId, Target = target, CompatibilityId = compatibilityId,
                Entries = entries ?? Array.Empty<ContentEntry>(), SourceFingerprint = fingerprint,
                DescriptorPath = Path.GetFullPath(Path.Combine(destination, "artifact.json"))
            };
            item.CheckProfile();
            if (File.Exists(item.DescriptorPath) || File.Exists(item.ZipPath))
                throw new IOException("An artifact already exists in this destination.");
            var root = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (item.ZipPath.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Store the ZIP outside the Content Directory.");
            var files = Directory.GetFiles(root, "*", SearchOption.AllDirectories);
            if (files.Length == 0) throw new InvalidDataException("Empty Content Directory.");
            Directory.CreateDirectory(destination);
            using (var zip = ZipFile.Open(item.ZipPath, ZipArchiveMode.Create))
            {
                foreach (var file in files.OrderBy(path => path, StringComparer.Ordinal))
                {
                    var path = file.Substring(root.Length).Replace('\\', '/');
                    var entry = zip.CreateEntry(path, System.IO.Compression.CompressionLevel.NoCompression);
                    // File timestamps should not change an otherwise identical archive.
                    entry.LastWriteTime = new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
                    using var input = File.OpenRead(file);
                    using var output = entry.Open();
                    input.CopyTo(output);
                }
            }
            item.ByteLength = new FileInfo(item.ZipPath).Length;
            item.Sha256 = item.Hash(default);
            item.Validate();
            using var writer = new StreamWriter(new FileStream(item.DescriptorPath, FileMode.CreateNew));
            writer.Write(JsonConvert.SerializeObject(item, Formatting.Indented));
            return item;
        }

        internal static void CheckContainer(string id)
        {
            if (!Regex.IsMatch(id ?? "", @"\A[A-Za-z0-9_-]{1,128}\z"))
                throw new ArgumentException("Invalid Nebula container ID.");
        }

        internal static void CheckCompatibility(string id)
        {
            if (!Regex.IsMatch(id ?? "", @"\A[A-Za-z0-9_-][A-Za-z0-9_.-]{0,127}\z"))
                throw new ArgumentException("Specify the compatibility ID of the intended player build.");
        }

        private void CheckProfile()
        {
            Entries ??= Array.Empty<ContentEntry>();
            if (Entries.Length > 512 || Entries.Any(e => e == null) ||
                Entries.Select(e => e.Address).Distinct().Count() != Entries.Length ||
                Entries.Select(e => e.Entry).Distinct().Count() != Entries.Length)
                throw new InvalidDataException("A publication must have at most 512 distinct addresses and keys.");
            foreach (var entry in Entries) entry.Validate();
            CheckContainer(ContainerId);
            CheckCompatibility(CompatibilityId);
            if (Target != "Android" && Target != "iOS" && Target != "WebGL" && Target != "VisionOS")
                throw new ArgumentException($"Unsupported Nebula target '{Target}'.");
        }

        private void Validate()
        {
            CheckProfile();
            if (ByteLength <= 0 || ByteLength > 2L * 1024 * 1024 * 1024 ||
                !Regex.IsMatch(Sha256 ?? "", @"\A[a-f0-9]{64}\z"))
                throw new InvalidDataException($"Invalid SHA-256 or byte length for {Target} (2 GiB maximum).");
        }

        internal void Verify(CancellationToken ct)
        {
            Validate();
            if (new FileInfo(ZipPath).Length != ByteLength || Hash(ct) != Sha256)
                throw new InvalidDataException($"Staged ZIP changed for {Target}. Rebuild before publishing.");
        }

        private string Hash(CancellationToken ct)
        {
            using var file = File.OpenRead(ZipPath);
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
    public static class ContentDirectoryBuilder
    {
        /// <summary>Batch mode entry point. Supply -buildTarget, -nebulaCatalog and -nebulaCompatibility.</summary>
        [Preserve]
        public static void BuildFromCommandLine()
        {
            var args = Environment.GetCommandLineArgs();
            string Required(string name)
            {
                var index = Array.IndexOf(args, name);
                if (index < 0 || index + 1 >= args.Length || string.IsNullOrWhiteSpace(args[index + 1]) ||
                    args[index + 1].StartsWith("-", StringComparison.Ordinal))
                    throw new ArgumentException($"Missing {name} argument.");
                return args[index + 1];
            }

            var path = Required("-nebulaCatalog");
            var target = EditorUserBuildSettings.activeBuildTarget;
            var compatibility = Required("-nebulaCompatibility");
            var publication = AssetDatabase.LoadAssetAtPath<NebulaPublication>(path);
            var artifact = publication ? Build(publication, target, compatibility) :
                Build(AssetDatabase.LoadAssetAtPath<NebulaCatalog>(path), target, compatibility);
            Debug.Log("NEBULA_ARTIFACT=" + artifact.DescriptorPath);
        }

        public static StagedArtifact Build(NebulaCatalog catalog, BuildTarget target, string compatibilityId) =>
            Build(catalog, null, target, compatibilityId);

        public static StagedArtifact Build(NebulaPublication publication, BuildTarget target, string compatibilityId)
        {
            if (!publication) throw new ArgumentNullException(nameof(publication));
            return Build(null, publication, target, compatibilityId);
        }

        private static StagedArtifact Build(NebulaCatalog catalog, NebulaPublication publication, BuildTarget target, string compatibilityId)
        {
            if (target != EditorUserBuildSettings.activeBuildTarget)
                throw new InvalidOperationException($"Activate the {target} build profile before building content.");
            StagedArtifact.CheckCompatibility(compatibilityId);
            var wire = target switch
            {
                BuildTarget.Android => "Android",
                BuildTarget.iOS => "iOS",
                BuildTarget.WebGL => "WebGL",
                BuildTarget.VisionOS => "VisionOS",
                _ => throw new ArgumentException($"Unsupported Nebula target {target}.")
            };
            if (publication) catalog = publication.PrepareCatalog();
            var entries = publication ? publication.Items.Select(item => item.Describe()).ToArray() : null;
            var fingerprint = publication ? publication.Fingerprint() : null;
            var job = Path.Combine("Library", "Nebula", "V2", "Builds", Guid.NewGuid().ToString("N"));
            var directory = Path.Combine(job, "content");
            BuildDirectory(catalog, directory);
            return StagedArtifact.Stage(catalog.ContainerId, wire, compatibilityId, directory, job, entries, fingerprint);
        }

        internal static void BuildDirectory(NebulaCatalog catalog, string outputPath)
        {
            if (!catalog) throw new ArgumentNullException(nameof(catalog));
            StagedArtifact.CheckContainer(catalog.ContainerId);
            catalog.Validate(catalog.ContainerId);
            if (catalog.Assets != null)
                foreach (var entry in catalog.Assets)
                    NebulaPublication.CheckSource(LoadableObjectIdEditorUtility.LoadableObjectIdToObject(entry.Asset.LoadableObjectId));
            if (catalog.Prefabs != null)
            foreach (var entry in catalog.Prefabs)
            {
                var asset = LoadableObjectIdEditorUtility.LoadableObjectIdToObject(entry.Prefab.LoadableObjectId);
                if (!(asset is GameObject prefab) || !PrefabUtility.IsPartOfPrefabAsset(prefab))
                    throw new InvalidDataException($"'{entry.Key}' must reference a saved prefab.");
            }
            var root = AssetDatabase.GetAssetPath(catalog);
            if (string.IsNullOrEmpty(root) || !AssetDatabase.IsMainAsset(catalog) || EditorUtility.IsDirty(catalog))
                throw new InvalidOperationException("Save the catalog as a standalone asset before building.");
            if (File.Exists(outputPath) || Directory.Exists(outputPath))
                throw new IOException("Build into a fresh output directory.");
            var target = EditorUserBuildSettings.activeBuildTarget;
            if (!BuildPipeline.IsBuildTargetSupported(BuildPipeline.GetBuildTargetGroup(target), target))
                throw new InvalidOperationException($"Install the Unity build module for {target}.");
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath)));
            var report = BuildPipeline.BuildContentDirectory(new BuildContentDirectoryParameters
            {
                name = catalog.ContainerId,
                outputPath = outputPath,
                rootAssetPaths = new[] { root },
                options = BuildContentOptions.FailBuildWhenErrorsLogged
            });
            if (!report || report.summary.result != BuildResult.Succeeded ||
                !Directory.Exists(outputPath) || !Directory.EnumerateFiles(outputPath, "*", SearchOption.AllDirectories).Any())
                throw new InvalidOperationException($"Content Directory build failed for {target}.");
        }
    }
}
