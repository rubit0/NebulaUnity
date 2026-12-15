using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nebula.Runtime.V2;
using Nebula.Shared.V2;
using NUnit.Framework;

namespace Nebula.Tests
{
    public sealed class AddressTests
    {
        private string root;
        private sealed class Fixture : IConditionalNebulaApi, IArtifactDownload
        {
            public string Endpoint => "https://example.invalid/api/v2";
            internal int Transfers;
            internal bool Incomplete;
            internal bool Interrupt;
            internal string ETag;
            internal string Subject;
            internal Item Package;
            internal Resolution Batch;
            internal Item[] SnapshotItems;
            internal byte[] Data;
            internal int ConditionalHits;

            internal Fixture()
            {
                Subject = new NebulaApi(Endpoint, "app_public").PublicCacheScope;
                Change(1);
            }

            internal void Change(int version)
            {
                using var buffer = new MemoryStream();
                using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
                using (var output = new StreamWriter(zip.CreateEntry("nested/content").Open()))
                    output.Write("Some content for version " + version);
                Data = buffer.ToArray();
                Package = new Item
                {
                    ContainerId = "room", ArtifactId = Guid.NewGuid().ToString(), ReleaseId = Guid.NewGuid().ToString(),
                    Name = "Room", PublicOffline = true, Version = version, Meta = new Dictionary<string, string>(),
                    Sha256 = ArtifactCache.Digest(Data), ByteLength = Data.Length,
                    Entries = Enumerable.Range(1, 50).Select(n => new ContentEntry
                    {
                        Address = "decor/seat-" + n, Entry = "Chair " + n,
                        Kind = n % 2 == 0 ? "Indoor" : "Outdoor", Tags = new[] { "wood" }
                    }).ToArray()
                };
            }

            public Task<(bool NotModified,string ETag,T Value)> GetAsync<T>(string path, string etag, CancellationToken ct)
            {
                if (etag != null && ETag == etag)
                {
                    ConditionalHits++;
                    return Task.FromResult((true, etag, default(T)));
                }
                var value = new Snapshot
                {
                    Target = "Android", Channel = "Production", CompatibilityId = "player-7", Complete = !Incomplete,
                    Items = SnapshotItems ?? new[] { Package }
                };
                return Task.FromResult((false, ETag, (T)(object)value));
            }

            public Task<T> SendAsync<T>(string method, string path, object body = null, string key = null,
                string ifMatch = null, string uploadFile = null, IProgress<float> progress = null, CancellationToken ct = default)
            {
                object result;
                if (path == "/me") result = new IdentityView { SubjectId = Subject };
                else if (path == "/content/resolve") result = Batch ?? new Resolution
                {
                    Items = new[] { Package }, Missing = new[] { "missing", "private" }
                };
                else if (path.EndsWith("/download", StringComparison.Ordinal))
                    result = new DownloadGrant
                    {
                        ArtifactId = Package.ArtifactId, Sha256 = Package.Sha256, ByteLength = Package.ByteLength,
                        ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(2), Url = "https://example.invalid/fixture"
                    };
                else throw new InvalidOperationException("Unexpected API call: " + path);
                return Task.FromResult((T)result);
            }

            public async Task DownloadAsync(DownloadGrant grant, string path, IProgress<float> progress, CancellationToken ct)
            {
                Transfers++;
                await File.WriteAllBytesAsync(path, Data, ct);
                if (Interrupt) throw new OperationCanceledException();
            }
        }

        [SetUp]
        public void Setup() => root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        [TearDown]
        public void Cleanup()
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
        private NebulaClient Client(INebulaApi api, Fixture storage) =>
            new NebulaClient(api, "player-7", Channel.Production, "Android", root, storage);

        [Test]
        public async Task SingleAddressSharesDownloadsAndOldSelectionCannotOpenNewRevision()
        {
            var f = new Fixture();
            using var client = Client(f, f);
            await client.RefreshAsync();
            var entry = client.Find().First();
            Assert.AreEqual(f.Data.Length, await client.GetDownloadSizeAsync(entry.Address));
            await client.DownloadAsync(entry.Address);
            await client.RetainAsync("seat", entry.Address);
            Assert.Zero(await client.TrimAsync(true));
            Assert.Zero(await client.GetDownloadSizeAsync(entry.Address));
            f.Change(2);
            await client.RefreshAsync();
            try { await using var unexpected = await entry.AcquireAsync(); Assert.Fail("Opened stale content."); }
            catch (InvalidOperationException ex) { StringAssert.Contains("Refresh", ex.Message); }
            Assert.AreEqual(1, f.Transfers);
        }

