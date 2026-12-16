using System;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using UnityEngine.Scripting;

namespace Nebula.Shared
{
    public enum UgcVisibility { Unlisted, Private, Published }
    public enum UgcReportReason { Inappropriate, Harassment, Copyright, Spam, Other }

    [Preserve]
    internal sealed class UgcReportReceipt
    {
        public bool Accepted { get; set; }
    }

    [Preserve]
    public sealed class UgcImage
    {
        [JsonProperty] public Guid Id { get; private set; }
        [JsonProperty] public string State { get; private set; }
        [JsonProperty] public long Revision { get; private set; }
        [JsonProperty] public string Sha256 { get; private set; }
        [JsonProperty] public int ByteLength { get; private set; }
        [JsonProperty] public int Width { get; private set; }
        [JsonProperty] public int Height { get; private set; }
        [JsonProperty] public string Metadata { get; private set; }
        [JsonProperty] public DateTimeOffset? OfflineUntil { get; private set; }

        internal void Validate()
        {
            if (Id == Guid.Empty || Revision < 1 || ByteLength < 1 || ByteLength > 1024 * 1024 ||
                Width < 1 || Width > 1024 || Height < 1 || Height > 1024 ||
                Sha256?.Length != 64 || !System.Text.RegularExpressions.Regex.IsMatch(Sha256, "^[a-f0-9]{64}$") ||
                Metadata?.Contains("\0") == true || Encoding.UTF8.GetByteCount(Metadata ?? "") > 4096 ||
                (State != "Private" && State != "Pending" && State != "Published" && State != "Unlisted"))
                throw new InvalidDataException("Invalid user image descriptor.");
        }

        internal static void CheckPng(byte[] bytes, UgcImage expected = null)
        {
            if (bytes == null || bytes.Length < 33 || bytes.Length > (expected?.ByteLength ?? 1048576))
                throw new InvalidDataException("Expected a PNG up to 1 MiB for upload.");
            int Read(int i) => bytes[i] << 24 | bytes[i+1] << 16 | bytes[i+2] << 8 | bytes[i+3];
            var w = Read(16);
            var h = Read(20);
            if ((uint)Read(0) != 0x89504e47 || Read(4) != 0x0d0a1a0a || Read(8) != 13 ||
                Read(12) != 0x49484452 || w < 1 || h < 1 || w > 1024 || h > 1024 ||
                bytes[24] != 8 || (bytes[25] != 2 && bytes[25] != 6) ||
                bytes[26] != 0 || bytes[27] != 0 || bytes[28] != 0 ||
                expected != null && (w != expected.Width || h != expected.Height || bytes.Length != expected.ByteLength))
                throw new InvalidDataException("Expected an 8-bit RGB or RGBA non-interlaced PNG up to 1024 × 1024.");
        }
    }

    [Preserve]
    public sealed class UgcDownload
    {
        [JsonProperty] public UgcImage Item { get; private set; }
        [JsonProperty("pngBase64")] public byte[] Png { get; private set; }

        internal UgcDownload(UgcImage item, byte[] png) => (Item, Png) = (item, png);
        [JsonConstructor] private UgcDownload() { }
    }

    [Preserve]
    public sealed class UgcCheck
    {
        [JsonProperty] public UgcImage[] Items { get; private set; }
        [JsonProperty] public Guid[] Missing { get; private set; }
    }
}
