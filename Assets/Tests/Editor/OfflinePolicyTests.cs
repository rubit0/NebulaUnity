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
    public sealed class OfflinePolicyTests
    {
        [Test]
        public void PermissionChangeAloneInvalidatesMatchingBytes()
        {
            var old = new Item { ContainerId = "gallery", ArtifactId = "same", PublicOffline = true };
            var current = new Item { ContainerId = "gallery", ArtifactId = "same", PublicOffline = true };
            Assert.That(old.Matches(current), Is.True);
            current.PublicOffline = false;
            Assert.That(old.Matches(current), Is.False);
            Assert.That(current.Matches(old), Is.False);
        }

        [TestCase("refresh")]
        [TestCase("get")]
        [TestCase("resolve")]
        public async Task SameArtifactBecomingProtectedInvalidatesHandlesAndOfflineRestart(string update)
        {
            var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            var service = new OfflineServiceStub();
            NebulaClient Client() => new NebulaClient(service, "player-7", Channel.Production, "Android", root, service);
            try
            {
                using (var initial = Client())
                    await (await initial.RefreshAsync())["decor/chair"].InstallAsync();

                using (var client = Client())
                {
                    await client.InitializeAsync();
                    var entry = client.Catalog["decor/chair"];
                    var address = entry.Entries[0];
                    var installed = await entry.InstallAsync();
                    service.Public = false;
                    if (update == "refresh")
                    {
                        await client.RefreshAsync();
                    }
                    else if (update == "get")
                    {
                        await client.GetContainerAsync("gallery");
                    }
                    else
                    {
                        await client.ResolveAsync(new[] { "decor/chair" });
                    }

                    await AssertStale(() => installed.OpenAsync());
                    await AssertStale(() => entry.InstallAsync());
                    await AssertStale(() => address.InstallAsync());
                }

                using var restarted = Client();
                await restarted.InitializeAsync();
                Assert.That(restarted.Catalog, Is.Empty);
                var current = (await restarted.GetContainerAsync("gallery"))["decor/chair"];
                Assert.That(current.PublicOffline, Is.False);
                await current.InstallAsync();
                Assert.That(service.Transfers, Is.EqualTo(1));
            }
            finally
            {
                if (Directory.Exists(root))
                {
                    Directory.Delete(root, true);
                }
            }
        }

        private static async Task AssertStale(Func<Task> action)
        {
            try
            {
                await action();
            }
            catch (InvalidOperationException ex)
            {
                Assert.That(ex.Message, Does.Contain("Content changed"));
                return;
            }
            Assert.Fail("A stale public handle was accepted after access became protected.");
        }
    }

    internal sealed class OfflineServiceStub : INebulaApi, IArtifactDownload
    {
        public string Endpoint => "https://example.invalid/api";

        private readonly string _artifact = Guid.NewGuid().ToString();
        private readonly string _release = Guid.NewGuid().ToString();
        private readonly byte[] _bytes;
        internal bool Public = true;
        internal int Transfers;

        internal OfflineServiceStub()
        {
            using var buffer = new MemoryStream();
            using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
            using (var stream = zip.CreateEntry("content").Open())
                stream.WriteByte(1);
            _bytes = buffer.ToArray();
        }

        public Task<T> SendAsync<T>(string method, string path, object body = null, string key = null,
            string ifMatch = null, string uploadFile = null, IProgress<float> progress = null, CancellationToken ct = default)
        {
            // Return fresh objects so changing the server policy cannot mutate the old handle.
            var item = new Item
            {
                ContainerId = "gallery",
                Name = "Gallery",
                Version = 1,
                Meta = new Dictionary<string, string>(),
                ReleaseId = _release,
                ArtifactId = _artifact,
                PublicOffline = Public,
                ByteLength = _bytes.Length,
                Sha256 = ArtifactCache.Digest(_bytes),
                Entries = new[] { new ContentEntry { Address = "decor/chair", Entry = "Chair" } }
            };
            object result;
            if (path == "/me")
            {
                result = new IdentityView { SubjectId = "test-user" };
            }
            else if (path.StartsWith("/catalog?", StringComparison.Ordinal))
            {
                result = new Snapshot
                {
                    Target = "Android",
                    Channel = "Production",
                    CompatibilityId = "player-7",
                    Complete = true,
                    Items = new[] { item }
                };
            }
            else if (path.StartsWith("/catalog/gallery?", StringComparison.Ordinal))
            {
                result = new Snapshot { Items = new[] { item } };
            }
            else if (path == "/content/resolve")
            {
                result = new Resolution { Items = new[] { item }, Missing = Array.Empty<string>() };
            }
            else if (path == "/artifacts/" + _artifact + "/download")
            {
                result = new DownloadGrant
                {
                    ArtifactId = _artifact,
                    Sha256 = item.Sha256,
                    ByteLength = item.ByteLength,
                    ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(2),
                    Url = "https://example.invalid/content"
                };
            }
            else
            {
                throw new AssertionException("Unexpected API call " + path);
            }
            return Task.FromResult((T)result);
        }

        public Task DownloadAsync(DownloadGrant grant, string path, IProgress<float> progress, CancellationToken ct)
        {
            Transfers++;
            return File.WriteAllBytesAsync(path, _bytes, ct);
        }
    }
}
