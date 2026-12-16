using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Nebula.Shared;
using Newtonsoft.Json;
using UnityEngine.Scripting;

namespace Nebula.Editor
{
    public sealed class PublishedRelease
    {
        private readonly NebulaPublisher _publisher;
        internal PublishedRelease(NebulaPublisher publisher, string containerId, string id, int version)
        {
            _publisher = publisher;
            ContainerId = containerId;
            Id = id;
            Version = version;
        }

        public string ContainerId { get; }
        public string Id { get; }
        public int Version { get; }

        public Task<ChannelView> PromoteAsync(Channel channel, CancellationToken ct = default) =>
            _publisher.PromoteAsync(ContainerId, Id, channel, ct);
    }

    /// <summary>Publishes staged artifacts without moving any channel. Re-run with identical inputs to resume.</summary>
    public sealed class NebulaPublisher
    {
        private static bool ValidId(string value) =>
            Guid.TryParseExact(value, "D", out var id) && id != Guid.Empty;

        [Preserve]
        internal sealed class Artifact
        {
            public string Target, CompatibilityId, Sha256, Status, ArtifactId;
            public long ByteLength;

            public void Check(StagedFile source)
            {
                if (Target != source.Target || CompatibilityId != source.CompatibilityId ||
                    ByteLength != source.ByteLength || Sha256 != source.Sha256 ||
                    !(Status == "Pending" || Status == "Verified" && ValidId(ArtifactId)))
                    throw new InvalidDataException($"Artifact does not match the staged {source.Target} ZIP.");
            }
        }

        [Preserve]
        internal sealed class Release
        {
            public string Id, ContainerId, State;
            public int Version;
            public Artifact[] Artifacts;
            public BundleBinding[] Bindings;
            public ContentEntry[] Entries = Array.Empty<ContentEntry>();

            public void Check(string id, StagedArtifact[] stages)
            {
                var files = stages.SelectMany(s => s.Files).ToArray();
                var expected = stages.SelectMany(s => s.Bindings).ToArray();
                if (Bindings?.Length != expected.Length || expected.Any(b => !Bindings.Any(a =>
                    a?.Target == b.Target && a.Address == b.Address && a.Sha256 == b.Sha256 &&
                    a.Dependencies != null && a.Dependencies.SequenceEqual(b.Dependencies))))
                    throw new InvalidDataException("Server bundle bindings differ from staging.");
                if (!ValidId(Id) || ContainerId != id || Artifacts?.Length != files.Length ||
                    Version <= 0 || (State != "Draft" && State != "Finalized"))
                    throw new InvalidDataException("Expected a matching draft or finalized release.");
                if (NebulaPublication.EntrySignature(Entries) != NebulaPublication.EntrySignature(stages[0].Entries))
                    throw new InvalidDataException("The server returned a different address map.");
                foreach (var file in files)
                {
                    var item = Artifacts.SingleOrDefault(x => x?.Target == file.Target && x.Sha256 == file.Sha256)
                        ?? throw new InvalidDataException($"Missing target {file.Target}.");
                    item.Check(file);
                    if (State == "Finalized" && item.Status != "Verified")
                        throw new InvalidDataException("Finalized release contains unverified content.");
                }
            }
        }

        [Preserve]
        internal sealed class Receipt
        {
            public string State, Result;
        }

        // The commit receipt recovers release identity, so a checkpoint only needs preallocated keys.
        private sealed class Job
        {
            public string Subject;
            public string Key;
            public string FinalizeKey;
            public string[] UploadKeys;
            public string ETag;
        }

        private readonly INebulaApi _api;
        private readonly string _jobs;

        /// <summary>For automation. Read the Publishing key from a secret store outside the Unity project.</summary>
        public static NebulaPublisher FromPublishingKey(string endpoint, string key)
        {
            if (string.IsNullOrWhiteSpace(key) || !key.StartsWith("pub_", StringComparison.Ordinal) || key.Length == 4)
                throw new ArgumentException("Supply a Publishing key.", nameof(key));
            return new NebulaPublisher(new NebulaApi(endpoint, key));
        }

        public NebulaPublisher(INebulaApi api) : this(api, Path.Combine("Library", "Nebula", "Jobs")) { }

        internal NebulaPublisher(INebulaApi api, string jobs)
        {
            _api = api ?? throw new ArgumentNullException(nameof(api));
            _jobs = Path.GetFullPath(jobs);
        }

