#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;
using Nebula.Editor.API;
using Nebula.Editor.API.Dtos.Requests;
using Nebula.Shared;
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
        private bool _buildForVisionOS;
        private string _releaseNotes = "";
        
        // Status window
        private string _buildStatusMessage = "";
        private Label _activity;
        private bool _isPerformingBuild;
        
        // Auth token 
        private string _authToken = "";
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
            BindTarget("ios", _buildForIOS, value => _buildForIOS = value);
            BindTarget("vision", _buildForVisionOS, value => _buildForVisionOS = value);
            root.Q<Button>("build").clicked += Publish;
            RefreshView();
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
                (_buildForWeb || _buildForIOS || _buildForVisionOS));
        }

        private async void Publish()
        {
            if (_isPerformingBuild) return;
            var form = rootVisualElement.Q("publish");
            form.SetEnabled(false);
            try
            {
                await StartBuildProcessForProxy(_proxies[_selectedProxyIndex]);
            }
            catch (Exception error)
            {
                UpdateStatus(error.Message);
                Debug.LogException(error);
            }
            finally
            {
                _isPerformingBuild = false;
                form.SetEnabled(true);
            }
        }

        private async Task StartBuildProcessForProxy(AssetProxy proxy)
        {
            _isPerformingBuild = true;
            UpdateStatus($"Creating new release for '{proxy.InternalName} {proxy.Id}'");
            if (string.IsNullOrWhiteSpace(proxy.Id))
            {
                UpdateStatus($"Error - The asset container proxy '{proxy.InternalName}' has no Id assigned.");
                _isPerformingBuild = false;
                return;
            }
            
            UpdateStatus($"Creating a new release for container '{proxy.InternalName} {proxy.Id}'.");
            // Create release on this container
            var appSettings = GetSettings();
            var client = new ManagementWebService(appSettings.Endpoint, _authToken);
            var assetContainer = await client.GetContainer(proxy.Id);
            if (!assetContainer.IsSuccess)
            {
                UpdateStatus($"Error - Could not find asset container for id {proxy.Id}.\nError: {assetContainer.ErrorMessage}");
                _isPerformingBuild = false;
                return;
            }
            var releaseRequest = await client.AddRelease(proxy.Id, new UploadReleaseDto { Notes = _releaseNotes });
            var targetReleaseId = releaseRequest.Content.Id;
            UpdateStatus($"Created new release with Id {targetReleaseId}");
            
            // Assign bundle name to assets
            var proxyPath = AssetDatabase.GetAssetPath(proxy);
            var folderPath = Path.GetDirectoryName(proxyPath);
                
            var folderImporter = AssetImporter.GetAtPath(folderPath);
            folderImporter.assetBundleName = proxy.Id;
            folderImporter.SaveAndReimport();
            AssetDatabase.Refresh();
            
            // Perform build
            if (_buildForWeb)
            {
                var zipPath = CreateBuild(proxy, BuildTarget.WebGL);
                await UploadBuild(client, proxy, targetReleaseId, zipPath, BuildTarget.WebGL);
            }
            if (_buildForIOS)
            {
                var zipPath = CreateBuild(proxy, BuildTarget.iOS);
                await UploadBuild(client, proxy, targetReleaseId, zipPath, BuildTarget.iOS);
            }
            if (_buildForVisionOS)
            {
                var zipPath = CreateBuild(proxy, BuildTarget.VisionOS);
                await UploadBuild(client, proxy, targetReleaseId, zipPath, BuildTarget.VisionOS);
            }
            
            UpdateStatus($"Upload completed for '{proxy.InternalName} {proxy.Id}'.");
            
            // Clean up temp resources
            AssetDatabase.RemoveAssetBundleName(proxy.Id, true);
            var buildPath = Path.Combine(Application.dataPath.Replace("Assets", string.Empty), "AssetBuildTemp");
            if (Directory.Exists(buildPath))
            {
                Directory.Delete(buildPath, true);
            }
            _isPerformingBuild = false;
        }

        private async Task UploadBuild(ManagementWebService client, AssetProxy proxy, string targetReleaseId, string pathToZip, BuildTarget buildTarget)
        {
            UpdateStatus($"Uploading asset build for {buildTarget} to release slot {targetReleaseId}");
            var uploadResponse = await client.AppendPackage(proxy.Id, targetReleaseId, new UploadPackageDto
            {
                FileMain = await File.ReadAllBytesAsync(pathToZip),
                PackagePlatform = NeutralTargetPlatform(buildTarget)
            });
            UpdateStatus(uploadResponse.IsSuccess
                ? $"Uploaded assets for {buildTarget} successfully."
                : $"Failed to upload assets for {buildTarget}, reason:\n{uploadResponse.ErrorMessage}");
        }

        private string CreateBuild(AssetProxy proxy, BuildTarget buildTarget)
        {
            UpdateStatus($"Performing asset build for {buildTarget}");
            // Prepare empty build folder
            var buildPath = Path.Combine(Application.dataPath.Replace("Assets", string.Empty), "AssetBuildTemp");
            if (Directory.Exists(buildPath))
            {
                Directory.Delete(buildPath, true);
            }
            Directory.CreateDirectory(buildPath);
            
            // Collect dependencies from the proxy
            var assetBundleBuilds = new List<AssetBundleBuild>();
            
            // Main bundle
            assetBundleBuilds.Add(new AssetBundleBuild
            {
                assetBundleName = proxy.Id,
                assetNames = AssetDatabase.GetAssetPathsFromAssetBundle(proxy.Id)
                    .Where(path => !path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                    .ToArray()
            });
            
            // Dependencies
            if (proxy.Dependencies.Count > 0)
            {
                foreach (var dependency in proxy.Dependencies)
                {
                    // Only add if the dependency exists as an asset bundle
                    var dependencyAssetPaths = AssetDatabase.GetAssetPathsFromAssetBundle(dependency)
                        .Where(path => !path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                        .ToArray();
                    if (dependencyAssetPaths != null && dependencyAssetPaths.Length > 0)
                    {
                        assetBundleBuilds.Add(new AssetBundleBuild
                        {
                            assetBundleName = dependency,
                            assetNames = dependencyAssetPaths
                        });
                        UpdateStatus($"Added dependency: {dependency}");
                    }
                    else
                    {
                        UpdateStatus($"Warning: Dependency '{dependency}' not found as an asset bundle.");
                    }
                }
            }
            
            // Perform build
            var bundleManifest = BuildPipeline.BuildAssetBundles(buildPath, assetBundleBuilds.ToArray(), BuildAssetBundleOptions.None, buildTarget);
            var containingBundles = bundleManifest.GetAllAssetBundles();
            
            // Get all required files and zip together
            var filesToZip = new List<string>();
            foreach (var buildFile in Directory.GetFiles(buildPath))
            {
                var fileNameWithoutExtension = Path.GetFileNameWithoutExtension(buildFile);
                if (containingBundles.Any(bundleName => bundleName == fileNameWithoutExtension))
                {
                    filesToZip.Add(buildFile);
                    Debug.Log(buildFile);
                }
            }
            
            // Create content.txt with dependencies
            if (proxy.Dependencies.Count > 0)
            {
                var contentFilePath = Path.Combine(buildPath, "content.txt");
                var dependencies = proxy.Dependencies != null ? string.Join(",", proxy.Dependencies) : "";
                File.WriteAllText(contentFilePath, dependencies);
                filesToZip.Add(contentFilePath);
                UpdateStatus("Added content.txt with dependencies list");
            }
            
            var zipPath = Path.Combine(buildPath, $"Assets.zip");
            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                foreach (var file in filesToZip)
                {
                    var fileName = Path.GetFileName(file);
                    zip.CreateEntryFromFile(file, fileName);
                }
            }
            
            UpdateStatus($"Build completed for {buildTarget} and zip stored at {zipPath}");
            return zipPath;
        }
        
        private static List<AssetProxy> GetProxies()
        {
            var proxies = new List<AssetProxy>();
            var assets = AssetDatabase.FindAssets($"t:{typeof(AssetProxy)}");
            foreach (var asset in assets)
            {
                var proxy = AssetDatabase.LoadAssetAtPath<AssetProxy>(AssetDatabase.GUIDToAssetPath(asset));
                proxies.Add(proxy);
            }

            return proxies;
        }
        
        private static NebulaSettings GetSettings()
        {
            var assets = AssetDatabase.FindAssets($"t:{typeof(NebulaSettings)}");
            if (!assets.Any())
            {
                return null;
            }

            return AssetDatabase.LoadAssetAtPath<NebulaSettings>(AssetDatabase.GUIDToAssetPath(assets[0]));
        }

        private static string NeutralTargetPlatform(BuildTarget target)
        {
            switch (target)
            {
                case BuildTarget.iOS:
                    return RuntimePlatform.IPhonePlayer.ToString();
                case BuildTarget.Android:
                    return RuntimePlatform.Android.ToString();
                case BuildTarget.WebGL:
                    return RuntimePlatform.WebGLPlayer.ToString();
                case BuildTarget.VisionOS:
                    return RuntimePlatform.VisionOS.ToString();
                default:
                    throw new ArgumentOutOfRangeException(nameof(target), target, "unsupported target");
            }
        }
    }
}
#endif