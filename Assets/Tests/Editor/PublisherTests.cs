using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nebula.Editor;
using Nebula.Shared;
using NUnit.Framework;
using Artifact = Nebula.Editor.NebulaPublisher.Artifact;
using Release = Nebula.Editor.NebulaPublisher.Release;

namespace Nebula.Tests
{
    public sealed class PublisherTests
    {
        private string _root;
        private string _jobs;

        [SetUp]
        public void SetUp()
        {
            _root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            _jobs = Path.Combine(_root, "Jobs");
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, true);
            }
        }

        [Test]
        public async Task PublishingKeyCannotPromoteProductionOrCreateAJobForIt()
        {
            var api = new PublisherApiStub();
            var publisher = new NebulaPublisher(api, _jobs);
            try
            {
                await publisher.PromoteAsync("demo", api.ReleaseId, Channel.Production);
                Assert.Fail("Production promotion was accepted.");
            }
            catch (UnauthorizedAccessException)
            {
            }
            Assert.AreEqual(1, api.Calls);
            Assert.Zero(api.Promotions);
            Assert.IsFalse(Directory.Exists(_jobs) && Directory.EnumerateFiles(_jobs).Any());
        }

        [Test]
        public async Task EmptyReleaseIdCannotStartPromotion()
        {
            var api = new PublisherApiStub();
            var publisher = new NebulaPublisher(api, _jobs);
            try
            {
                await publisher.PromoteAsync("demo", Guid.Empty.ToString(), Channel.Dev);
                Assert.Fail("Accepted an empty release ID.");
            }
            catch (ArgumentException)
            {
            }
            Assert.Zero(api.Calls);
        }

        [Test]
        public void EmptyVerifiedArtifactIdIsRejected()
        {
            var file = Stage("Android");
            var artifact = new Artifact
            {
                Target = file.Target,
                CompatibilityId = file.CompatibilityId,
                ByteLength = file.ByteLength,
                Sha256 = file.Files.Single().Sha256,
                Status = "Verified",
                ArtifactId = Guid.Empty.ToString()
            };
            Assert.Throws<InvalidDataException>(() => artifact.Check(file.Files.Single()));
        }

        [Test]
        public async Task ReusedFilesSkipUploadAndStillFinalize()
        {
            var stage = Stage("iOS");
            var api = new PublisherApiStub(stage);
            var prior = api.MarkVerified();
            Assert.Zero(NebulaWorkspace.ChangedBytes(stage, prior));
            await new NebulaPublisher(api, _jobs).PublishAsync("demo", new[] { stage });
            Assert.IsEmpty(api.UploadKeys);
            Assert.AreEqual(1, api.Finalizes);
            prior.Single().CompatibilityId = "other";
            Assert.AreEqual(stage.ByteLength, NebulaWorkspace.ChangedBytes(stage, prior));
        }

        [Test]
        public async Task ReorderedEntryMetadataResumesTheSameDraft()
        {
            var entry = new ContentEntry
            {
                Address = "decor/chair",
                Entry = "Chair",
                Meta = { ["z"] = "last", ["a"] = "first" }
            };
            var file = Stage("iOS", entry);
            var api = new PublisherApiStub(file) { InterruptUpload = true };
            try
            {
                await new NebulaPublisher(api, _jobs).PublishAsync("demo", new[] { file });
                Assert.Fail("Expected interrupted upload.");
            }
            catch (NebulaException ex)
            {
                Assert.IsTrue(ex.Retryable);
            }
            file.Entries[0].Meta = new Dictionary<string, string> { ["a"] = "first", ["z"] = "last" };
            await new NebulaPublisher(api, _jobs).PublishAsync("demo", new[] { file });
            Assert.AreEqual(1, api.Drafts);
            Assert.AreEqual(1, api.UploadKeys["iOS"].Distinct().Count());
            Assert.IsEmpty(Directory.GetFiles(_jobs, "*.json"));
        }

        [Test]
        public async Task AddressMapSurvivesStagingAndMustAgreeAcrossTargets()
        {
            var entry = new ContentEntry
            {
                Address = "seating/chair",
                Entry = "Chair",
                Kind = "Furniture",
                Tags = new[] { "red" },
                Meta = { ["displayName"] = "Chair" }
            };
            var file = StagedArtifact.Load(Stage("Android", entry).DescriptorPath);
            var other = Stage("iOS", new ContentEntry { Address = "seating/chair", Entry = "Wrong" });
            var api = new PublisherApiStub(file);
            var publisher = new NebulaPublisher(api, _jobs);
            try
            {
                await publisher.PublishAsync("demo", new[] { file, other });
                Assert.Fail("Inconsistent target maps were accepted.");
            }
            catch (InvalidDataException)
            {
            }
            Assert.That(api.Calls, Is.Zero);
            await publisher.PublishAsync("demo", new[] { file });
            Assert.That(api.Posted.Single().Address, Is.EqualTo("seating/chair"));
            Assert.That(api.Posted.Single().Meta["displayName"], Is.EqualTo("Chair"));
        }

        [Test]
        public async Task ChangedStagingAndRepeatedTargetsFailBeforeNetworkAccess()
        {
            var file = StagedArtifact.Load(Stage("Android").DescriptorPath);
            using (var zip = ZipFile.OpenRead(file.Files.Single().ZipPath))
                Assert.That(zip.Entries.Select(e => e.FullName), Is.EquivalentTo(new[] { "content" }));
            var api = new PublisherApiStub(file);
            var publisher = new NebulaPublisher(api, _jobs);
            try
            {
                await publisher.PublishAsync("demo", new[] { file, file });
                Assert.Fail("Duplicate targets accepted.");
            }
            catch (ArgumentException)
            {
            }
            var bytes = File.ReadAllBytes(file.Files.Single().ZipPath);
            bytes[0] ^= 1;
            File.WriteAllBytes(file.Files.Single().ZipPath, bytes);
            try
            {
                await publisher.PublishAsync("demo", new[] { file });
                Assert.Fail("Changed source accepted.");
            }
            catch (InvalidDataException)
            {
            }
            Assert.That(api.Calls, Is.Zero);
        }

        [Test]
        public async Task ResumeAfterInterruptionUsesReceiptAndOnlyUploadsPendingTargets()
        {
            var files = new[] { Stage("iOS"), Stage("Android") };
            var api = new PublisherApiStub(files) { InterruptUpload = true, LoseDraftResponse = true, LoseFinalizeResponse = true };
            try
            {
                await new NebulaPublisher(api, _jobs).PublishAsync("demo", files);
                Assert.Fail("The interrupted upload should stop the job.");
            }
            catch (NebulaException ex)
            {
                Assert.That(ex.Retryable, Is.True);
            }
            Assert.That(api.Finalizes, Is.Zero);
            Assert.That(Directory.GetFiles(_jobs, "*.json").Length, Is.EqualTo(1));
            var release = await new NebulaPublisher(api, _jobs).PublishAsync("demo", files.Reverse());
            Assert.That(release.Id, Is.EqualTo(api.ReleaseId));
            Assert.That(api.Drafts, Is.EqualTo(1));
            Assert.That(api.Finalizes, Is.EqualTo(1));
            Assert.That(api.UploadKeys["Android"].Count, Is.EqualTo(1));
            Assert.That(api.UploadKeys["iOS"].Count, Is.EqualTo(2));
            Assert.That(api.UploadKeys["iOS"].Distinct().Count(), Is.EqualTo(1));
            Assert.That(Directory.GetFiles(_jobs, "*.json"), Is.Empty);
            Assert.That(api.Promotions, Is.Zero);
            var result = await release.PromoteAsync(Channel.Dev);
            Assert.That(result.ReleaseId, Is.EqualTo(api.ReleaseId));
            Assert.That(api.Promotions, Is.EqualTo(1));
        }

        [Test]
        public async Task UncertainPromotionCannotOverwriteAnInterveningChange()
        {
            var api = new PublisherApiStub { InterruptPromotion = true };
            var publisher = new NebulaPublisher(api, _jobs);
            try
            {
                await publisher.PromoteAsync("demo", api.ReleaseId, Channel.Dev);
                Assert.Fail("Unconfirmed promotion succeeded.");
            }
            catch (NebulaException)
            {
            }
            api.Slot.ETag = "\"changed\"";
            try
            {
                await publisher.PromoteAsync("demo", api.ReleaseId, Channel.Dev);
                Assert.Fail("Promotion overwrote a changed channel.");
            }
            catch (InvalidOperationException)
            {
            }
            Assert.That(api.Promotions, Is.EqualTo(1));
        }

        private StagedArtifact Stage(string target, params ContentEntry[] entries)
        {
            var directory = Path.Combine(_root, target, "content");
            Directory.CreateDirectory(Path.Combine(directory, "nested"));
            File.WriteAllText(Path.Combine(directory, "nested", "data"), target);
            File.WriteAllText(Path.Combine(directory, "manifest"), "fixture");
            if (entries.Length == 0)
            {
                entries = new[] { new ContentEntry { Address = "demo", Entry = "Demo" } };
            }
            return StagedArtifact.Stage("demo", target, "player-7", Path.Combine(_root, target), entries, "test",
                entries.ToDictionary(e => e.Address, e => Path.Combine(directory, "nested", "data")), _ => Array.Empty<string>());
        }
    }

    internal sealed class PublisherApiStub : INebulaApi
    {
        public string Endpoint => "https://nebula.invalid/api";
        public string ReleaseId => _release.Id;
        public ChannelView Slot { get; } = new ChannelView { ETag = "\"initial\"", Channel = "Dev" };
        public Dictionary<string, List<string>> UploadKeys { get; } = new Dictionary<string, List<string>>();
        public bool InterruptUpload { get; set; }
        public bool InterruptPromotion { get; set; }
        public bool LoseDraftResponse { get; set; }
        public bool LoseFinalizeResponse { get; set; }
        public int Calls { get; set; }
        public int Drafts { get; set; }
        public int Finalizes { get; set; }
        public int Promotions { get; set; }
        public ContentEntry[] Posted { get; set; }

        private readonly Release _release;
        private string _draftKey;

        public PublisherApiStub(params StagedArtifact[] files)
        {
            _release = new Release
            {
                Id = Guid.NewGuid().ToString(),
                ContainerId = "demo",
                State = "Draft",
                Version = 1,
                Bindings = files.SelectMany(f => f.Bindings).ToArray(),
                Artifacts = files.Select(file => new Artifact
                {
                    Status = "Pending",
                    Target = file.Target,
                    CompatibilityId = file.CompatibilityId,
                    ByteLength = file.ByteLength,
                    Sha256 = file.Files.Single().Sha256
                }).ToArray()
            };
        }

        public Artifact[] MarkVerified()
        {
            foreach (var file in _release.Artifacts)
            {
                file.ArtifactId = Guid.NewGuid().ToString();
                file.Status = "Verified";
            }
            return _release.Artifacts;
        }

        public Task<T> SendAsync<T>(string method, string path, object body = null, string key = null,
            string ifMatch = null, string uploadFile = null, IProgress<float> progress = null, CancellationToken ct = default)
        {
            Calls++;
            Task<T> Reply(object value) => Task.FromResult((T)value);
            const string releases = "/containers/demo/releases";
            if (method != "GET")
            {
                Assert.That(Guid.TryParseExact(key, "D", out _), Is.True);
            }
            if (path == "/me")
            {
                return Reply(new IdentityView
                {
                    SubjectId = "publishing:0123456789abcdef0123456789abcdef",
                    Kind = "Publishing",
                    AllContainers = true,
                    ContainerIds = Array.Empty<string>(),
                    Permissions = new[] { "publish", "promoteDev" }
                });
            }
            if (path == releases && method == "POST")
            {
                Drafts++;
                Posted = (ContentEntry[])body.GetType().GetProperty("entries")?.GetValue(body);
                _release.Entries = Posted ?? Array.Empty<ContentEntry>();
                _draftKey = key;
                if (LoseDraftResponse)
                {
                    throw Offline();
                }
                return Reply(_release);
            }
            if (method == "GET" && path == "/operations/" + _draftKey)
            {
                return Reply(new NebulaPublisher.Receipt { Result = ReleaseId, State = "Succeeded" });
            }
            if (method == "GET" && path == releases + "/" + ReleaseId)
            {
                return Reply(_release);
            }
            if (method == "PUT" && uploadFile != null)
            {
                var artifact = _release.Artifacts.Single(a => path == releases + "/" + ReleaseId +
                    "/artifacts/" + a.Target + "/" + a.CompatibilityId + "/" + a.Sha256);
                if (!UploadKeys.TryGetValue(artifact.Target, out var keys))
                {
                    UploadKeys.Add(artifact.Target, keys = new List<string>());
                }
                keys.Add(key);
                if (InterruptUpload && artifact.Target == "iOS" && keys.Count == 1)
                {
                    throw Offline();
                }
                artifact.Status = "Verified";
                artifact.ArtifactId = Guid.NewGuid().ToString();
                return Reply(artifact);
            }
            if (method == "POST" && path == releases + "/" + ReleaseId + "/finalize")
            {
                Assert.That(_release.Artifacts.All(a => a.Status == "Verified"), Is.True);
                Finalizes++;
                _release.State = "Finalized";
                if (LoseFinalizeResponse)
                {
                    throw Offline();
                }
                return Reply(_release);
            }
            if (path == "/containers/demo/channels/Dev")
            {
                if (method == "PUT")
                {
                    Promotions++;
                    Assert.That(ifMatch, Is.EqualTo(Slot.ETag));
                    if (InterruptPromotion)
                    {
                        throw Offline();
                    }
                    Slot.ReleaseId = ReleaseId;
                }
                return Reply(Slot);
            }
            throw new InvalidOperationException($"Unexpected request {method} {path}");
        }

        private static NebulaException Offline() => new NebulaException(0, "networkError", "Offline", true);
    }
}
