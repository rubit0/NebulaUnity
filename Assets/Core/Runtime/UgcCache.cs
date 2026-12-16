using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Nebula.Shared;
using Newtonsoft.Json;

namespace Nebula.Runtime
{
    // One bounded, credential-scoped file per image. The MAC covers the lease and PNG digest.
    internal sealed class UgcCache
    {
        private readonly byte[] key;
        private readonly string root, prefix;
        private readonly long budget;

        internal UgcCache(string root, byte[] key, long budget)
        {
            this.root = root;
            this.key = key;
            this.budget = budget;
            prefix = ArtifactCache.Digest(key) + "-";
        }

        internal void Remove(Guid id)
        {
            if (Directory.Exists(root))
            {
                File.Delete(PathFor(id));
            }
        }

        internal void Clear()
        {
            if (!Directory.Exists(root))
            {
                return;
            }
            foreach (var file in Directory.EnumerateFiles(root, prefix + "*.ugc"))
            {
                File.Delete(file);
            }
        }

        internal static void Verify(UgcDownload download)
        {
            if (download?.Item == null)
            {
                throw new InvalidDataException("Missing image.");
            }
            download.Item.Validate();
            UgcImage.CheckPng(download.Png, download.Item);
            if (ArtifactCache.Digest(download.Png) != download.Item.Sha256)
            {
                throw new InvalidDataException("Incorrect image digest.");
            }
        }

        internal UgcDownload Read(Guid id, DateTimeOffset now)
        {
            var path = PathFor(id);
            if (!File.Exists(path))
            {
                return null;
            }
            try
            {
                using var input = new BinaryReader(File.OpenRead(path));
                var length = input.ReadInt32();
                if (length <= 0 || length > 65536)
                {
                    throw new InvalidDataException();
                }
                var header = input.ReadBytes(length);
                using var mac = new HMACSHA256(key);
                if (!CryptographicOperations.FixedTimeEquals(mac.ComputeHash(header), input.ReadBytes(32)))
                {
                    throw new InvalidDataException();
                }
                var item = JsonConvert.DeserializeObject<UgcImage>(Encoding.UTF8.GetString(header));
                if (item == null || item.Id != id || !HasValidLease(item, now))
                {
                    throw new InvalidDataException();
                }
                item.Validate();
                if (input.BaseStream.Length - input.BaseStream.Position != item.ByteLength)
                {
                    throw new InvalidDataException();
                }
                var download = new UgcDownload(item, input.ReadBytes(item.ByteLength));
                Verify(download);
                return download;
            }
            catch (Exception ex) when (ex is InvalidDataException || ex is EndOfStreamException || ex is JsonException)
            {
                Remove(id);
                return null;
            }
        }

        internal static bool HasValidLease(UgcImage item, DateTimeOffset now) =>
            item.OfflineUntil > now && item.OfflineUntil <= now.AddHours(24).AddMinutes(1) &&
            (item.State == "Published" || item.State == "Unlisted" || item.State == "Private" || item.State == "Pending");

        internal void Write(UgcDownload download, DateTimeOffset now)
        {
            var item = download.Item;
            var header = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(item));
            long required = header.Length + 36 + download.Png.Length;
            if (!HasValidLease(item, now) || required > budget)
            {
                Remove(item.Id);
                return;
            }
            Directory.CreateDirectory(root);
            var path = PathFor(item.Id);
            var files = new DirectoryInfo(root).GetFiles("*.ugc").Where(f => f.FullName != path)
                .OrderBy(f => f.LastWriteTimeUtc).ToArray();
            long size = files.Sum(f => f.Length);
            foreach (var file in files)
            {
                if (size + required <= budget)
                {
                    break;
                }
                size -= file.Length;
                file.Delete();
            }
            var temp = path + ".tmp";
            try
            {
                using (var output = new BinaryWriter(File.Create(temp)))
                using (var mac = new HMACSHA256(key))
                {
                    output.Write(header.Length);
                    output.Write(header);
                    output.Write(mac.ComputeHash(header));
                    output.Write(download.Png);
                }
                if (File.Exists(path))
                {
                    File.Replace(temp, path, null);
                }
                else
                {
                    File.Move(temp, path);
                }
            }
            finally
            {
                File.Delete(temp);
            }
        }

        private string PathFor(Guid id) => Path.Combine(root, prefix + id.ToString("N") + ".ugc");
    }
}
