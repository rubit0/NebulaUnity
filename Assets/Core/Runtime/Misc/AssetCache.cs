using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Threading.Tasks;
using Nebula.Shared;
using Newtonsoft.Json;
using UnityEngine;

namespace Nebula.Runtime.Misc
{
    internal sealed class AssetCache
    {
        internal readonly string Root;
        private string IndexPath => Path.Combine(Root, "index.json");

        internal AssetCache(string root) => Root = root;

        internal string DirectoryFor(string id)
        {
            if (!PackageLayout.IsBundleName(id))
                throw new ArgumentException("Expected a single container name.", nameof(id));
            return Path.Combine(Root, id);
        }

        internal string BundlePath(string id, string name = null)
        {
            if (name != null && !PackageLayout.IsBundleName(name))
                throw new ArgumentException("Expected a single bundle name.", nameof(name));
            return Path.Combine(DirectoryFor(id), name ?? id);
        }

        internal async Task Initialize()
        {
            Directory.CreateDirectory(Root);
            if (!File.Exists(IndexPath)) await Store(new AssetsIndex());
        }

        internal async Task<AssetsIndex> Read()
        {
            if (!File.Exists(IndexPath)) return new AssetsIndex();
            var index = JsonConvert.DeserializeObject<AssetsIndex>(await File.ReadAllTextAsync(IndexPath));
            if (index?.Assets == null) throw new InvalidDataException("Missing Assets in index.json.");
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var asset in index.Assets)
            {
                if (!PackageLayout.IsBundleName(asset?.Id) || !ids.Add(asset.Id))
                    throw new InvalidDataException("Invalid or duplicate container ID in index.json.");
                // Previous SDK versions always downloaded the iOS package.
                asset.Platform ??= RuntimePlatform.IPhonePlayer.ToString();
            }
            return index;
        }

        internal async Task Store(AssetsIndex index)
        {
            var temp = Path.Combine(Root, "." + Guid.NewGuid().ToString("N"));
            try
            {
                await File.WriteAllTextAsync(temp, JsonConvert.SerializeObject(index, Formatting.Indented));
                if (File.Exists(IndexPath)) File.Replace(temp, IndexPath, null);
                else File.Move(temp, IndexPath);
            }
            finally
            {
                File.Delete(temp);
            }
        }

        internal void Delete(string id) => RemoveDirectory(DirectoryFor(id));

        private static void RemoveDirectory(string path)
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
        }

        internal static string[] Dependencies(string folder, string id)
        {
            var file = Path.Combine(folder, PackageLayout.DependenciesFile);
            return File.Exists(file) ? PackageLayout.ParseDependencies(File.ReadAllText(file), id) : Array.Empty<string>();
        }

        internal bool HasPackage(string id)
        {
            try
            {
                ValidatePackage(DirectoryFor(id), id);
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                return false;
            }
        }

        private static void ValidatePackage(string folder, string id)
        {
            CheckFile(folder, id);
            foreach (var name in Dependencies(folder, id)) CheckFile(folder, name);
        }

        internal async Task Prune(List<Asset> obsolete, AssetsIndex next)
        {
            var staging = Path.Combine(Root, "." + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
            try
            {
                foreach (var asset in obsolete)
                {
                    var path = DirectoryFor(asset.Id);
                    if (Directory.Exists(path)) Directory.Move(path, Path.Combine(staging, asset.Id));
                }
                await Store(next);
            }
            catch
            {
                foreach (var path in Directory.GetDirectories(staging))
                    Directory.Move(path, DirectoryFor(Path.GetFileName(path)));
                Directory.Delete(staging);
                throw;
            }
            RemoveBackup(staging);
        }

        private static void RemoveBackup(string path)
        {
            // Cleanup errors must not turn a committed index change into a failed operation.
            try { RemoveDirectory(path); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Debug.LogWarning($"Could not remove old Nebula cache files: {e.Message}");
            }
        }

        // Validate the entire package before touching a working version. Keep its directory
        // until the new index has been written so a failed update can be rolled back.
        internal async Task Install(string id, byte[] bytes, AssetsIndex next = null, Action beforeSwap = null)
        {
            var destination = DirectoryFor(id);
            var staging = Path.Combine(Root, "." + Guid.NewGuid().ToString("N"));
            var backup = staging + ".old";
            Directory.CreateDirectory(staging);
            try
            {
                using (var zip = new ZipArchive(new MemoryStream(bytes, false), ZipArchiveMode.Read))
                {
                    foreach (var entry in zip.Entries)
                    {
                        if (entry.FullName != PackageLayout.DependenciesFile && !PackageLayout.IsBundleName(entry.FullName))
                            throw new InvalidDataException("Expected a flat package with bundle files.");
                        entry.ExtractToFile(Path.Combine(staging, entry.FullName));
                    }
                }

                ValidatePackage(staging, id);

                beforeSwap?.Invoke();
                if (Directory.Exists(destination)) Directory.Move(destination, backup);
                try
                {
                    Directory.Move(staging, destination);
                    if (next != null) await Store(next);
                }
                catch
                {
                    if (!Directory.Exists(staging)) RemoveDirectory(destination);
                    if (Directory.Exists(backup)) Directory.Move(backup, destination);
                    throw;
                }
                RemoveBackup(backup);
            }
            finally
            {
                RemoveDirectory(staging);
            }
        }

        private static void CheckFile(string folder, string name)
        {
            var file = new FileInfo(Path.Combine(folder, name));
            if (!file.Exists || file.Length == 0)
                throw new InvalidDataException($"Missing or empty bundle '{name}'.");
        }
    }
}
