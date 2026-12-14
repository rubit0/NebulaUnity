#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Nebula.Editor.API;
using Nebula.Editor.API.Dtos.Requests;
using Nebula.Shared;
using Newtonsoft.Json;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace Nebula.Editor
{
    public class AssetsManagerWindow : EditorWindow
    {
        // Constants
        private const string EDITOR_PREFS_AUTH_TOKEN_KEY = "Nebula_AuthToken";
        
        // Data
        private AssetProxy[] _proxies;
        private int _selectedProxyIndex;
        
        // Options
        private bool _buildForWeb;
        private bool _buildForIOS;
        private bool _buildForAndroid;
        private bool _buildForVisionOS;
        private string _releaseNotes = "";
        
        // Status window
        private string _buildStatusMessage = "";
        private Label _activity;
        [NonSerialized] private bool _isPerformingBuild;
        
        // Auth token 
        [NonSerialized] private string _authToken = "";
        private bool _isEditingToken = false;
        
        [MenuItem("Nebula/Nebula Assets Manager")]
        public static void ShowWindow()
        {
            var window = GetWindow<AssetsManagerWindow>("Nebula Assets Manager");
            window.Show();
            window.RefreshView();
        }
        
        [MenuItem("Nebula/Configure Auth Token")]
        public static void ShowAuthTokenWindow()
        {
            var window = GetWindow<AssetsManagerWindow>("Nebula Assets Manager");
            window._isEditingToken = true;
            window.Show();
            window.RefreshView();
        }
        
        private void LoadData()
        {
            // Load auth token
            _authToken = EditorPrefs.GetString(EDITOR_PREFS_AUTH_TOKEN_KEY, "");
            
            // Find all AssetContainerProxy instances in the project
            var guids = AssetDatabase.FindAssets($"t:{nameof(AssetProxy)}");
            _proxies = guids
                .Select(guid => AssetDatabase.LoadAssetAtPath<AssetProxy>(AssetDatabase.GUIDToAssetPath((string)guid)))
                .Where(proxy => !string.IsNullOrEmpty(proxy.Id))
                .ToArray();
        }
        
        private void UpdateStatus(string message)
        {
            _buildStatusMessage += $"> {message}\n";
            SessionState.SetString(ActivityKey, _buildStatusMessage);
            if (_activity != null) _activity.text = _buildStatusMessage;
        }

        public void CreateGUI()
        {
            minSize = new Vector2(310, 280);
            var root = rootVisualElement;
            root.Clear();
            var path = Path.ChangeExtension(AssetDatabase.GetAssetPath(MonoScript.FromScriptableObject(this)), "uxml");
            AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(path).CloneTree(root);
            _activity = root.Q<Label>("activity");
            _buildStatusMessage = SessionState.GetString(ActivityKey, "");
            _activity.text = _buildStatusMessage;
            root.Q<Button>("change").clicked += () => EditToken(true);
            root.Q<Button>("cancel").clicked += () => EditToken(false);
            root.Q<Button>("save").clicked += () =>
            {
                var token = root.Q<TextField>("token").value?.Trim();
                if (string.IsNullOrEmpty(token))
                {
                    UpdateStatus("Enter a token before saving.");
                    return;
                }
                EditorPrefs.SetString(EDITOR_PREFS_AUTH_TOKEN_KEY, token);
                EditToken(false);
                UpdateStatus("Authentication token saved.");
            };
            root.Q<Button>("refresh").clicked += RefreshView;
            var dropdown = root.Q<DropdownField>("proxy");
            dropdown.RegisterValueChangedCallback(_ =>
            {
                _selectedProxyIndex = dropdown.index;
                UpdateSelection();
            });
            var notes = root.Q<TextField>("notes");
            notes.SetValueWithoutNotify(_releaseNotes);
            notes.RegisterValueChangedCallback(e => _releaseNotes = e.newValue);
            BindTarget("web", _buildForWeb, value => _buildForWeb = value);
            BindTarget("android", _buildForAndroid, value => _buildForAndroid = value);
            BindTarget("ios", _buildForIOS, value => _buildForIOS = value);
            BindTarget("vision", _buildForVisionOS, value => _buildForVisionOS = value);
            root.Q<Button>("build").clicked += Publish;
            RefreshView();
            var pending = SessionState.GetString(PendingKey, "");
            if (pending.Length > 0 && !_isPerformingBuild)
            {
                _isPerformingBuild = true;
                root.Q("publish").SetEnabled(false);
                EditorApplication.delayCall += () =>
                {
                    if (!this || SessionState.GetString(PendingKey, "") != pending) return;
                    SessionState.EraseString(PendingKey);
                    ContinuePublish(JsonConvert.DeserializeObject<PublishJob>(pending));
                };
            }
        }

        private void BindTarget(string name, bool value, Action<bool> set)
        {
            var toggle = rootVisualElement.Q<Toggle>(name);
            toggle.SetValueWithoutNotify(value);
            toggle.RegisterValueChangedCallback(e =>
            {
                set(e.newValue);
                UpdateSelection();
            });
        }

        private void EditToken(bool editing)
        {
            _isEditingToken = editing;
            RefreshView();
        }

        private void RefreshView()
        {
            var root = rootVisualElement;
            var dropdown = root.Q<DropdownField>("proxy");
            if (dropdown == null) return;
            LoadData();
            var auth = _isEditingToken || string.IsNullOrEmpty(_authToken);
            root.Q("auth").style.display = auth ? DisplayStyle.Flex : DisplayStyle.None;
            root.Q("publish").style.display = auth ? DisplayStyle.None : DisplayStyle.Flex;
            root.Q<TextField>("token").SetValueWithoutNotify("");
            root.Q<Button>("cancel").SetEnabled(!string.IsNullOrEmpty(_authToken));
            dropdown.choices = _proxies.Select(p => $"{p.InternalName} ({p.Id})").ToList();
            _selectedProxyIndex = _proxies.Length == 0 ? -1 : Mathf.Clamp(_selectedProxyIndex, 0, _proxies.Length - 1);
            dropdown.SetValueWithoutNotify(_selectedProxyIndex < 0 ? "" : dropdown.choices[_selectedProxyIndex]);
            dropdown.SetEnabled(_proxies.Length > 0);
            UpdateSelection();
        }

        private void UpdateSelection()
        {
            var valid = _selectedProxyIndex >= 0 && _selectedProxyIndex < _proxies.Length;
            rootVisualElement.Q<Label>("id").text = valid
                ? _proxies[_selectedProxyIndex].Id : "No proxies with a container ID found.";
            rootVisualElement.Q<Button>("build").SetEnabled(valid && !_isPerformingBuild &&
                (_buildForWeb || _buildForIOS || _buildForVisionOS || _buildForAndroid));
        }

        private const string PendingKey = "Nebula.PendingPublish";
        private const string ActivityKey = "Nebula.PublishActivity";

        // Only local build work is replayable. Never retry a POST with an unknown outcome.
        private sealed class PublishJob
        {
            public string ProxyPath;
            public string ContainerId;
            public string Endpoint;
            public string Notes;
            public BuildTarget[] Targets;
            public string JobId;
            [JsonIgnore] public string Workspace => Path.Combine("Library", "Nebula", Guid.ParseExact(JobId, "N").ToString("N"));
            public bool StartedPosting;
            public string ReleaseId;

            public string Archive(BuildTarget target) => Path.Combine(Workspace, target + ".zip");
        }

        private void Publish()
        {
            if (_isPerformingBuild || _selectedProxyIndex < 0) return;
            var proxy = _proxies[_selectedProxyIndex];
            var settings = AssetDatabase.FindAssets("t:NebulaSettings")
                .Select(guid => AssetDatabase.LoadAssetAtPath<NebulaSettings>(AssetDatabase.GUIDToAssetPath(guid)))
                .FirstOrDefault();
            if (!settings || !Uri.TryCreate(settings.Endpoint, UriKind.Absolute, out var endpoint) ||
                (endpoint.Scheme != Uri.UriSchemeHttps && endpoint.Scheme != Uri.UriSchemeHttp))
            {
                UpdateStatus("Configure an HTTP or HTTPS endpoint in Nebula Settings.");
                return;
            }
            var targets = new List<BuildTarget>();
            if (_buildForWeb) targets.Add(BuildTarget.WebGL);
            if (_buildForAndroid) targets.Add(BuildTarget.Android);
            if (_buildForIOS) targets.Add(BuildTarget.iOS);
            if (_buildForVisionOS) targets.Add(BuildTarget.VisionOS);
            if (targets.Count == 0) return;
            _buildStatusMessage = "";
            ContinuePublish(new PublishJob
            {
                ProxyPath = AssetDatabase.GetAssetPath(proxy),
                ContainerId = proxy.Id,
                Endpoint = settings.Endpoint,
                Notes = _releaseNotes,
                Targets = targets.ToArray(),
                JobId = Guid.NewGuid().ToString("N")
            });
        }

        private async void ContinuePublish(PublishJob job)
        {
            _isPerformingBuild = true;
            rootVisualElement.Q("publish").SetEnabled(false);
            // Closing and reopening a window in the same domain must never replay a live job.
            void SaveForReload() => SessionState.SetString(PendingKey, JsonConvert.SerializeObject(job));
            AssemblyReloadEvents.beforeAssemblyReload += SaveForReload;
            try
            {
                if (job.StartedPosting)
                {
                    UpdateStatus($"Publish interrupted. Check container {job.ContainerId} and release {job.ReleaseId} before retrying.");
                    return;
                }
                var proxy = AssetDatabase.LoadAssetAtPath<AssetProxy>(job.ProxyPath);
                if (!proxy || proxy.Id != job.ContainerId || !PackageLayout.IsBundleName(job.ContainerId))
                    throw new InvalidOperationException("Check the selected proxy and container ID.");
                if (string.IsNullOrWhiteSpace(_authToken))
                    throw new InvalidOperationException("Configure a management token.");
                var client = new ManagementWebService(job.Endpoint, _authToken);
                UpdateStatus($"Checking container {job.ContainerId}");
                var container = await client.GetContainer(job.ContainerId);
                if (!container.IsSuccess)
                {
                    UpdateStatus($"Cannot access the container: {container.ErrorMessage}");
                    return;
                }

                foreach (var target in job.Targets)
                {
                    if (File.Exists(job.Archive(target))) continue;
                    UpdateStatus($"Building {target}");
                    NebulaPackageBuilder.Build(proxy, target, job.Archive(target));
                }

                // Yield to Unity after building so a pending domain reload can recover the staged zips.
                await Task.Yield();
                job.StartedPosting = true;
                var release = await client.AddRelease(job.ContainerId, new UploadReleaseDto { Notes = job.Notes });
                if (!release.IsSuccess || string.IsNullOrEmpty(release.Content?.Id))
                {
                    UpdateStatus($"Cannot create release: {release.ErrorMessage ?? "missing release ID"}");
                    return;
                }

                job.ReleaseId = release.Content.Id;
                UpdateStatus($"Created release {job.ReleaseId}");
                foreach (var target in job.Targets)
                {
                    UpdateStatus($"Uploading {target}");
                    var uploaded = await client.AppendPackage(job.ContainerId, job.ReleaseId, new UploadPackageDto
                    {
                        FileMain = await File.ReadAllBytesAsync(job.Archive(target)),
                        PackagePlatform = NebulaPackageBuilder.GetPlatform(target).ToString()
                    });
                    if (!uploaded.IsSuccess)
                    {
                        UpdateStatus($"Upload failed for {target}: {uploaded.ErrorMessage}. Check release {job.ReleaseId}.");
                        return;
                    }
                    UpdateStatus($"Uploaded {target}");
                }
                UpdateStatus($"Completed release {job.ReleaseId}");
            }
            catch (Exception error)
            {
                UpdateStatus($"Publishing stopped: {error.Message}");
                Debug.LogException(error);
            }
            finally
            {
                AssemblyReloadEvents.beforeAssemblyReload -= SaveForReload;
                _isPerformingBuild = false;
                if (this)
                {
                    rootVisualElement.Q("publish")?.SetEnabled(true);
                    if (rootVisualElement.Q("build") != null) UpdateSelection();
                }
                try
                {
                    if (Directory.Exists(job.Workspace)) Directory.Delete(job.Workspace, true);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    UpdateStatus($"Could not remove temporary packages: {e.Message}");
                }
            }
        }
    }
}
#endif
