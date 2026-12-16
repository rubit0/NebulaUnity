using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Threading.Tasks;
using Nebula.Runtime;
using Nebula.Shared;
using NUnit.Framework;

namespace Nebula.Tests
{
    public sealed class ClientTests
    {
        private string _root;

        [SetUp]
        public void SetUp() => _root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, true);
            }
        }

        [Test]
        public async Task CachedContentRequiresCurrentAuthorizationAndHonorsRollback()
        {
            var f = new ClientFixture { Expire = true };
            using var client = Client(f);
            var entry = (await client.RefreshAsync())["chairs"];
            var results = await Task.WhenAll(entry.InstallAsync(), entry.InstallAsync());
            Assert.AreEqual(2, f.Downloads);
            Assert.AreEqual(2, f.Grants);
            f.Incomplete = true;
            await Expect<InvalidDataException>(() => client.RefreshAsync());
            await entry.InstallAsync();
            Assert.AreEqual(2, f.Grants);
            f.Incomplete = false;
            f.SetVersion(1);
            var rollback = (await client.GetContainerAsync("chairs"))["chairs"];
            Assert.AreEqual(1, rollback.Version);
            await Expect<InvalidOperationException>(() => results[0].OpenAsync());
            var installed = await rollback.InstallAsync();
            f.Deny = true;
            await Expect<NebulaException>(() => installed.OpenAsync());
            await Expect<InvalidOperationException>(() => rollback.InstallAsync());
            f.Deny = false;
            f.Subject = "app:other";
            using var other = Client(f);
            await ((await other.GetContainerAsync("chairs"))["chairs"]).InstallAsync();
            Assert.AreEqual(3, f.Downloads);
            f.Current = null;
            Assert.AreEqual(0, (await other.RefreshAsync()).Count);
        }

        [Test]
        public async Task RejectsUnsafeGrantsAndCorruptionBeforeCommit()
        {
            var f = new ClientFixture { InvalidGrant = true };
            using var client = Client(f);
            var entry = (await client.GetContainerAsync("chairs"))["chairs"];
            await Expect<InvalidDataException>(() => entry.InstallAsync());
            Assert.Zero(f.Downloads);
            f.InvalidGrant = false;
            f.Corrupt = true;
            await Expect<InvalidDataException>(() => entry.InstallAsync());
            Assert.IsEmpty(Directory.GetFiles(_root, "*", SearchOption.AllDirectories));
            f.Corrupt = false;
            await entry.InstallAsync();
            var file = Directory.GetFiles(_root, "*.zip", SearchOption.AllDirectories)[0];
            File.WriteAllBytes(file, new byte[3]);
            await entry.InstallAsync();
            Assert.AreEqual(f.Data, File.ReadAllBytes(file));
            Assert.AreEqual(3, f.Downloads);
        }

        [TestCase("../escaped")]
        [TestCase("/rooted")]
        [TestCase("nested/../../escaped")]
        [TestCase("nested\\escaped")]
        [TestCase("case")]
        [TestCase("link")]
        public async Task UnsafeArchiveDoesNotEscapeStaging(string name)
        {
            using var bytes = new MemoryStream();
            using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, true))
            {
                var entry = zip.CreateEntry(name);
                if (name == "case")
                {
                    zip.CreateEntry("CASE");
                }
                if (name == "link")
                {
                    entry.ExternalAttributes = unchecked((int)0xA0000000);
                }
            }
            var f = new ClientFixture { Data = bytes.ToArray() };
            f.SetVersion(1);
            var cache = new ArtifactCache(_root);
            await Expect<InvalidDataException>(() => cache.InstallAsync(f.Current,
                (path, ct) => File.WriteAllBytesAsync(path, f.Data, ct), default));
            Assert.IsEmpty(Directory.GetFiles(_root));
            Assert.IsEmpty(Directory.GetDirectories(_root));
            Assert.IsFalse(File.Exists(Path.Combine(_root, "escaped")));
        }

        [Test]
        public void RequiresHttpsAndNormalizesEndpoints()
        {
            Assert.Throws<ArgumentException>(() => new NebulaApi("http://example.invalid", "key"));
            Assert.Throws<ArgumentException>(() => new NebulaApi("https://secret@example.invalid", "key"));
            Assert.AreEqual("https://example.invalid/api", NebulaApi.NormalizeEndpoint("https://example.invalid/"));
            Assert.AreEqual("https://example.invalid/nebula/api", NebulaApi.NormalizeEndpoint("https://example.invalid/nebula"));
            Assert.AreEqual("https://example.invalid/nebula/api", NebulaApi.NormalizeEndpoint("https://example.invalid/nebula/api/"));
            Assert.Throws<ArgumentException>(() => NebulaApi.NormalizeEndpoint("https://example.invalid/api/v1/"));
            Assert.AreEqual("https://example.invalid/api", new NebulaApi("https://example.invalid/api/", "key").Endpoint);
        }

        private NebulaClient Client(ClientFixture fixture) =>
            new NebulaClient(fixture, "player-7", Channel.Production, "Android", _root, fixture);

        private static async Task Expect<T>(Func<Task> run) where T : Exception
        {
            try
            {
                await run();
            }
            catch (T)
            {
                return;
            }
            Assert.Fail("Expected " + typeof(T).Name);
        }
    }

    internal sealed class ClientFixture : INebulaApi, IArtifactDownload
    {
        public string Endpoint => "https://example.invalid/api";

        internal string Subject = "app:example";
        internal byte[] Data;
        internal bool Incomplete, Deny, Expire, Corrupt, InvalidGrant;
        internal int Downloads, Grants;
        internal Item Current;

        internal ClientFixture()
        {
            using var bytes = new MemoryStream();
            using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, true))
            using (var stream = zip.CreateEntry("content").Open())
                stream.WriteByte(1);
            Data = bytes.ToArray();
            SetVersion(2);
        }

        public Task<T> SendAsync<T>(string method, string path, object body = null, string key = null,
            string ifMatch = null, string uploadFile = null, IProgress<float> progress = null, CancellationToken ct = default)
        {
            if (Deny)
            {
                throw new NebulaException(403, "forbidden", "Access revoked");
            }
            if (path == "/me")
            {
                return Result<T>(new IdentityView { SubjectId = Subject });
            }
            const string filters = "?channel=Production&target=Android&compatibilityId=player-7";
            if (path == "/catalog" + filters)
            {
                return Result<T>(new Snapshot
                {
                    Target = "Android",
                    Channel = "Production",
                    CompatibilityId = "player-7",
                    Complete = !Incomplete,
                    Items = Current == null ? Array.Empty<Item>() : new[] { Current }
                });
            }
            if (path == "/catalog/chairs" + filters)
            {
                return Result<T>(new Snapshot { Items = new[] { Current } });
            }
            Assert.That(method, Is.EqualTo("POST"));
            Assert.That(path, Is.EqualTo("/artifacts/" + Current.ArtifactId + "/download"));
            Grants++;
            return Result<T>(new DownloadGrant
            {
                ArtifactId = Current.ArtifactId,
                Sha256 = Current.Sha256,
                ByteLength = Current.ByteLength,
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(2),
                Url = InvalidGrant ? "http://example.invalid" : "https://example.invalid?temporary"
            });
        }

        public Task DownloadAsync(DownloadGrant grant, string path, IProgress<float> progress, CancellationToken ct)
        {
            Downloads++;
            if (Expire)
            {
                Expire = false;
                throw new StorageExpiredException();
            }
            File.WriteAllBytes(path, Corrupt ? new byte[Data.Length] : Data);
            return Task.CompletedTask;
        }

        internal void SetVersion(int version)
        {
            Current = new Item
            {
                Entries = new[] { new ContentEntry { Address = "chairs", Entry = "Chair" } },
                Name = "Chairs",
                ContainerId = "chairs",
                ByteLength = Data.Length,
                Version = version,
                Meta = new Dictionary<string, string>(),
                ArtifactId = Guid.NewGuid().ToString(),
                ReleaseId = Guid.NewGuid().ToString(),
                Sha256 = ArtifactCache.Digest(Data)
            };
        }

        private static Task<T> Result<T>(object value) => Task.FromResult((T)value);
    }
}
