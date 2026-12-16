using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nebula.Shared;
using Newtonsoft.Json;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace Nebula.Editor
{
    public sealed partial class NebulaWorkspace
    {
        private sealed class ContainerInfo
        {
            public string Id { get; set; }
            public string Name { get; set; }
        }

        private sealed class Page<T>
        {
            public T[] Items { get; set; }
            public bool HasMore { get; set; }
        }

        private sealed class Review
        {
            public List<string> Descriptors { get; set; } = new List<string>();
            public string Profile { get; set; }
            public string Notes { get; set; } = "";
            public string ReleaseId { get; set; }
            public int Version { get; set; }
            public bool Interrupted { get; set; }
        }

        [NonSerialized] private Review stage;

        [NonSerialized] private string statePath;

        [NonSerialized] private string signedEndpoint;

        [NonSerialized] private ChannelView[] channels;

        [NonSerialized] private string impact;

        internal static bool IsAllowed(IdentityView user, string permission, string id) =>
            user?.CanPublishTo(id, permission) == true;

        internal static long ChangedBytes(StagedArtifact stage, NebulaPublisher.Artifact[] previous)
        {
            var existing = previous.Where(f => f.Target == stage.Target && f.CompatibilityId == stage.CompatibilityId)
                .Select(f => (f.Sha256, f.ByteLength)).ToHashSet();
            return stage.Files.Where(f => !existing.Contains((f.Sha256, f.ByteLength))).Sum(f => f.ByteLength);
        }

        internal static string Changes(ContentEntry[] old, ContentEntry[] next)
        {
            var previous = old.ToDictionary(e => e.Address);
            var current = next.ToDictionary(e => e.Address);
            int changed = current.Keys.Intersect(previous.Keys).Count(key =>
                NebulaPublication.EntrySignature(new[] { previous[key] }) != NebulaPublication.EntrySignature(new[] { current[key] }));
            return $"{current.Keys.Except(previous.Keys).Count()} added, {changed} edited, {previous.Keys.Except(current.Keys).Count()} removed";
        }

        private void Status(string text, bool warn = false)
        {
            var label = Q<Label>("status");
            label.text = text;
            label.EnableInClassList("warning", warn);
        }

        private void UpdateState()
        {
            var busy = pending != null;
            var endpoint = PublishingUrl;
            if (api != null && endpoint != signedEndpoint)
            {
                Logout();
            }
            Uri uri = null;
            string problem = null;
            try
            {
                uri = new Uri(NebulaApi.NormalizeEndpoint(endpoint));
            }
            catch (ArgumentException ex)
            {
                problem = ex.Message;
            }
            var valid = uri != null;
            Q<Label>("endpoint").text = valid ? uri.Authority : "Choose HTTPS settings";
            Q<Label>("endpoint").tooltip = valid ? uri.AbsoluteUri : problem;
            Q<Button>("account").text = api == null ? "Sign in" : "Sign out";
            Q<Button>("account").tooltip = identity?.SubjectId ?? "Open browser sign-in";
            Enable("project", !busy);
            Enable("account", !busy && valid);
            Enable("controls", !busy);
            ShowElement("cancel", busy);
            if (!busy)
            {
                ShowElement("progress", false);
                ShowElement("code", false);
            }
            foreach (var name in new[] { "container", "save", "validate", "add", "search", "filter", "build", "import", "profile", "notes" })
            {
                Enable(name, publication);
            }
            var id = publication ? publication.ContainerId : "";
            var canPublish = IsAllowed(identity, "publish", id);
            Enable("browse", publication && identity?.Permissions?.Contains("publish") == true);
            Enable("refresh", publication && canPublish);
            Enable("publish", publication && canPublish && stage?.Descriptors?.Count > 0 && channels != null);
            foreach (var channel in new[] { "Dev", "Production" })
            {
                Enable(channel == "Dev" ? "dev" : "production",
                    publication && IsAllowed(identity, "promote" + channel, id) && !string.IsNullOrEmpty(stage?.ReleaseId) &&
                    channels?.Any(c => c.Channel == channel && c.ReleaseId != stage.ReleaseId) == true);
            }
        }

        private void Logout()
        {
            api = null;
            identity = null;
            signedEndpoint = null;
            channels = null;
            impact = null;
            Q<Label>("code").text = "";
            if (isReview)
            {
                ReviewStaging();
            }
            Status("Signed out. Local editing is available.");
        }

        private async void Run(Func<CancellationToken, Task> action)
        {
            if (pending != null)
            {
                return;
            }
            using var cancel = new CancellationTokenSource();
            pending = cancel;
            UpdateState();
            try
            {
                await action(cancel.Token);
            }
            catch (OperationCanceledException)
            {
                if (pending == cancel)
                {
                    Status("Cancelled. Resume an interrupted publish with the same staged files and notes.");
                }
            }
            catch (Exception ex)
            {
                if (pending != cancel)
                {
                    return;
                }
                if (ex is NebulaException error && error.Status == 401)
                {
                    Logout();
                }
                Status(ex.Message, true);
            }
            finally
            {
                if (pending == cancel)
                {
                    pending = null;
                    Q<Label>("code").text = "";
                    UpdateState();
                }
            }
        }

        private async Task Login(CancellationToken ct)
        {
            var endpoint = PublishingUrl;
            Status("Requesting browser sign-in…");
            var login = await NebulaApi.BeginDeviceLoginAsync(endpoint, ct);
            ct.ThrowIfCancellationRequested();
            Q<Label>("code").text = $"Approve in the browser with code   {login.UserCode}   ·   expires {login.ExpiresAt.LocalDateTime:t}";
            ShowElement("code", true);
            Application.OpenURL(login.VerificationUri);
            Status("Waiting for browser approval…");
            var session = await login.WaitForApprovalAsync(ct);
            var user = await session.MeAsync(ct);
            ct.ThrowIfCancellationRequested();
            signedEndpoint = endpoint;
            api = session;
            identity = user;
            Status(user.Permissions?.Contains("publish") == true ? "Signed in. Choose a container or review staged content."
                : "Signed in without publishing permission. Ask a project administrator for access.");
        }

        private async Task Browse(CancellationToken ct)
        {
            var menu = new GenericDropdownMenu();
            int number = 1;
            var seen = new HashSet<string>();
            while (true)
            {
                var page = await api.SendAsync<Page<ContainerInfo>>("GET", $"/containers?page={number++}&pageSize=100", ct: ct);
                foreach (var info in page.Items)
                {
                    if (!seen.Add(info.Id))
                    {
                        throw new InvalidDataException("Container list changed. Refresh and retry.");
                    }
                    menu.AddItem(info.Name + "   ·   " + info.Id, info.Id == publication.ContainerId, () => SetContainer(info.Id));
                }
                if (!page.HasMore || page.Items.Length == 0)
                {
                    break;
                }
            }
            if (seen.Count == 0)
            {
                Status("No assigned containers. Contact the project administrator.", true);
                return;
            }
            var button = Q<Button>("browse");
            menu.DropDown(button.worldBound, button, DropdownMenuSizeMode.Content);
        }

        private void BindReview()
        {
            Q<TextField>("notes").RegisterValueChangedCallback(e =>
            {
                stage.Notes = e.newValue;
                SaveStaging();
            });
            Q<TextField>("profile").RegisterValueChangedCallback(e =>
            {
                stage.Profile = e.newValue;
                SaveStaging();
            });
            Q<Button>("build").clicked += () => Run(Build);
            Q<Button>("import").clicked += () => Run(Import);
            Q<Button>("refresh").clicked += () => Run(Refresh);
            Q<Button>("publish").clicked += () => Run(Publish);
            Q<Button>("dev").clicked += () => Run(ct => Promote(Channel.Dev, ct));
            Q<Button>("production").clicked += () => Run(ct => Promote(Channel.Production, ct));
        }

        private void LoadStaging()
        {
            channels = null;
            impact = null;
            statePath = null;
            stage = new Review();
            if (publication)
            {
                var scope = Hash128.Compute((PublishingUrl ?? "") + "\n" +
                    AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(publication)) + "\n" + publication.ContainerId);
                statePath = Path.Combine("Library", "Nebula", "Workspace", scope + ".json");
                if (NebulaProjectSettings.instance.CanRestoreStaging && File.Exists(statePath))
                {
                    try
                    {
                        stage = JsonConvert.DeserializeObject<Review>(File.ReadAllText(statePath)) ?? new Review();
                    }
                    catch (JsonException)
                    {
                        Status("Saved staging state is invalid. Import the original descriptors.", true);
                    }
                }
            }
            if (string.IsNullOrWhiteSpace(stage.Profile))
            {
                stage.Profile = project ? project.ContentCompatibilityVersion : "1";
            }
            Q<TextField>("notes").SetValueWithoutNotify(stage.Notes);
            Q<TextField>("profile").SetValueWithoutNotify(stage.Profile);
            if (isReview)
            {
                ReviewStaging();
            }
        }

        private void SaveStaging()
        {
            if (statePath == null)
            {
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(statePath));
            var temp = statePath + ".tmp";
            File.WriteAllText(temp, JsonConvert.SerializeObject(stage));
            if (File.Exists(statePath))
            {
                File.Replace(temp, statePath, null);
            }
            else
            {
                File.Move(temp, statePath);
            }
        }

        private Task Build(CancellationToken ct)
        {
            if (!ValidateContent(true))
            {
                return Task.CompletedTask;
            }
            var artifact = BundleBuilder.Build(publication, EditorUserBuildSettings.activeBuildTarget, stage.Profile);
            Include(artifact);
            if (NebulaProjectSettings.instance.CanRevealBuild)
            {
                EditorUtility.RevealInFinder(artifact.DescriptorPath);
            }
            return Task.CompletedTask;
        }

        private Task Import(CancellationToken ct)
        {
            var path = EditorUtility.OpenFilePanel("Select artifact.json", "Library/Nebula/Builds", "json");
            if (!string.IsNullOrEmpty(path))
            {
                Include(StagedArtifact.Load(path));
            }
            return Task.CompletedTask;
        }

        private void Include(StagedArtifact file)
        {
            if (file.ContainerId != publication.ContainerId)
            {
                throw new InvalidDataException("Choose the matching container first.");
            }
            stage.Descriptors.RemoveAll(path => File.Exists(path) && StagedArtifact.Load(path).Target == file.Target);
            stage.Descriptors.Add(file.DescriptorPath);
            stage.Interrupted = false;
            channels = null;
            impact = null;
            SaveStaging();
            ReviewStaging();
            Status($"Staged {file.Target}. Review changes before publishing.");
        }

        private void ReviewStaging()
        {
            if (stage == null)
            {
                return;
            }
            Q<Label>("target").text = EditorUserBuildSettings.activeBuildTarget + "   ·   Unity " + Application.unityVersion;
            var container = Q<VisualElement>("staging");
            container.Clear();
            long total = 0;
            foreach (var path in stage.Descriptors)
            {
                var row = new VisualElement();
                row.AddToClassList("row");
                string text;
                Foldout details = null;
                try
                {
                    var item = StagedArtifact.Load(path);
                    total += item.ByteLength;
                    details = new Foldout { text = "Download sizes on an empty cache", value = false };
                    var sizes = item.Files.ToDictionary(f => f.Sha256, f => f.ByteLength);
                    var shared = item.Bindings.SelectMany(b => b.Dependencies).GroupBy(d => d)
                        .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
                    foreach (var binding in item.Bindings)
                    {
                        var dependencies = binding.Dependencies.Sum(d => sizes[d]);
                        var bytes = sizes[binding.Sha256] + dependencies;
                        var common = binding.Dependencies.Where(shared.Contains).Sum(d => sizes[d]);
                        var line = $"{binding.Address}    {EditorUtility.FormatBytes(bytes)}   ·   {EditorUtility.FormatBytes(dependencies)} dependencies";
                        details.Add(new Label(line) { enableRichText = false });
                        if (common >= 8 * 1024 * 1024)
                        {
                            details.value = true;
                            details.Add(new HelpBox($"Large shared download of {EditorUtility.FormatBytes(common)} for {binding.Address}.",
                                HelpBoxMessageType.Warning));
                        }
                    }
                    text = $"{item.Target}   ·   {item.CompatibilityId}\n{EditorUtility.FormatBytes(item.ByteLength)}   ·   {item.Entries.Length} addresses   ·   {item.Files.Length} bundles";
                }
                catch (Exception ex)
                {
                    text = ex.Message;
                }
                var label = new Label(text) { tooltip = path, enableRichText = false };
                label.AddToClassList("grow");
                label.AddToClassList("hint");
                row.Add(label);
                row.Add(new Button(() =>
                {
                    stage.Descriptors.Remove(path);
                    channels = null;
                    impact = null;
                    SaveStaging();
                    ReviewStaging();
                    UpdateState();
                })
                { text = "Remove" });
                container.Add(row);
                if (details != null)
                {
                    container.Add(details);
                }
            }
            Q<Label>("size").text = stage.Descriptors.Count == 0 ? "No staged artifacts" : EditorUtility.FormatBytes(total) + " total";
            Q<Label>("impact").text = impact ?? "Stage every target before publishing. Refresh to compare with the current releases.";
            Q<Label>("release").text = string.IsNullOrEmpty(stage.ReleaseId) ? "No release published here yet." :
                $"Last published   v{stage.Version}\n{stage.ReleaseId}";
            Q<Button>("publish").text = stage.Interrupted ? "Resume publish" : "Publish release";
        }

        private async Task Refresh(CancellationToken ct)
        {
            StagedArtifact.CheckContainer(publication.ContainerId);
            identity = await api.MeAsync(ct);
            var path = "/containers/" + publication.ContainerId;
            var result = await api.SendAsync<Page<ChannelView>>("GET", path + "/channels", ct: ct);
            var staged = stage.Descriptors.Select(StagedArtifact.Load).ToArray();
            var next = staged.FirstOrDefault()?.Entries;
            var lines = new List<string>();
            foreach (var channel in result.Items)
            {
                if (channel.ReleaseId == null)
                {
                    lines.Add(channel.Channel + "   ·   empty");
                    continue;
                }
                if (!Guid.TryParseExact(channel.ReleaseId, "D", out _))
                {
                    throw new InvalidDataException("Invalid release ID.");
                }
                var active = await api.SendAsync<NebulaPublisher.Release>("GET", path + "/releases/" + channel.ReleaseId, ct: ct);
                lines.Add($"{channel.Channel}   ·   v{active.Version}   ·   {EditorUtility.FormatBytes(active.Artifacts.Sum(a => a.ByteLength))}");
                if (next == null)
                {
                    continue;
                }
                lines.Add($"{EditorUtility.FormatBytes(staged.Sum(s => ChangedBytes(s, active.Artifacts)))} new bytes vs this channel before reuse from other releases");
                lines.Add(Changes(active.Entries ?? Array.Empty<ContentEntry>(), next));
                var removed = active.Artifacts.Select(a => a.Target).Except(staged.Select(s => s.Target)).ToArray();
                if (removed.Length > 0)
                {
                    lines.Add("Missing targets: " + string.Join(", ", removed));
                }
            }
            channels = result.Items;
            impact = string.Join("\n", lines);
            ReviewStaging();
            Status("Reviewed current channel assignments. Promotion is always a separate action.");
        }

        private async Task Publish(CancellationToken ct)
        {
            if (!ValidateContent(true))
            {
                return;
            }
            var files = stage.Descriptors.Select(StagedArtifact.Load).OrderBy(f => f.Target, StringComparer.Ordinal).ToArray();
            var expected = NebulaPublication.EntrySignature(publication.Items.Select(item => item.Describe()));
            foreach (var file in files)
            {
                if (expected != NebulaPublication.EntrySignature(file.Entries) ||
                    (file.Target == EditorUserBuildSettings.activeBuildTarget.ToString() && file.SourceFingerprint != publication.Fingerprint()))
                {
                    throw new InvalidDataException($"Rebuild {file.Target}. Its entry map or dependencies have changed.");
                }
            }
            if (!EditorUtility.DisplayDialog("Publish release", $"Finalize {files.Length} staged target(s) for {publication.ContainerId}?\n{impact}\n\nNo channels will move.", "Publish", "Cancel"))
            {
                return;
            }
            var bar = Q<ProgressBar>("progress");
            bar.value = 0;
            bar.title = "Verifying staged files…";
            ShowElement("progress", true);
            var uploads = files.SelectMany(f => f.Files).ToArray();
            var progress = new WorkspaceProgress
            {
                OnReport = value =>
            {
                if (ct.IsCancellationRequested)
                {
                    return;
                }
                bar.value = value;
                var index = (int)(value * (uploads.Length + 1));
                bar.title = index < uploads.Length ? $"{uploads[index].Target} bundle {index + 1}/{uploads.Length}   ·   {value * (uploads.Length + 1) - index:P0}" : "Finalizing…";
            }
            };
            stage.Interrupted = true;
            SaveStaging();
            var published = await new NebulaPublisher(api).PublishAsync(publication.ContainerId, files, stage.Notes, progress, ct);
            stage.Interrupted = false;
            stage.ReleaseId = published.Id;
            stage.Version = published.Version;
            SaveStaging();
            ReviewStaging();
            Status($"Published v{published.Version}. Both channels are unchanged.");
        }

        private async Task Promote(Channel channel, CancellationToken ct)
        {
            var slot = channels.Single(c => c.Channel == channel.ToString());
            if (!EditorUtility.DisplayDialog("Promote release", $"Point {channel} at v{stage.Version} for {publication.ContainerId}?\n\n{impact}", "Promote", "Cancel"))
            {
                return;
            }
            await new NebulaPublisher(api).PromoteReviewedAsync(publication.ContainerId, stage.ReleaseId, channel, slot.ETag, ct);
            channels = null;
            await Refresh(ct);
            Status($"Promoted v{stage.Version} to {channel}.");
        }
    }

    internal sealed class WorkspaceProgress : IProgress<float>
    {
        public Action<float> OnReport { get; set; }

        public void Report(float value) => OnReport(value);
    }
}
