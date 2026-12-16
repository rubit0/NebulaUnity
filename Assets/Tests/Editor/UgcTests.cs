using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nebula.Runtime;
using Nebula.Shared;
using Newtonsoft.Json;
using NUnit.Framework;
using UnityEngine;

namespace Nebula.Tests
{
    public sealed class UgcTests
    {
        private string root;
        private UgcServerStub server;
        private Guid id;
        private byte[] png;
        private DateTimeOffset now;

        [SetUp]
        public void Setup()
        {
            root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            id = Guid.NewGuid();
            now = DateTimeOffset.UtcNow;
            var image = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            try
            {
                image.SetPixels(new[] { Color.white, Color.red, Color.white, Color.red });
                image.Apply();
                png = image.EncodeToPNG();
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(image);
            }
            server = new UgcServerStub { Reply = new { item = Info(), pngBase64 = png } };
        }

        [TearDown]
        public void Cleanup()
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, true);
            }
        }

        [Test]
        public async Task PlayerOfflineImageSurvivesRotationWithOpaqueJsonAndOriginalExpiry()
        {
            var secret = Enumerable.Range(1, 32).Select(n => (byte)n).ToArray();
            var metadata = JsonConvert.SerializeObject(new { version = 1, design = new { tags = new[] { "stripe", "水" } } });
            var item = new
            {
                id,
                state = "Private",
                revision = 1,
                sha256 = ArtifactCache.Digest(png),
                byteLength = png.Length,
                width = 2,
                height = 2,
                metadata,
                offlineUntil = now.AddMinutes(10)
            };
            server.Reply = new { item, pngBase64 = png };
            NebulaUgcClient Player(string account, string bearer)
            {
                var api = NebulaApi.ForPlayer(server.Endpoint, account, secret, _ => Task.FromResult(bearer));
                return new NebulaUgcClient(server, root, api.UgcScopeKey(), 102400) { Now = () => now };
            }

            using (var original = Player("owner", "first"))
                await original.DownloadAsync(id);
            using (var other = Player("viewer", "first"))
                Assert.IsNull(other.ReadOffline(id));
            using var restarted = Player("owner", "rotated");
            Assert.AreEqual(metadata, restarted.ReadOffline(id).Item.Metadata);
            now = now.AddMinutes(10);
            Assert.IsNull(restarted.ReadOffline(id));
        }

        [TestCase("Pending")]
        [TestCase("Private")]
        public async Task CreatorCanReopenUntilAccessIsWithdrawn(string state)
        {
            var descriptor = new
            {
                id,
                state,
                revision = 1,
                sha256 = ArtifactCache.Digest(png),
                byteLength = png.Length,
                width = 2,
                height = 2,
                metadata = "",
                offlineUntil = now.AddMinutes(5)
            };
            server.Reply = new { item = descriptor, pngBase64 = png };
            using (var online = Client())
                await online.DownloadAsync(id);
            using var client = Client();
            Assert.AreEqual(state, client.ReadOffline(id).Item.State);
            server.Reply = new { items = new[] { descriptor }, missing = Array.Empty<Guid>() };
            await client.SyncAsync();
            Assert.NotNull(client.ReadOffline(id));
            server.Reply = new { items = Array.Empty<object>(), missing = new[] { id } };
            await client.SyncAsync();
            Assert.IsNull(client.ReadOffline(id));
        }

        [TestCase("Pending")]
        [TestCase("Published")]
        public async Task ShareUsesCurrentRevisionAndHonorsServerPolicy(string state)
        {
            using var client = Client();
            object Receipt(string value, int revision) => new
            {
                id,
                state = value,
                revision,
                sha256 = ArtifactCache.Digest(png),
                byteLength = png.Length,
                width = 2,
                height = 2,
                metadata = ""
            };
            server.Reply = Receipt("Private", 1);
            var image = await client.UploadAsync(png, "", Guid.NewGuid(), UgcVisibility.Private);
            StringAssert.Contains("Private", server.LastBody);
            server.Reply = Receipt(state, 2);
            var shared = await client.ShareAsync(image.Id, image.Revision);
            Assert.AreEqual(state, shared.State);
            Assert.AreEqual($"POST /ugc/{id:D}/share", server.LastPath);
            Assert.AreEqual("{\"visibility\":\"Published\",\"revision\":1}", server.LastBody);
            Assert.IsNull(server.LastKey);
            Assert.IsNull(client.ReadOffline(id));
            Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.ShareAsync(id, 1, UgcVisibility.Private));
        }

        [Test]
        public async Task ExplicitUnlistedOverridesPublicDefaults()
        {
            using var client = Client();
            server.Reply = Info("Pending");
            await client.UploadAsync(png, "", Guid.NewGuid(), UgcVisibility.Unlisted);
            StringAssert.Contains("Unlisted", server.LastBody);
            await client.ShareAsync(id, 1, UgcVisibility.Unlisted);
            StringAssert.Contains("Unlisted", server.LastBody);
        }

        [Test]
        public async Task ReportRequiresAcceptanceAndDoesNotEvictOnPermissionFailure()
        {
            using var client = Client();
            await client.DownloadAsync(id);
            server.Reply = new { accepted = true };
            await client.ReportAsync(id, UgcReportReason.Spam);
            Assert.AreEqual($"POST /ugc/{id:D}/report", server.LastPath);
            Assert.AreEqual("{\"reason\":\"Spam\"}", server.LastBody);
            Assert.IsNull(server.LastKey);
            server.Reply = new { accepted = false };
            Assert.ThrowsAsync<InvalidDataException>(() => client.ReportAsync(id, UgcReportReason.Spam));
            server.Status = 403;
            Assert.ThrowsAsync<NebulaException>(() => client.ReportAsync(id, UgcReportReason.Spam));
            Assert.NotNull(client.ReadOffline(id));
        }

        [Test]
        public async Task UploadUsesExplicitIdempotencyAndRejectsBadInput()
        {
            using var client = Client();
            server.Reply = Info("Pending");
            var key = Guid.NewGuid();
            var response = await client.UploadAsync(png, "stripes", key);
            Assert.AreEqual("Pending", response.State);
            Assert.AreEqual("POST /ugc", server.LastPath);
            StringAssert.Contains("Published", server.LastBody);
            Assert.AreEqual(key.ToString("D"), server.LastKey);
            StringAssert.Contains(Convert.ToBase64String(png), server.LastBody);
            Assert.ThrowsAsync<ArgumentException>(() => client.UploadAsync(png, new string('é', 2049), key));
            Assert.ThrowsAsync<InvalidDataException>(() => client.UploadAsync(new byte[64], "", key));
            Assert.IsNull(client.ReadOffline(id));
        }

        [Test]
        public async Task ReopenOfflineThenWithdrawWithoutFetchingTheImageAgain()
        {
            using (var online = Client())
                CollectionAssert.AreEqual(png, (await online.DownloadAsync(id)).Png);
            using (var other = Client(2))
                Assert.IsNull(other.ReadOffline(id));
            using var client = Client();
            Assert.AreEqual("stripes", client.ReadOffline(id).Item.Metadata);
            int count = 0;
            client.Unavailable += gone =>
            {
                Assert.AreEqual(id, gone);
                count++;
            };
            server.Reply = new { items = new[] { Info("Unlisted") }, missing = Array.Empty<Guid>() };
            await client.SyncAsync();
            Assert.Zero(count);
            server.Reply = new { items = Array.Empty<object>(), missing = new[] { id } };
            await client.SyncAsync();
            Assert.AreEqual("POST /ugc/check", server.LastPath);
            Assert.AreEqual(1, count);
            Assert.IsNull(client.ReadOffline(id));
            Assert.IsEmpty(Directory.GetFiles(root));
        }

        [Test]
        public async Task ExpiryAndDenialRemoveAccessWhileNetworkFailurePreservesLease()
        {
            using var client = Client();
            await client.DownloadAsync(id);
            int count = 0;
            client.Unavailable += _ => count++;
            server.Status = 503;
            Assert.ThrowsAsync<NebulaException>(() => client.SyncAsync());
            Assert.NotNull(client.ReadOffline(id));
            now = now.AddHours(1);
            client.Expire();
            Assert.IsNull(client.ReadOffline(id));
            Assert.AreEqual(1, count);
            server.Status = 0;
            server.Reply = new { item = Info(), pngBase64 = png };
            await client.DownloadAsync(id);
            server.Status = 404;
            Assert.ThrowsAsync<NebulaException>(() => client.DownloadAsync(id));
            Assert.AreEqual(2, count);
            Assert.IsNull(client.ReadOffline(id));
        }

        [Test]
        public async Task TamperedBytesAndMalformedResponsesCannotExtendAccess()
        {
            using var client = Client();
            await client.DownloadAsync(id);
            server.Reply = new { items = Array.Empty<object>(), missing = Array.Empty<Guid>() };
            Assert.ThrowsAsync<InvalidDataException>(() => client.SyncAsync());
            var path = Directory.GetFiles(root).Single();
            var bytes = File.ReadAllBytes(path);
            bytes[bytes.Length - 1] ^= 1;
            File.WriteAllBytes(path, bytes);
            Assert.IsNull(client.ReadOffline(id));
            server.Reply = new { item = Info(), pngBase64 = png.Concat(new byte[] { 1 }).ToArray() };
            Assert.ThrowsAsync<InvalidDataException>(() => client.DownloadAsync(id));
            Assert.IsEmpty(Directory.GetFiles(root));
        }

        [Test]
        public async Task ZeroBudgetStillSupportsLiveWithdrawal()
        {
            using var client = Client(budget: 0);
            await client.DownloadAsync(id);
            Assert.IsNull(client.ReadOffline(id));
            Guid removed = default;
            client.Unavailable += value => removed = value;
            server.Status = 403;
            Assert.ThrowsAsync<NebulaException>(() => client.SyncAsync());
            Assert.AreEqual(id, removed);
        }

        private NebulaUgcClient Client(byte identity = 1, long budget = 102400) =>
            new NebulaUgcClient(server, root, new byte[] { identity }, budget) { Now = () => now };

        private object Info(string state = "Published") => new
        {
            id,
            state,
            revision = 2,
            sha256 = ArtifactCache.Digest(png),
            byteLength = png.Length,
            width = 2,
            height = 2,
            metadata = "stripes",
            offlineUntil = state == "Pending" ? (DateTimeOffset?)null : now.AddHours(1)
        };
    }

    internal sealed class UgcServerStub : INebulaApi
    {
        public string Endpoint => "https://example.invalid/api";

        internal object Reply;
        internal int Status;
        internal string LastKey, LastPath, LastBody;

        public Task<T> SendAsync<T>(string method, string path, object body = null, string key = null,
            string ifMatch = null, string uploadFile = null, IProgress<float> progress = null, CancellationToken ct = default)
        {
            LastKey = key;
            LastPath = method + " " + path;
            LastBody = JsonConvert.SerializeObject(body);
            if (Status != 0)
            {
                throw new NebulaException(Status, "test", "test");
            }
            return Task.FromResult(JsonConvert.DeserializeObject<T>(JsonConvert.SerializeObject(Reply)));
        }
    }
}
