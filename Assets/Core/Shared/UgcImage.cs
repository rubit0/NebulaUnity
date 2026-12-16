using System;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using UnityEngine.Scripting;

namespace Nebula.Shared
{
    /// <summary>The requested audience for a user-created image.</summary>
    public enum UgcVisibility
    {
        Unlisted,
        Private,
        Published
    }
    /// <summary>The category submitted with a moderation report.</summary>
    public enum UgcReportReason
    {
        Inappropriate,
        Harassment,
        Copyright,
        Spam,
        Other
    }

    [Preserve]
    internal sealed class UgcReportReceipt
    {
        public bool Accepted { get; set; }
    }

    /// <summary>Server descriptor for an image and its current visibility.</summary>
    [Preserve]
    public sealed class UgcImage
    {
        /// <summary>Stable identifier for this image.</summary>
        [JsonProperty] public Guid Id { get; private set; }

        /// <summary>Server visibility or moderation state at the time of this response.</summary>
        [JsonProperty] public string State { get; private set; }

        /// <summary>Revision required when submitting a private image for sharing.</summary>
        [JsonProperty] public long Revision { get; private set; }

        /// <summary>SHA-256 digest of the transferred bytes.</summary>
        [JsonProperty] public string Sha256 { get; private set; }

        /// <summary>Length of the transferred payload in bytes.</summary>
        [JsonProperty] public int ByteLength { get; private set; }

        /// <summary>Image width in pixels.</summary>
        [JsonProperty] public int Width { get; private set; }

        /// <summary>Image height in pixels.</summary>
        [JsonProperty] public int Height { get; private set; }

        /// <summary>Opaque application text. Never interpret it as a file path or executable code.</summary>
        [JsonProperty] public string Metadata { get; private set; }

        /// <summary>Last authorized offline access time. Upload and sharing receipts have no lease.</summary>
        [JsonProperty] public DateTimeOffset? OfflineUntil { get; private set; }

        internal void Validate()
        {
            if (Id == Guid.Empty || Revision < 1 || ByteLength < 1 || ByteLength > 1024 * 1024 ||
                Width < 1 || Width > 1024 || Height < 1 || Height > 1024 ||
                Sha256?.Length != 64 || !System.Text.RegularExpressions.Regex.IsMatch(Sha256, "^[a-f0-9]{64}$") ||
                Metadata?.Contains("\0") == true || Encoding.UTF8.GetByteCount(Metadata ?? "") > 4096 ||
                (State != "Private" && State != "Pending" && State != "Published" && State != "Unlisted"))
            {
                throw new InvalidDataException("Invalid user image descriptor.");
            }
        }

        internal static void CheckPng(byte[] bytes, UgcImage expected = null)
        {
            if (bytes == null || bytes.Length < 33 || bytes.Length > (expected?.ByteLength ?? 1048576))
            {
                throw new InvalidDataException("Expected a PNG up to 1 MiB for upload.");
            }
            int Read(int i) => bytes[i] << 24 | bytes[i + 1] << 16 | bytes[i + 2] << 8 | bytes[i + 3];
            var w = Read(16);
            var h = Read(20);
            if ((uint)Read(0) != 0x89504e47 || Read(4) != 0x0d0a1a0a || Read(8) != 13 ||
                Read(12) != 0x49484452 || w < 1 || h < 1 || w > 1024 || h > 1024 ||
                bytes[24] != 8 || (bytes[25] != 2 && bytes[25] != 6) ||
                bytes[26] != 0 || bytes[27] != 0 || bytes[28] != 0 ||
                expected != null && (w != expected.Width || h != expected.Height || bytes.Length != expected.ByteLength))
            {
                throw new InvalidDataException("Expected an 8-bit RGB or RGBA non-interlaced PNG up to 1024 × 1024.");
            }
        }
    }

    /// <summary>A verified image and the descriptor that authorizes it.</summary>
    [Preserve]
    public sealed class UgcDownload
    {
        /// <summary>Image metadata and the server-issued offline deadline.</summary>
        [JsonProperty] public UgcImage Item { get; private set; }

        /// <summary>Encoded PNG bytes. The caller owns any decoded texture.</summary>
        [JsonProperty("pngBase64")] public byte[] Png { get; private set; }

        internal UgcDownload(UgcImage item, byte[] png) => (Item, Png) = (item, png);

        [JsonConstructor] private UgcDownload()
        {
        }
    }

    /// <summary>Visibility results for the requested image IDs.</summary>
    [Preserve]
    public sealed class UgcCheck
    {
        /// <summary>Descriptors visible to this identity, without image bytes.</summary>
        [JsonProperty] public UgcImage[] Items { get; private set; }

        /// <summary>Requested identifiers that were unavailable to this identity.</summary>
        [JsonProperty] public Guid[] Missing { get; private set; }
    }
}
