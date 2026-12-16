using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nebula.Runtime;
using Nebula.Shared;
using NUnit.Framework;

namespace Nebula.Tests
{
    public sealed class AddressTests
    {
        private string root;

        [SetUp]
        public void Setup() => root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));

        [TearDown]
        public void Cleanup()
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, true);
            }
        }

        [Test]
        public async Task BatchBoundsConcurrentTransfers()
        {
            var f = new AddressFixture { Pause = new TaskCompletionSource<bool>(), Files = new Dictionary<string, byte[]>() };
            f.Change(1, 6);
            for (int i = 0; i < f.Items.Length; i++)
            {
                var source = new AddressFixture();
                source.Change(i + 1, 1);
                f.Items[i].Sha256 = source.Package.Sha256;
                f.Items[i].ByteLength = source.Data.Length;
                f.Files.Add(source.Package.Sha256, source.Data);
            }
            using var client = Client(f, f);
            await client.RefreshAsync();
            var download = client.DownloadAsync(f.Items.Select(i => i.Address));
            var deadline = Task.Delay(5000);
            while (!download.IsCompleted && f.Transfers < 4 && !deadline.IsCompleted)
            {
                await Task.Yield();
            }
            int simultaneous = f.Transfers;
            f.Pause.SetResult(true);
            await download;
            Assert.AreEqual(4, simultaneous);
            Assert.AreEqual(6, f.Transfers);
        }

        [Test]
        public async Task InterruptedTransferRetriesAndKeepsVerifiedBytes()
        {
            var f = new AddressFixture { Disconnects = 1 };
            using var client = Client(f, f);
            await client.RefreshAsync();
            await client.DownloadAsync("decor/seat-1");
            await client.DownloadAsync("decor/seat-2");
            Assert.AreEqual(2, f.Transfers);
            Assert.IsTrue(client.IsInstalled("decor/seat-2"));
        }

        [Test]
        public void RetryPolicyLimitsReadsAndCancelsBackoff()
        {
            var policy = new TransferPolicy();
            Assert.IsTrue(TransferPolicy.SafeRequest("POST", "/content/resolve"));
            Assert.IsTrue(TransferPolicy.SafeRequest("POST", "/artifacts/123/download"));
            Assert.IsFalse(TransferPolicy.SafeRequest("POST", "/auth/refresh"));
            Assert.IsFalse(TransferPolicy.SafeRequest("POST", "/releases"));
            Assert.IsTrue(policy.CanRetry(2, 503, 0));
            Assert.IsFalse(policy.CanRetry(3, 503, 0));
            Assert.IsFalse(policy.CanRetry(0, 429, 60));
            Assert.IsFalse(policy.CanRetry(0, 403, 0));
            Assert.IsFalse(new TransferPolicy(30, 0).CanRetry(0, 0, 0));
            using var cancel = new CancellationTokenSource();
            var delay = policy.WaitAsync(0, 0, cancel.Token);
            cancel.Cancel();
            Assert.IsTrue(delay.IsCanceled);
        }

        [Test]
        public void RuntimeSettingsAndProjectSettingsUseSeparateConfiguration()
        {
            var settings = UnityEngine.ScriptableObject.CreateInstance<Nebula.Shared.NebulaSettings>();
            try
            {
                settings.Endpoint = "https://example.invalid";
                settings.PublicAppKey = "app_fixture";
                Assert.AreEqual("1", settings.ContentCompatibilityVersion);
                Assert.AreEqual(Channel.Production, settings.Channel);
                using var client = NebulaClient.Create(settings, target: "Android");
                Assert.AreEqual(1024L * 1024 * 1024, client.CacheBudgetBytes);
                settings.Channel = Channel.Dev;
                Assert.Throws<ArgumentException>(() => NebulaClient.Create(settings, target: "Android"));
                settings.CacheSizeMiB = 64;
                settings.RetryAttempts = 0;
                var session = new NebulaApi(settings.Endpoint, "session");
                using var dev = NebulaClient.Create(settings, session, "Android");
                Assert.Zero(session.Policy.Retries);
                Assert.AreEqual(64L * 1024 * 1024, dev.CacheBudgetBytes);
                settings.Endpoint = "https://another.invalid";
                Assert.Throws<ArgumentException>(() => NebulaClient.Create(settings, session, "Android"));
                settings.ConcurrentDownloads = 0;
                Assert.Throws<ArgumentException>(settings.ValidateLimits);
                var factory = UnityEditor.TypeCache.GetMethodsWithAttribute<UnityEditor.SettingsProviderAttribute>()
                    .Single(m => m.DeclaringType == typeof(Nebula.Editor.NebulaProjectSettings));
                var provider = (UnityEditor.SettingsProvider)factory.Invoke(null, null);
                Assert.AreEqual("Project/Nebula", provider.settingsPath);
                Assert.AreEqual(UnityEditor.SettingsScope.Project, provider.scope);
                var root = new UnityEngine.UIElements.VisualElement();
                provider.activateHandler("", root);
                Assert.IsTrue(root.childCount > 0);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(settings);
            }
        }

        [Test]
        public async Task SingleAddressSharesDownloadsAndOldSelectionCannotOpenNewRevision()
        {
            var f = new AddressFixture();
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
            try
            {
                await using var unexpected = await entry.AcquireAsync();
                Assert.Fail("Opened stale content.");
            }
            catch (InvalidOperationException ex)
            {
                StringAssert.Contains("Refresh", ex.Message);
            }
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
            var f = new AddressFixture();
            using var client = Client(f, f);
            await client.RefreshAsync();
            f.SnapshotItems = new[] { f.Package, new Item
            {
                ContainerId = "other", Name = "Other", Meta = new Dictionary<string, string>(),
                Version = 1, ArtifactId = Guid.NewGuid().ToString(), ReleaseId = Guid.NewGuid().ToString(),
                Entries = new[] { new ContentEntry { Address = "other", Entry = "Other" } }, ByteLength = f.Data.Length + 1, Sha256 = f.Package.Sha256
            } };
            try
            {
                await client.RefreshAsync();
                Assert.Fail("Accepted conflicting ZIP lengths.");
            }
            catch (InvalidDataException)
            {
            }
            Assert.AreEqual(50, client.Catalog.Count);
            Assert.AreEqual("gallery", client.Catalog["decor/seat-1"].ContainerId);
        }

        [Test]
        public async Task PartialMissDoesNotEvictUnrelatedEntriesOrOfflineInstallation()
        {
            var f = new AddressFixture { Batch = new Resolution { Items = Array.Empty<Item>(), Missing = new[] { "decor/seat-1" } } };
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
            var f = new AddressFixture();
            var other = new Item
            {
                ContainerId = "other",
                Name = "Other",
                Meta = new Dictionary<string, string>(),
                Version = 1,
                ArtifactId = Guid.NewGuid().ToString(),
                ReleaseId = Guid.NewGuid().ToString(),
                PublicOffline = true,
                ByteLength = f.Data.Length,
                Sha256 = f.Package.Sha256,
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
            var f = new AddressFixture();
            using var client = Client(f, f);
            await client.RefreshAsync();
            try
            {
                await client.RetainAsync(" ", new[] { "decor/seat-1" });
                Assert.Fail("Accepted blank name.");
            }
            catch (ArgumentException)
            {
            }
            Assert.Zero(f.Transfers);
            Assert.Zero(client.CachedBytes);
        }

        [Test]
        public async Task DiscoveryBatchOfflineAndInterruptedUpgrade()
        {
            var f = new AddressFixture { ETag = "first" };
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
            Assert.AreEqual(1, client.Catalog["decor/seat-1"].Version);
            f.Interrupt = true;
            try
            {
                await client.DownloadAsync(all);
                Assert.Fail("Expected interruption");
            }
            catch (OperationCanceledException)
            {
            }
            var directory = Directory.GetDirectories(root).Single();
            File.WriteAllText(Path.Combine(directory, "fixture.zip.partial"), "interrupted");
            var orphan = Directory.CreateDirectory(Path.Combine(directory, "open-" + Guid.NewGuid().ToString("N")));
            File.SetLastWriteTimeUtc(Directory.GetFiles(directory, "*.zip").Single(), DateTime.UtcNow.AddDays(-40));

            using var offline = Client(new NebulaApi(f.Endpoint, "app_public"), f);
            await offline.InitializeAsync();
            Assert.IsFalse(Directory.Exists(orphan.FullName));
            Assert.IsEmpty(Directory.GetFiles(directory, "*.partial"));
            Assert.AreEqual(1, offline.Catalog["decor/seat-1"].Version);
            Assert.IsTrue(offline.IsInstalled(all[0]));
            await offline.DownloadAsync(all);
            Assert.AreEqual(2, f.Transfers);
            using var unrelated = Client(new NebulaApi(f.Endpoint, "app_different"), f);
            await unrelated.InitializeAsync();
            Assert.IsEmpty(unrelated.Catalog);
            f.Incomplete = true;
            f.ETag = "second";
            try
            {
                await client.RefreshAsync();
                Assert.Fail("Expected incomplete snapshot rejection");
            }
            catch (InvalidDataException)
            {
            }
            Assert.AreEqual(1, client.Catalog["decor/seat-1"].Version);
        }

        [Test]
        public async Task SharedPinsSurviveRemovalAndExpireUnderPressure()
        {
            var f = new AddressFixture();
            using var client = Client(f, f);
            await client.RefreshAsync();
            var addresses = new[] { "decor/seat-1", "decor/seat-2" };
            await client.RetainAsync("favorites", addresses);
            await client.RetainAsync("downloads", new[] { addresses[1] });
            await client.ReleaseRetentionAsync("favorites");
            Assert.Zero(await client.TrimAsync(true));
            Assert.AreEqual(1, f.Transfers);
            using var other = Client(f, f);
            await other.InitializeAsync();
            Assert.Zero(await other.TrimAsync(true));
            await other.ReleaseRetentionAsync("downloads");
            await client.RetainAsync("preview", addresses, DateTimeOffset.UtcNow.AddDays(-1));
            Assert.AreEqual(f.Data.Length, await client.TrimAsync(true));
            client.CacheBudgetBytes = f.Data.Length - 1;
            try
            {
                await client.DownloadAsync(addresses);
                Assert.Fail("Expected a storage error");
            }
            catch (InsufficientStorageException ex)
            {
                Assert.AreEqual(f.Data.Length, ex.RequiredBytes);
            }
            Assert.AreEqual(1, f.Transfers);
        }

        [Test]
        public async Task ActiveRevisionSurvivesUpdateAndConcurrentOpen()
        {
            var f = new AddressFixture();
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

        [Test]
        public async Task PromotionBetweenPagesRetriesTheWholeBatch()
        {
            var f = new AddressFixture { PromoteOnSecond = true };
            f.Change(1, 300);
            var addresses = f.Items.Select(i => i.Address).ToArray();
            using var client = Client(f, f);
            var batch = await client.ResolveAsync(addresses);
            Assert.AreEqual(4, f.Pages);
            Assert.AreEqual(300, batch.Found.Count);
            Assert.IsTrue(batch.Found.Values.All(info => info.Package.Version == 2));
            Assert.AreEqual(f.Data.Length, batch.DownloadBytes);
            f.Unstable = true;
            try
            {
                await client.ResolveAsync(addresses);
                Assert.Fail("Mixed revisions accepted.");
            }
            catch (InvalidOperationException)
            {
            }
            Assert.AreEqual(10, f.Pages);
            Assert.AreEqual(batch.DownloadBytes, await client.GetDownloadSizeAsync(addresses));
        }

        [Test]
        public async Task CancellingAWaiterDoesNotAbortTheSharedTransfer()
        {
            var f = new AddressFixture { Pause = new TaskCompletionSource<bool>() };
            using var client = Client(f, f);
            await client.RefreshAsync();
            using var ct = new CancellationTokenSource();
            var first = client.DownloadAsync(f.Package.Address);
            while (f.Transfers == 0 && !first.IsCompleted)
            {
                await Task.Yield();
            }
            try
            {
                var waiting = client.DownloadAsync(f.Package.Address, ct: ct.Token);
                ct.Cancel();
                try
                {
                    await waiting;
                    Assert.Fail("Expected cancellation.");
                }
                catch (OperationCanceledException)
                {
                }
            }
            finally
            {
                f.Pause.TrySetResult(true);
            }
            await first;
            Assert.IsTrue(client.IsInstalled(f.Package.Address));
            Assert.AreEqual(1, f.Transfers);
        }

        [Test]
        public async Task OldClientCannotRollBackOfflinePointerButFreshPromotionCan()
        {
            var f = new AddressFixture { ETag = "first" };
            var original = f.Items;
            using var first = Client(f, f);
            await first.RefreshAsync();
            var address = f.Package.Address;
            await first.DownloadAsync(address);
            using var second = Client(f, f);
            f.Change(2);
            f.ETag = "second";
            await second.RefreshAsync();
            await second.DownloadAsync(address);
            await first.DownloadAsync(address);
            using var restart = Client(f, f);
            await restart.InitializeAsync();
            Assert.AreEqual(2, restart.Catalog[address].Version);

            f.Items = original;
            f.ETag = "first";
            await first.RefreshAsync();
            await first.DownloadAsync(address);
            await second.DownloadAsync(address);
            using var afterRollback = Client(f, f);
            await afterRollback.InitializeAsync();
            Assert.AreEqual(1, afterRollback.Catalog[address].Version);
        }

        [Test]
        public async Task ExplicitProtectionSurvivesLaterPageFailure()
        {
            var f = new AddressFixture();
            using var client = Client(f, f);
            await client.RefreshAsync();
            await client.DownloadAsync(f.Package.Address);
            var handle = client.Catalog[f.Package.Address];
            f.Change(2, 300);
            foreach (var item in f.Items)
            {
                item.PublicOffline = false;
            }
            f.FailPage = true;
            try
            {
                await client.ResolveAsync(f.Items.Select(i => i.Address));
                Assert.Fail();
            }
            catch (IOException)
            {
            }
            Assert.IsFalse(handle.IsInstalled);
            try
            {
                await handle.InstallAsync();
                Assert.Fail();
            }
            catch (InvalidOperationException)
            {
            }
            using var restart = Client(f, f);
            await restart.InitializeAsync();
            Assert.IsFalse(restart.IsInstalled(f.Package.Address));
        }

        [Test]
        public async Task MetadataRefreshSurvivesRestartWithoutReinstall()
        {
            var f = new AddressFixture();
            using var client = Client(f, f);
            await client.RefreshAsync();
            await client.DownloadAsync(f.Package.Address);
            f.Package.Name = "New title";
            f.Package.Meta["color"] = "Blue";
            await client.RefreshAsync();
            using var restart = Client(f, f);
            await restart.InitializeAsync();
            Assert.AreEqual("New title", restart.Catalog[f.Package.Address].Name);
            Assert.AreEqual("Blue", restart.Catalog[f.Package.Address].Meta["color"]);
            Assert.AreEqual(1, f.Transfers);
        }

        [TestCase(403, "forbidden")]
        [TestCase(404, "notFound")]
        [TestCase(409, "staleArtifact")]
        public async Task RejectedGrantDoesNotEraseUnrelatedInstallation(int status, string code)
        {
            var f = new AddressFixture();
            using var client = Client(f, f);
            await client.RefreshAsync();
            await client.DownloadAsync(f.Package.Address);
            f.Change(2);
            await client.RefreshAsync();
            f.GrantFailure = new NebulaException(status, code, "Unavailable.");
            try
            {
                await client.DownloadAsync(f.Items[1].Address);
                Assert.Fail();
            }
            catch (NebulaException ex)
            {
                Assert.AreEqual(code, ex.Code);
            }
            using var restart = Client(f, f);
            await restart.InitializeAsync();
            Assert.IsTrue(restart.IsInstalled(f.Package.Address));
        }

        [Test]
        public async Task GrantDenialWithConfirmedContainerRemovalRevokesAllItsItems()
        {
            var f = new AddressFixture();
            using var client = Client(f, f);
            await client.RefreshAsync();
            await client.DownloadAsync(f.Package.Address);
            f.Change(2);
            await client.RefreshAsync();
            f.SnapshotItems = Array.Empty<Item>();
            f.GrantFailure = new NebulaException(403, "forbidden", "Denied.");
            try
            {
                await client.DownloadAsync(f.Items[1].Address);
                Assert.Fail();
            }
            catch (NebulaException)
            {
            }
            using var restart = Client(f, f);
            await restart.InitializeAsync();
            Assert.IsEmpty(restart.Catalog);
        }

        [Test]
        public async Task AddresslessReleaseCannotPoisonCatalog()
        {
            var f = new AddressFixture();
            f.Items[1].Entries = Array.Empty<ContentEntry>();
            using var client = Client(f, f);
            var catalog = await client.RefreshAsync();
            Assert.AreEqual(49, catalog.Count);
            Assert.IsTrue(catalog.ContainsKey(f.Package.Address));
            f.Items[2].Entries = null;
            try
            {
                await client.RefreshAsync();
                Assert.Fail("Missing entry map accepted.");
            }
            catch (InvalidDataException)
            {
            }
            Assert.AreEqual(49, client.Catalog.Count);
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

        private NebulaClient Client(INebulaApi api, AddressFixture storage) =>
            new NebulaClient(api, "player-7", Channel.Production, "Android", root, storage);
    }

    internal sealed class AddressFixture : IConditionalNebulaApi, IArtifactDownload
    {
        public string Endpoint => "https://example.invalid/api";
        internal Item Package => Items[0];

        internal int Transfers, Disconnects;
        internal Dictionary<string, byte[]> Files;
        internal bool FailPage;
        internal NebulaException GrantFailure;
        internal bool Incomplete;
        internal bool Interrupt;
        internal string ETag;
        internal string Subject;
        internal Item[] Items;
        internal Resolution Batch;
        internal Item[] SnapshotItems;
        internal byte[] Data;
        internal int ConditionalHits, Pages;
        internal bool PromoteOnSecond, Unstable;
        internal TaskCompletionSource<bool> Pause;

        internal AddressFixture()
        {
            Subject = new NebulaApi(Endpoint, "app_public").PublicCacheScope;
            Change(1);
        }

        public Task<(bool NotModified, string ETag, T Value)> GetAsync<T>(string path, string etag, CancellationToken ct)
        {
            if (etag != null && ETag == etag)
            {
                ConditionalHits++;
                return Task.FromResult((true, etag, default(T)));
            }
            var value = new Snapshot
            {
                Target = "Android",
                Channel = "Production",
                CompatibilityId = "player-7",
                Complete = !Incomplete,
                Items = SnapshotItems ?? Items
            };
            return Task.FromResult((false, ETag, (T)(object)value));
        }

        public Task<T> SendAsync<T>(string method, string path, object body = null, string key = null,
            string ifMatch = null, string uploadFile = null, IProgress<float> progress = null, CancellationToken ct = default)
        {
            object result;
            if (path == "/me")
            {
                result = new IdentityView { SubjectId = Subject };
            }
            else if (path == "/content/resolve")
            {
                var requested = (string[])body.GetType().GetProperty("addresses").GetValue(body);
                Assert.LessOrEqual(requested.Length, 256);
                Pages++;
                if (FailPage && Pages == 2)
                {
                    throw new IOException("Lost connection.");
                }
                if (Unstable || PromoteOnSecond && Pages == 2)
                {
                    Change(Pages, 300);
                }
                var rows = Items.Where(i => requested.Contains(i.Address)).ToArray();
                result = Batch ?? new Resolution
                {
                    Items = rows,
                    Missing = requested.Except(rows.Select(i => i.Address)).OrderBy(a => a).ToArray()
                };
            }
            else if (GrantFailure != null)
            {
                throw GrantFailure;
            }
            else if (path.EndsWith("/download", StringComparison.Ordinal))
            {
                var requested = Files == null ? Package : Items.Single(i => i.ArtifactId == path.Split('/')[2]);
                result = new DownloadGrant
                {
                    ArtifactId = path.Split('/')[2],
                    Sha256 = requested.Sha256,
                    ByteLength = requested.ByteLength,
                    ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(2),
                    Url = "https://example.invalid/fixture"
                };
            }
            else
            {
                throw new InvalidOperationException("Unexpected API call: " + path);
            }
            return Task.FromResult((T)result);
        }

        public async Task DownloadAsync(DownloadGrant grant, string path, IProgress<float> progress, CancellationToken ct)
        {
            Transfers++;
            if (Disconnects-- > 0)
            {
                throw new TransferException(0);
            }
            if (Pause != null)
            {
                await Pause.Task;
            }
            await File.WriteAllBytesAsync(path, Files == null ? Data : Files[grant.Sha256], ct);
            if (Interrupt)
            {
                throw new OperationCanceledException();
            }
        }

        internal void Change(int version, int count = 50)
        {
            using var buffer = new MemoryStream();
            using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
            using (var output = new StreamWriter(zip.CreateEntry("content").Open()))
                output.Write("Some content for version " + version);
            Data = buffer.ToArray();
            var release = Guid.NewGuid().ToString();
            Items = Enumerable.Range(1, count).Select(n => new Item
            {
                ContainerId = "gallery",
                ArtifactId = Guid.NewGuid().ToString(),
                ReleaseId = release,
                Name = "Gallery",
                PublicOffline = true,
                Version = version,
                Meta = new Dictionary<string, string>(),
                Sha256 = ArtifactCache.Digest(Data),
                ByteLength = Data.Length,
                Entries = new[] { new ContentEntry
                {
                    Address = "decor/seat-" + n, Entry = "Chair " + n,
                    Kind = n % 2 == 0 ? "Indoor" : "Outdoor", Tags = new[] { "wood" }
                } }
            }).ToArray();
        }
    }
}