        [TestCase(" Decor")]
        [TestCase("Decor ")]
        [TestCase("Dec\tor")]
        public void KindAliasesMustPassWireValidation(string label)
        {
            Assert.Throws<ArgumentException>(() => new KindMap<Channel>(
                new[] { new KeyValuePair<Channel, string>(Channel.Dev, label) }));
        }

        [Test]
        public async Task InconsistentDigestLengthsCannotReplaceValidCatalog()
        {
            var f = new Fixture();
            using var client = Client(f, f);
            await client.RefreshAsync();
            f.SnapshotItems = new[] { f.Package, new Item
            {
                ContainerId = "other", Name = "Other", Meta = new Dictionary<string, string>(),
                Version = 1, ArtifactId = Guid.NewGuid().ToString(), ReleaseId = Guid.NewGuid().ToString(),
                ByteLength = f.Data.Length + 1, Sha256 = f.Package.Sha256
            } };
            try { await client.RefreshAsync(); Assert.Fail("Accepted conflicting ZIP lengths."); }
            catch (InvalidDataException) { }
            Assert.AreEqual(1, client.Catalog.Count);
            Assert.AreEqual("room", client.Catalog.Single().Key);
        }

        [Test]
        public async Task PartialMissDoesNotEvictUnrelatedEntriesOrOfflineInstallation()
        {
            var f = new Fixture { Batch = new Resolution { Items = Array.Empty<Item>(), Missing = new[] { "decor/seat-1" } } };
            using var client = Client(f, f);
            await client.RefreshAsync();
            await client.DownloadAsync(new[] { "decor/seat-2" });
            var result = await client.ResolveAsync(new[] { "decor/seat-1" });
            Assert.That(result.Missing, Is.EqualTo(new[] { "decor/seat-1" }));
            Assert.IsTrue(client.IsInstalled("decor/seat-2"));
            using var offline = Client(new NebulaApi(f.Endpoint, "app_public"), f);
            await offline.InitializeAsync();
            Assert.IsTrue(offline.IsInstalled("decor/seat-2"));
        }

        [Test]
        public async Task TwoDescriptorsSharingBytesNeedOnlyOneTransferAndOneBudgetReservation()
        {
            var f = new Fixture();
            var other = new Item
            {
                ContainerId = "other", Name = "Other", Meta = new Dictionary<string, string>(),
                Version = 1, ArtifactId = Guid.NewGuid().ToString(), ReleaseId = Guid.NewGuid().ToString(),
                PublicOffline = true, ByteLength = f.Data.Length, Sha256 = f.Package.Sha256,
                Entries = new[] { new ContentEntry { Address = "other/chair", Entry = "Chair" } }
            };
            f.SnapshotItems = new[] { f.Package, other };
            using var client = Client(f, f);
            client.CacheBudgetBytes = f.Data.Length;
            await client.RefreshAsync();
            var addresses = new[] { "decor/seat-1", "other/chair" };
            Assert.AreEqual(f.Data.Length, await client.GetDownloadSizeAsync(addresses));
            await client.DownloadAsync(addresses);
            Assert.AreEqual(1, f.Transfers);
            using var offline = Client(new NebulaApi(f.Endpoint, "app_public"), f);
            await offline.InitializeAsync();
            Assert.AreEqual(2, offline.Catalog.Count);
        }

        [Test]
        public async Task InvalidRetentionNameFailsBeforeAnyDownload()
        {
            var f = new Fixture();
            using var client = Client(f, f);
            await client.RefreshAsync();
            try { await client.RetainAsync(" ", new[] { "decor/seat-1" }); Assert.Fail("Accepted blank name."); }
            catch (ArgumentException) { }
            Assert.Zero(f.Transfers);
            Assert.Zero(client.CachedBytes);
        }