        public async Task<PublishedRelease> PublishAsync(string containerId, IEnumerable<StagedArtifact> artifacts,
            string notes = "", IProgress<float> progress = null, CancellationToken ct = default)
        {
            StagedArtifact.CheckContainer(containerId);
            var stages = (artifacts ?? throw new ArgumentNullException(nameof(artifacts))).ToArray();
            if (stages.Length == 0 || stages.Any(f => f == null || f.ContainerId != containerId) ||
                stages.Select(f => f.Target).Distinct().Count() != stages.Length)
                throw new ArgumentException("Supply exactly one staged build per requested target for this container.");
            stages = stages.OrderBy(f => f.Target, StringComparer.Ordinal).ToArray();
            ct.ThrowIfCancellationRequested();
            await Task.Run(() =>
            {
                foreach (var file in stages) file.Verify(ct);
            }, ct);

            var signature = NebulaPublication.EntrySignature(stages[0].Entries);
            if (stages.Skip(1).Any(file => NebulaPublication.EntrySignature(file.Entries) != signature))
                throw new InvalidDataException("All target builds must use the same address map.");
            var files = stages.SelectMany(s => s.Files.OrderBy(f => f.Sha256, StringComparer.Ordinal)).ToArray();
            var declarations = files.Select(f => new
                {
                    target = f.Target, compatibilityId = f.CompatibilityId, sha256 = f.Sha256, byteLength = f.ByteLength
                }).ToArray();
            notes ??= "";
            var entries = stages[0].Entries.Select(e => new ContentEntry
            {
                Address = e.Address, Entry = e.Entry, Kind = e.Kind, Tags = e.Tags,
                Meta = e.Meta.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                    .ToDictionary(pair => pair.Key, pair => pair.Value)
            }).ToArray();
            var bindings = stages.SelectMany(s => s.Bindings).ToArray();
            var request = new { notes, artifacts = declarations, entries, bindings };
            CheckSize(entries, request);
            var path = $"/containers/{containerId}/releases";
            var subject = await Subject(containerId, "publish", ct);
            var journal = Journal(path, request);
            using var guard = Lock(journal);
            var resuming = File.Exists(journal);
            var job = Open(journal, subject, files.Length);
            var release = resuming ? await ReconcileDraft(path, job.Key, ct) : null;
            if (release == null)
            {
                try
                {
                    release = await _api.SendAsync<Release>("POST", path, request, job.Key, ct: ct);
                }
                catch (NebulaException ex) when (ex.Retryable)
                {
                    release = await ReconcileDraft(path, job.Key, ct);
                    if (release == null) throw;
                }
            }

            release.Check(containerId, stages);
            var releasePath = path + "/" + release.Id;
            for (int i = 0; i < files.Length; i++)
            {
                var file = files[i];
                if (release.Artifacts.Single(a => a.Target == file.Target && a.Sha256 == file.Sha256).Status != "Verified")
                {
                    var uploadPath = $"{releasePath}/artifacts/{file.Target}/{file.CompatibilityId}/{file.Sha256}";
                    try
                    {
                        var uploaded = await _api.SendAsync<Artifact>("PUT", uploadPath,
                            key: job.UploadKeys[i], uploadFile: file.ZipPath,
                            progress: new UploadProgress(progress, i, files.Length), ct: ct);
                        uploaded.Check(file);
                        if (uploaded.Status != "Verified")
                            throw new InvalidDataException($"Upload for {file.Target} is still pending.");
                    }
                    catch (NebulaException ex) when (ex.Retryable)
                    {
                        release = await GetRelease(releasePath, release.Id, ct);
                        release.Check(containerId, stages);
                        if (release.Artifacts.Single(a => a.Target == file.Target && a.Sha256 == file.Sha256).Status != "Verified") throw;
                    }
                }
                progress?.Report((float)(i + 1) / (files.Length + 1));
            }

            if (release.State != "Finalized")
            {
                var id = release.Id;
                try
                {
                    release = await _api.SendAsync<Release>("POST", releasePath + "/finalize", key: job.FinalizeKey, ct: ct);
                }
                catch (NebulaException ex) when (ex.Retryable)
                {
                    release = await GetRelease(releasePath, id, ct);
                    if (release.State != "Finalized") throw;
                }
                release.Check(containerId, stages);
                if (release.Id != id || release.State != "Finalized")
                    throw new InvalidDataException("Server did not finalize the expected release.");
            }
            progress?.Report(1);
            File.Delete(journal);
            return new PublishedRelease(this, containerId, release.Id, release.Version);
        }

        internal static void CheckSize(ContentEntry[] entries, object request)
        {
            // The server stores System.Text.Json's ASCII-safe form, including escaped HTML characters.
            var encoded = JsonConvert.SerializeObject(entries, new JsonSerializerSettings
                { StringEscapeHandling = StringEscapeHandling.EscapeNonAscii });
            long length = encoded.Length;
            for (int i = 0; i < encoded.Length; i++)
            {
                if (encoded[i] == '\\')
                {
                    if (encoded[++i] == '"') length += 4;
                }
                else if ("<>&'+`".IndexOf(encoded[i]) >= 0 || encoded[i] == 127) length += 5;
            }
            if (length > 512 * 1024)
                throw new InvalidDataException("Reduce the address map to 512 Ki characters including JSON escaping.");
            if (Encoding.UTF8.GetByteCount(JsonConvert.SerializeObject(request)) > 2 * 1024 * 1024)
                throw new InvalidDataException("Reduce the notes and entry map to fit a 2 MiB draft.");
        }

        public Task<ChannelView> PromoteAsync(string containerId, string releaseId, Channel channel,
            CancellationToken ct = default) => PromoteReviewedAsync(containerId, releaseId, channel, null, ct);

