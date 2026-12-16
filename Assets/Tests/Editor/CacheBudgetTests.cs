using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nebula.Runtime;
using NUnit.Framework;

namespace Nebula.Tests
{
    public sealed class CacheBudgetTests
    {
        private string root;

        [SetUp]
        public void SetUp() => root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, true);
            }
        }

        [Test]
        public async Task RepeatedLeaseReusesVerifiedBytesUntilFinalCloseThenChecksForTampering()
        {
            var cache = new ArtifactCache(root);
            var package = new CachePackage("a", 1);
            await cache.InstallAsync(package.Item, package.Download, default);
            var first = await cache.LeaseAsync(package.Item, default);
            var path = Directory.GetFiles(root, "*.zip").Single();
            try
            {
                // A verified, active extraction is independent of subsequent changes to the archive.
                File.WriteAllBytes(path, new byte[package.Zip.Length]);
                await cache.InstallAsync(package.Item, package.Download, default);
                var other = new ArtifactCache(root);
                var next = await other.LeaseAsync(package.Item, default);
                try
                {
                    Assert.AreEqual(first.Path, next.Path);
                    Assert.AreEqual(1, package.Transfers);
                    Assert.AreEqual(package.Zip.Length + CachePackage.Expanded, other.StoredBytes);
                    first.Close();
                    first.Close();
                    Assert.IsTrue(Directory.Exists(next.Path));
                }
                finally
                {
                    next.Close();
                }
            }
            finally
            {
                first.Close();
            }
            Assert.AreEqual(package.Zip.Length, cache.StoredBytes);
            await Expect<InvalidDataException>(() => cache.LeaseAsync(package.Item, default));
            await cache.InstallAsync(package.Item, package.Download, default);
            Assert.AreEqual(2, package.Transfers);
        }

        [Test]
        public async Task BudgetAccountsForExpandedDataAndNeverEvictsAnActiveEntry()
        {
            var package = new CachePackage("a", 2);
            var cache = new ArtifactCache(root) { Budget = package.Zip.Length + CachePackage.Expanded - 1 };
            await cache.InstallAsync(package.Item, package.Download, default);
            var error = await Expect<InsufficientStorageException>(() => cache.LeaseAsync(package.Item, default));
            Assert.AreEqual(CachePackage.Expanded, error.RequiredBytes);
            Assert.AreEqual(CachePackage.Expanded - 1, error.AvailableBytes);
            Assert.IsEmpty(Directory.GetDirectories(root));
            cache.Budget++;
            var lease = await cache.LeaseAsync(package.Item, default);
            var another = new CachePackage("b", 3);
            try
            {
                await Expect<InsufficientStorageException>(() => cache.InstallAsync(another.Item, another.Download, default));
                Assert.Zero(another.Transfers);
                Assert.Zero(cache.Trim(0, true));
                Assert.IsTrue(cache.Has(package.Item));
            }
            finally
            {
                lease.Close();
            }
            await cache.InstallAsync(another.Item, another.Download, default);
            Assert.AreEqual(1, another.Transfers);
        }

        [Test]
        public async Task ConcurrentTransfersReserveBytesCoalesceAndSurviveRecovery()
        {
            var a = new CachePackage("a", 1);
            var b = new CachePackage("b", 2);
            var c = new CachePackage("c", 3);
            var cache = new ArtifactCache(root) { Budget = a.Zip.Length + b.Zip.Length };
            var other = new ArtifactCache(root) { Budget = cache.Budget };
            var hold = new TaskCompletionSource<bool>();
            var started = new TaskCompletionSource<string>();
            var pending = cache.InstallAsync(a.Item, async (path, ct) =>
            {
                await a.Download(path, ct);
                started.SetResult(path);
                await hold.Task;
            }, default);
            var file = await started.Task;
            var repeated = other.InstallAsync(a.Item, a.Download, default);
            try
            {
                using var cancel = new CancellationTokenSource();
                var waiter = other.InstallAsync(a.Item, a.Download, cancel.Token);
                cancel.Cancel();
                await Expect<OperationCanceledException>(() => waiter);
                await other.RecoverAsync(default);
                Assert.IsTrue(File.Exists(file));
                await other.InstallAsync(b.Item, b.Download, default);
                other.SetRetention("hold", new[] { b.Item }, null);
                await Expect<InsufficientStorageException>(() => other.InstallAsync(c.Item, c.Download, default));
                Assert.Zero(c.Transfers);
            }
            finally
            {
                hold.TrySetResult(true);
                await Task.WhenAll(pending, repeated);
            }
            Assert.AreEqual(1, a.Transfers);
            Assert.AreEqual(cache.Budget, cache.StoredBytes);
        }

        [Test]
        public async Task FailedReplacementLeavesPriorPublicInstallationRecoverable()
        {
            var old = new CachePackage("a", 1);
            var update = new CachePackage("a", 2);
            var cache = new ArtifactCache(root) { Budget = old.Zip.Length + update.Zip.Length - 1 };
            await cache.InstallAsync(old.Item, old.Download, default);
            await Expect<InsufficientStorageException>(() => cache.InstallAsync(update.Item, update.Download, default));
            Assert.Zero(update.Transfers);
            cache.Budget++;
            await Expect<InvalidOperationException>(() => cache.InstallAsync(update.Item, update.Download, default,
                () => throw new InvalidOperationException("Authorization changed.")));
            var offline = await new ArtifactCache(root).RecoverAsync(default);
            Assert.AreEqual(old.Item.ArtifactId, offline.Single().ArtifactId);
            Assert.AreEqual(old.Zip.Length, cache.StoredBytes);
        }

        [Test]
        public async Task RevocationFromAnotherClientStopsPendingPublicCommit()
        {
            var cache = new ArtifactCache(root);
            var other = new ArtifactCache(root);
            var package = new CachePackage("a", 5);
            await Expect<InvalidOperationException>(() => cache.InstallAsync(package.Item, async (path, ct) =>
            {
                await package.Download(path, ct);
                other.ReconcilePublic(_ => false);
            }, default));
            Assert.IsTrue(cache.IsRevoked(package.Item));
            Assert.Zero(cache.StoredBytes);
            Assert.IsEmpty(await new ArtifactCache(root).RecoverAsync(default));
        }

        private static async Task<T> Expect<T>(Func<Task> run) where T : Exception
        {
            try
            {
                await run();
            }
            catch (T error)
            {
                return error;
            }
            throw new AssertionException($"Expected {typeof(T).Name}.");
        }
    }

    internal sealed class CachePackage
    {
        internal const int Expanded = 4096;
        internal readonly Item Item;
        internal readonly byte[] Zip;
        internal int Transfers;

        internal CachePackage(string containerId, byte fill)
        {
            using var buffer = new MemoryStream();
            using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
            {
                using var data = zip.CreateEntry("content").Open();
                data.Write(Enumerable.Repeat(fill, Expanded).ToArray(), 0, Expanded);
            }
            Zip = buffer.ToArray();
            Item = new Item
            {
                Entries = new[] { new Nebula.Shared.ContentEntry { Address = containerId, Entry = containerId } },
                ContainerId = containerId,
                Name = containerId,
                Version = 1,
                PublicOffline = true,
                ArtifactId = Guid.NewGuid().ToString(),
                ReleaseId = Guid.NewGuid().ToString(),
                ByteLength = Zip.Length,
                Sha256 = ArtifactCache.Digest(Zip),
                Meta = new Dictionary<string, string>()
            };
        }

        internal Task Download(string path, CancellationToken ct)
        {
            Transfers++;
            File.WriteAllBytes(path, Zip);
            return Task.CompletedTask;
        }
    }
}
