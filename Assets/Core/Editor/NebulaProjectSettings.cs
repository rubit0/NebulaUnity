using System;
using System.Linq;
using Nebula.Runtime;
using Nebula.Shared;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;

namespace Nebula.Editor
{
    [FilePath("ProjectSettings/Nebula.asset", FilePathAttribute.Location.ProjectFolder)]
    internal sealed class NebulaProjectSettings : ScriptableSingleton<NebulaProjectSettings>
    {
        internal bool CanRestoreStaging => restoreStaging;
        internal bool CanRevealBuild => revealBuild;
        internal NebulaSettings Default => string.IsNullOrEmpty(settingsGuid) ? null :
            AssetDatabase.LoadAssetAtPath<NebulaSettings>(AssetDatabase.GUIDToAssetPath(settingsGuid));
        private static NebulaWorkspace Workspace => Resources.FindObjectsOfTypeAll<NebulaWorkspace>().FirstOrDefault();

        [SerializeField] private string settingsGuid;

        [SerializeField] private string publishingUrl;

        [SerializeField] private bool restoreStaging = true;

        [SerializeField] private bool revealBuild;
        private const string SettingsPath = "Project/Nebula";

        internal string EndpointFor(NebulaSettings settings) => string.IsNullOrWhiteSpace(publishingUrl)
            ? (settings ? settings.Endpoint : null) : publishingUrl.Trim();

        [SettingsProvider]
        internal static SettingsProvider Provider() => new SettingsProvider(SettingsPath, SettingsScope.Project)
        {
            keywords = new[] { "Nebula", "publishing", "cache", "account", "staging" },
            activateHandler = (_, root) => instance.Draw(root)
        };

        [MenuItem("Nebula/Project Settings", priority = 100)]
        private static void Open() => SettingsService.OpenProjectSettings(SettingsPath);

        private void Draw(VisualElement root)
        {
            var panel = new ScrollView();
            root.Add(panel);
            panel.style.paddingLeft = panel.style.paddingRight = 12;
            void Heading(string text)
            {
                var label = new Label(text);
                label.style.unityFontStyleAndWeight = FontStyle.Bold;
                label.style.marginTop = 12;
                panel.Add(label);
            }
            var status = new Label { enableRichText = false };
            status.style.whiteSpace = WhiteSpace.Normal;
            void SaveChanges()
            {
                Save(true);
                status.text = "";
                Workspace?.ApplyDefaults(Default);
            }

            Heading("Publishing");
            var asset = new ObjectField("Default runtime settings")
            { objectType = typeof(NebulaSettings), allowSceneObjects = false, value = Default };
            asset.RegisterValueChangedCallback(e =>
            {
                settingsGuid = e.newValue ? AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(e.newValue)) : "";
                SaveChanges();
            });
            panel.Add(asset);
            panel.Add(new Button(() =>
            {
                var path = EditorUtility.SaveFilePanelInProject("Create Nebula Settings", "Nebula Settings", "asset", "");
                if (string.IsNullOrEmpty(path) || AssetDatabase.LoadMainAssetAtPath(path))
                {
                    return;
                }
                var settings = CreateInstance<NebulaSettings>();
                AssetDatabase.CreateAsset(settings, path);
                asset.value = settings;
                Selection.activeObject = settings;
            })
            { text = "Create runtime settings" });
            var endpoint = new TextField("Publishing URL override") { isDelayed = true, value = publishingUrl ?? "" };
            endpoint.RegisterValueChangedCallback(e =>
            {
                try
                {
                    if (!string.IsNullOrWhiteSpace(e.newValue))
                    {
                        NebulaApi.NormalizeEndpoint(e.newValue.Trim());
                    }
                    publishingUrl = e.newValue.Trim();
                    SaveChanges();
                }
                catch (ArgumentException ex)
                {
                    endpoint.SetValueWithoutNotify(publishingUrl ?? "");
                    status.text = ex.Message;
                }
            });
            panel.Add(endpoint);
            panel.Add(new HelpBox("Leave blank to publish to the runtime server. Browser sign-in uses the Content Workspace session.", HelpBoxMessageType.Info));
            var account = new Label { enableRichText = false };
            panel.Add(account);
            var login = new Button(NebulaWorkspace.ToggleAccount);
            panel.Add(login);
            panel.schedule.Execute(() =>
            {
                var workspace = Workspace;
                var user = workspace?.SignedInAs;
                account.text = user == null ? "Signed out" : "Signed in as " + user;
                login.text = user == null ? "Sign in via browser" : "Sign out";
                login.SetEnabled(workspace?.IsBusy != true && !string.IsNullOrWhiteSpace(EndpointFor(Default)));
            }).Every(1000);
            var check = new Button { text = "Test publishing connection" };
            check.clicked += async () =>
            {
                check.SetEnabled(false);
                status.text = "Connecting…";
                try
                {
                    await NebulaApi.CheckConnectionAsync(EndpointFor(Default));
                    status.text = "Connected to Nebula.";
                }
                catch (Exception ex)
                {
                    status.text = ex.Message;
                }
                finally
                {
                    check.SetEnabled(true);
                }
            };
            panel.Add(check);
            Heading("Build and staging");
            var restore = new Toggle("Restore previous staging") { value = restoreStaging };
            restore.RegisterValueChangedCallback(e =>
            {
                restoreStaging = e.newValue;
                Save(true);
            });
            panel.Add(restore);
            var reveal = new Toggle("Reveal build output") { value = revealBuild };
            reveal.RegisterValueChangedCallback(e =>
            {
                revealBuild = e.newValue;
                Save(true);
            });
            panel.Add(reveal);
            panel.Add(new Button(NebulaWorkspace.Open) { text = "Open Content Workspace" });

            Heading("Editor cache");
            panel.Add(new HelpBox("Uses the default public App key and active build target. Pinned and active files are preserved.", HelpBoxMessageType.Info));
            var inspect = new Button { text = "Check cache usage" };
            var trim = new Button { text = "Remove unpinned downloads" };
            async void Cache(bool remove)
            {
                inspect.SetEnabled(false);
                trim.SetEnabled(false);
                try
                {
                    using var client = NebulaClient.Create(Default);
                    await client.InitializeAsync();
                    if (remove)
                    {
                        await client.TrimAsync(true);
                    }
                    status.text = $"Cached {EditorUtility.FormatBytes(client.CachedBytes)} of {EditorUtility.FormatBytes(client.CacheBudgetBytes)}.";
                }
                catch (Exception ex)
                {
                    status.text = ex.Message;
                }
                finally
                {
                    inspect.SetEnabled(true);
                    trim.SetEnabled(true);
                }
            }
            inspect.clicked += () => Cache(false);
            trim.clicked += () => Cache(true);
            panel.Add(inspect);
            panel.Add(trim);
            panel.Add(status);
        }
    }
}
