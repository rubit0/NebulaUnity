using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Nebula.Shared;
using NUnit.Framework;

namespace Nebula.Tests
{
    public sealed class PlayerIdentityTests
    {
        private const string Endpoint = "https://example.invalid/nebula/api";
        private static readonly byte[] Secret = Enumerable.Range(1, 32).Select(x => (byte)x).ToArray();
        private string root, bearer;
        private int calls, probes;

        [SetUp]
        public void Setup()
        {
            root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            bearer = "first";
            calls = probes = 0;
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
        public async Task VerifiedBindingSurvivesRestartWithoutTokenAndRejectsTampering()
        {
            var subject = await Identity().BootstrapAsync(root, default);
            bearer = null;
            Assert.AreEqual(subject, await Identity().BootstrapAsync(root, default));
            Assert.AreEqual(1, calls);
            foreach (var other in new[] { Identity("viewer"), Identity(url: Endpoint + "/other"), Identity(secret: new byte[32]) })
            {
                Assert.ThrowsAsync<InvalidOperationException>(() => other.BootstrapAsync(root, default));
            }
            var path = Directory.GetFiles(Path.Combine(root, "players")).Single();
            File.WriteAllBytes(path, new byte[32]);
            Assert.ThrowsAsync<InvalidOperationException>(() => Identity().BootstrapAsync(root, default));
        }

        [TestCase("other")]
        [TestCase("wrong-kind")]
        public async Task ProviderRunsEveryTimeAndVerifiesRotationBeforeUse(string invalid)
        {
            var identity = Identity();
            await identity.BootstrapAsync(root, default);
            Assert.AreEqual("first", await identity.BearerAsync(default));
            Assert.AreEqual(2, calls);
            Assert.AreEqual(1, probes);
            bearer = "second";
            Assert.AreEqual(bearer, await identity.BearerAsync(default));
            identity.Reject("first");
            await identity.BearerAsync(default);
            Assert.AreEqual(2, probes);
            identity.Reject("second");
            await identity.BearerAsync(default);
            Assert.AreEqual(3, probes);
            bearer = invalid;
            Assert.ThrowsAsync<InvalidOperationException>(() => identity.BearerAsync(default));
            bearer = "first";
            Assert.ThrowsAsync<InvalidOperationException>(() => identity.BootstrapAsync(root, default));
        }

        [Test]
        public void StableKeysAreScopedAndNeverNeedBearerForOfflineReads()
        {
            NebulaApi Api(string subject, string endpoint = Endpoint) => NebulaApi.ForPlayer(endpoint,
                subject, Secret, _ => throw new InvalidOperationException());
            var key = Api("owner").UgcScopeKey();
            CollectionAssert.AreEqual(key, Api("owner", "https://example.invalid/nebula").UgcScopeKey());
            CollectionAssert.AreNotEqual(key, Api("owner", "https://example.invalid").UgcScopeKey());
            CollectionAssert.AreNotEqual(key, Api("viewer").UgcScopeKey());
            Assert.IsFalse(TransferPolicy.SafeRequest("POST", "/ugc"));
            Assert.IsFalse(TransferPolicy.SafeRequest("POST", "/ugc/123/share"));
        }

        private PlayerIdentity Identity(string account = "owner", string url = Endpoint, byte[] secret = null) =>
            new PlayerIdentity(url, account, secret ?? Secret, ct =>
            {
                calls++;
                return Task.FromResult(bearer);
            }, (token, ct) =>
            {
                probes++;
                using var sha = SHA256.Create();
                var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(token == "other" ? "viewer" : "owner"));
                return Task.FromResult(new IdentityView
                {
                    Kind = token == "wrong-kind" ? "User" : "Player",
                    SubjectId = "external:" + BitConverter.ToString(hash).Replace("-", "")
                });
            });
    }
}