        [Test]
        public async Task DiscoveryBatchOfflineAndInterruptedUpgrade()
        {
            var f = new Fixture { ETag = "first" };
            using var client = Client(f, f);
            await client.RefreshAsync();
            await client.RefreshAsync();
            Assert.AreEqual(1, f.ConditionalHits);
            var all = client.Find(tag: "wood").Select(x => x.Address).ToArray();
            Assert.AreEqual(50, all.Length);
            Assert.AreEqual(25, client.Find(kind: "Outdoor").Count);
            Assert.AreEqual(f.Data.Length, await client.GetDownloadSizeAsync(all));
            await client.DownloadAsync(all);
            Assert.AreEqual(1, f.Transfers);
            Assert.Zero(await client.GetDownloadSizeAsync(all));
            f.Change(2);
            var batch = await client.ResolveAsync(new[] { all[0], all[1], all[1], "private", "missing" });
            Assert.AreEqual(2, batch.Found.Count);
            Assert.AreEqual(f.Data.Length, batch.DownloadBytes);
            Assert.AreEqual(new[] { "missing", "private" }, batch.Missing);
            Assert.AreEqual(1, client.Catalog["room"].Version);
            f.Interrupt = true;
            try { await client.DownloadAsync(all); Assert.Fail("Expected interruption"); }
            catch (OperationCanceledException) { }
            var directory = Directory.GetDirectories(root).Single();
            File.WriteAllText(Path.Combine(directory, "fixture.zip.partial"), "interrupted");
            var orphan = Directory.CreateDirectory(Path.Combine(directory, "open-" + Guid.NewGuid().ToString("N")));
            File.SetLastWriteTimeUtc(Directory.GetFiles(directory, "*.zip").Single(), DateTime.UtcNow.AddDays(-40));

            using var offline = Client(new NebulaApi(f.Endpoint, "app_public"), f);
            await offline.InitializeAsync();
            Assert.IsFalse(Directory.Exists(orphan.FullName));
            Assert.IsEmpty(Directory.GetFiles(directory, "*.partial"));
            Assert.AreEqual(1, offline.Catalog["room"].Version);
            Assert.IsTrue(offline.IsInstalled(all[0]));
            await offline.DownloadAsync(all);
            Assert.AreEqual(2, f.Transfers);
            using var unrelated = Client(new NebulaApi(f.Endpoint, "app_different"), f);
            await unrelated.InitializeAsync();
            Assert.IsEmpty(unrelated.Catalog);
            f.Incomplete = true;
            f.ETag = "second";
            try { await client.RefreshAsync(); Assert.Fail("Expected incomplete snapshot rejection"); }
            catch (InvalidDataException) { }
            Assert.AreEqual(1, client.Catalog["room"].Version);
        }

        [Test]
        public async Task SharedPinsSurviveRemovalAndExpireUnderPressure()
        {
            var f = new Fixture();
            using var client = Client(f, f);
            await client.RefreshAsync();
            var addresses = new[] { "decor/seat-1", "decor/seat-2" };
            await client.RetainAsync("living room", addresses);
            await client.RetainAsync("bedroom", new[] { addresses[1] });
            await client.ReleaseRetentionAsync("living room");
            Assert.Zero(await client.TrimAsync(true));
            Assert.AreEqual(1, f.Transfers);
            using var other = Client(f, f);
            await other.InitializeAsync();
            Assert.Zero(await other.TrimAsync(true));
            await other.ReleaseRetentionAsync("bedroom");
            await client.RetainAsync("preview", addresses, DateTimeOffset.UtcNow.AddDays(-1));
            Assert.AreEqual(f.Data.Length, await client.TrimAsync(true));
            client.CacheBudgetBytes = f.Data.Length - 1;
            try { await client.DownloadAsync(addresses); Assert.Fail("Expected a storage error"); }
            catch (InsufficientStorageException ex) { Assert.AreEqual(f.Data.Length, ex.RequiredBytes); }
            Assert.AreEqual(1, f.Transfers);
        }

        [Test]
        public async Task ActiveRevisionSurvivesUpdateAndConcurrentOpen()
        {
            var f = new Fixture();
            var cache = new ArtifactCache(root);
            Task Install() => cache.InstallAsync(f.Package, (path, ct) => File.WriteAllBytesAsync(path, f.Data, ct), default);
            await Install();
            var old = f.Package;
            var first = await cache.LeaseAsync(old, default);
            var second = await cache.LeaseAsync(old, default);
            Assert.AreEqual(first.Path, second.Path);
            f.Change(2);
            await Install();
            cache.SetRetention("current", new[] { f.Package }, null);
            first.Close();
            Assert.Zero(cache.Trim(0, true));
            Assert.IsTrue(Directory.Exists(second.Path));
            second.Close();
            Assert.AreEqual(old.ByteLength, cache.Trim(0, true));
            Assert.IsTrue(cache.Has(f.Package));
        }

        [TestCase("a//b")]
        [TestCase("a/../b")]
        [TestCase("Bad")]
        [TestCase("a\nb")]
        public void InvalidAddressFailsValidation(string address)
        {
            Assert.Throws<InvalidDataException>(() => new ContentEntry { Address = address, Entry = "chair" }.Validate());
            Assert.Throws<InvalidDataException>(() => new ContentEntry { Address = "decor/chair", Entry = " chair" }.Validate());
        }
    }
}