        public async Task<ChannelView> PromoteReviewedAsync(string containerId, string releaseId, Channel channel,
            string expectedETag, CancellationToken ct = default)
        {
            StagedArtifact.CheckContainer(containerId);
            if (!ValidId(releaseId)) throw new ArgumentException("Invalid release ID.");
            if (!Enum.IsDefined(typeof(Channel), channel)) throw new ArgumentOutOfRangeException(nameof(channel));
            var path = $"/containers/{containerId}/channels/{channel}";
            var body = new { releaseId };
            var subject = await Subject(containerId, "promote" + channel, ct);
            var journal = Journal(path, body);
            using var guard = Lock(journal);
            var current = await _api.SendAsync<ChannelView>("GET", path, ct: ct);
            if (current.Channel != channel.ToString() || string.IsNullOrWhiteSpace(current.ETag))
                throw new InvalidDataException("Missing channel or ETag.");
            if (current.ReleaseId == releaseId)
            {
                File.Delete(journal);
                return current;
            }
            if (expectedETag != null && expectedETag != current.ETag)
                throw new InvalidOperationException("The channel changed since your review. Refresh it before promoting.");
            var job = Open(journal, subject, 0, current.ETag);
            if (job.ETag != current.ETag)
            {
                File.Delete(journal);
                throw new InvalidOperationException("Channel changed. Review the current release and explicitly promote again.");
            }
            ChannelView result;
            try
            {
                result = await _api.SendAsync<ChannelView>("PUT", path, body, job.Key, job.ETag, ct: ct);
            }
            catch (NebulaException ex) when (ex.Status == 412)
            {
                File.Delete(journal);
                throw;
            }
            catch (NebulaException ex) when (ex.Retryable)
            {
                result = await _api.SendAsync<ChannelView>("GET", path, ct: ct);
                if (result.ReleaseId != releaseId) throw;
            }
            if (result.Channel != channel.ToString() || result.ReleaseId != releaseId)
                throw new InvalidDataException("Channel did not move to the requested release.");
            File.Delete(journal);
            return result;
        }

        private async Task<string> Subject(string containerId, string permission, CancellationToken ct)
        {
            var identity = await _api.SendAsync<IdentityView>("GET", "/me", ct: ct);
            if (string.IsNullOrWhiteSpace(identity?.SubjectId)) throw new InvalidDataException("Missing publisher identity.");
            if (!identity.CanPublishTo(containerId, permission))
                throw new UnauthorizedAccessException($"Missing {permission} permission for {containerId}.");
            return identity.SubjectId;
        }

        private async Task<Release> ReconcileDraft(string path, string key, CancellationToken ct)
        {
            Receipt receipt;
            try { receipt = await _api.SendAsync<Receipt>("GET", "/operations/" + key, ct: ct); }
            catch (NebulaException ex) when (ex.Status == 404) { return null; }
            if (receipt.State != "Succeeded" || !ValidId(receipt.Result))
                throw new InvalidDataException("Draft outcome is still uncertain. Retry with the original inputs.");
            return await GetRelease(path + "/" + receipt.Result, receipt.Result, ct);
        }

        private async Task<Release> GetRelease(string path, string expected, CancellationToken ct)
        {
            var release = await _api.SendAsync<Release>("GET", path, ct: ct);
            if (release.Id != expected) throw new InvalidDataException("Unexpected release ID.");
            return release;
        }

        private string Journal(string path, object payload)
        {
            var json = JsonConvert.SerializeObject(new { _api.Endpoint, path, payload });
            using var hash = SHA256.Create();
            var name = BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(json))).Replace("-", "");
            Directory.CreateDirectory(_jobs);
            return Path.Combine(_jobs, name + ".json");
        }

        private static FileStream Lock(string path) =>
            new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);

        private static Job Open(string path, string subject, int targets, string etag = null)
        {
            if (File.Exists(path))
            {
                var old = JsonConvert.DeserializeObject<Job>(File.ReadAllText(path));
                if (old == null || old.Subject != subject || !ValidId(old.Key) ||
                    !ValidId(old.FinalizeKey) || old.UploadKeys?.Length != targets ||
                    old.UploadKeys.Any(k => !ValidId(k)))
                    throw new InvalidDataException($"Check the pending Nebula job and sign in as its original publisher: {path}");
                return old;
            }
            var job = new Job
            {
                Subject = subject, Key = Guid.NewGuid().ToString(), ETag = etag,
                FinalizeKey = Guid.NewGuid().ToString(),
                UploadKeys = Enumerable.Range(0, targets).Select(_ => Guid.NewGuid().ToString()).ToArray()
            };
            var temp = path + "." + job.Key + ".tmp";
            File.WriteAllText(temp, JsonConvert.SerializeObject(job));
            File.Move(temp, path);
            return job;
        }

        private sealed class UploadProgress : IProgress<float>
        {
            private readonly IProgress<float> _progress;
            private readonly int _index;
            private readonly int _count;
            public UploadProgress(IProgress<float> progress, int index, int count) =>
                (_progress, _index, _count) = (progress, index, count);
            public void Report(float value) =>
                _progress?.Report((_index + Math.Max(0, Math.Min(value, 1))) / (_count + 1));
        }
    }
}
