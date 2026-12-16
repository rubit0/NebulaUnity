using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nebula.Shared;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;
using Object = UnityEngine.Object;

namespace Nebula.Editor
{
    /// <summary>Editor window for authoring, staging and publishing content.</summary>
    public sealed partial class NebulaWorkspace : EditorWindow
    {
        private NebulaPublication.Item Current => publication && selected >= 0 && selected < publication.Items.Count
            ? publication.Items[selected] : null;
        private string PublishingUrl => NebulaProjectSettings.instance.EndpointFor(project);
        internal string SignedInAs => signedEndpoint == PublishingUrl ? identity?.SubjectId : null;
        internal bool IsBusy => pending != null;

        private const string LayoutGuid = "bbb2c875f25f840e5895ae3be1f74db1";

        [SerializeField] private NebulaPublication publication;

        [SerializeField] private NebulaSettings project;

        [NonSerialized] private NebulaApi api;

        [NonSerialized] private IdentityView identity;

        [NonSerialized] private CancellationTokenSource pending;
        private readonly List<int> visible = new List<int>();
        private ListView list;
        private int selected = -1;
        private bool isReview;

        /// <summary>Builds the workspace visual tree when Unity creates or reloads the window.</summary>
        public void CreateGUI()
        {
            rootVisualElement.Clear();
            var layout = AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(AssetDatabase.GUIDToAssetPath(LayoutGuid));
            if (!layout)
            {
                throw new InvalidOperationException("Reimport the Nebula workspace UXML.");
            }
            layout.CloneTree(rootVisualElement);
            var projectField = Q<ObjectField>("project");
            projectField.objectType = typeof(NebulaSettings);
            projectField.allowSceneObjects = false;
            if (!project)
            {
                project = NebulaProjectSettings.instance.Default;
            }
            if (!project)
            {
                var settings = AssetDatabase.FindAssets("t:NebulaSettings", new[] { "Assets" });
                if (settings.Length == 1)
                {
                    project = AssetDatabase.LoadAssetAtPath<NebulaSettings>(AssetDatabase.GUIDToAssetPath(settings[0]));
                }
            }
            projectField.SetValueWithoutNotify(project);
            projectField.RegisterValueChangedCallback(e =>
            {
                Logout();
                project = e.newValue as NebulaSettings;
                LoadStaging();
                UpdateState();
            });
            Q<Button>("account").clicked += () =>
            {
                if (api == null)
                {
                    Run(Login);
                }
                else
                {
                    Logout();
                    UpdateState();
                }
            };
            Q<Button>("cancel").clicked += () => pending?.Cancel();
            var publicationField = Q<ObjectField>("publication");
            publicationField.objectType = typeof(NebulaPublication);
            publicationField.allowSceneObjects = false;
            publicationField.RegisterValueChangedCallback(e => SetPublication(e.newValue as NebulaPublication));
            Q<Button>("create").clicked += () =>
            {
                var path = EditorUtility.SaveFilePanelInProject("New publication", "Publication", "asset", "Save the publication under Assets.");
                if (string.IsNullOrEmpty(path))
                {
                    return;
                }
                if (AssetDatabase.LoadMainAssetAtPath(path))
                {
                    Status("Choose a new asset path.", true);
                    return;
                }
                var item = CreateInstance<NebulaPublication>();
                AssetDatabase.CreateAsset(item, path);
                SetPublication(item);
            };
            Q<Button>("assetsTab").clicked += () => SetTab(false);
            Q<Button>("reviewTab").clicked += () => SetTab(true);
            Q<Button>("validate").clicked += () => ValidateContent(true);
            Q<Button>("save").clicked += () =>
            {
                AssetDatabase.SaveAssetIfDirty(publication);
                Status("Saved " + publication.name);
            };
            var container = Q<TextField>("container");
            container.isDelayed = true;
            container.RegisterValueChangedCallback(e => SetContainer(e.newValue.Trim()));
            Q<Button>("browse").clicked += () => Run(Browse);
            Q<Button>("add").clicked += () => Add(Selection.objects);
            Q<Button>("remove").clicked += () => Remove(selected);
            Q<Button>("select").clicked += () => Reveal(Current?.Source);
            Q<Button>("suggest").clicked += Suggestions;
            var drop = Q<VisualElement>("drop");
            drop.RegisterCallback<DragUpdatedEvent>(e =>
            {
                if (!publication || pending != null)
                {
                    return;
                }
                DragAndDrop.visualMode = DragAndDropVisualMode.Copy;
                drop.AddToClassList("dragging");
                e.StopPropagation();
            });
            drop.RegisterCallback<DragLeaveEvent>(_ => drop.RemoveFromClassList("dragging"));
            drop.RegisterCallback<DragPerformEvent>(e =>
            {
                if (!publication || pending != null)
                {
                    return;
                }
                DragAndDrop.AcceptDrag();
                drop.RemoveFromClassList("dragging");
                Add(DragAndDrop.objectReferences);
                e.StopPropagation();
            });
            list = Q<ListView>("list");
            list.fixedItemHeight = 46;
            list.selectionType = SelectionType.Single;
            list.makeItem = MakeRow;
            list.bindItem = BindRow;
            list.itemsSource = visible;
            list.selectionChanged += rows =>
            {
                var index = rows.Cast<int>().DefaultIfEmpty(-1).First();
                if (index >= 0)
                {
                    selected = index;
                    Inspect();
                }
            };
            Q<ToolbarSearchField>("search").RegisterValueChangedCallback(_ => RefreshRows());
            Q<DropdownField>("filter").RegisterValueChangedCallback(_ => RefreshRows());
            var source = Q<ObjectField>("source");
            source.allowSceneObjects = false;
            source.objectType = typeof(Object);
            source.RegisterValueChangedCallback(e =>
            {
                try
                {
                    NebulaPublication.CheckSource(e.newValue);
                    Edit(row => row.Source = e.newValue);
                }
                catch (Exception ex)
                {
                    Status(ex.Message, true);
                }
                Inspect();
            });
            Bind("address", (row, value) => row.Address = value.Trim());
            Bind("key", (row, value) => row.Key = value);
            Bind("kind", (row, value) => row.Kind = value.Trim());
            Bind("tags", (row, value) => row.Tags = value.Split(',').Select(t => t.Trim()).Where(t => t != "").ToArray());
            Bind("meta", (row, value) => row.Metadata = value);
            BindReview();
            if (!publication && Selection.activeObject is NebulaPublication chosen)
            {
                publication = chosen;
            }
            SetPublication(publication);
            SetTab(isReview);
            Undo.undoRedoPerformed -= RefreshContent;
            Undo.undoRedoPerformed += RefreshContent;
        }

        private void OnDisable()
        {
            Undo.undoRedoPerformed -= RefreshContent;
            pending?.Cancel();
            pending = null;
            api = null;
            identity = null;
        }

        /// <summary>Opens the workspace and follows the selected publication when idle.</summary>
        [MenuItem("Nebula/Content Workspace")]
        public static void Open()
        {
            var window = GetWindow<NebulaWorkspace>();
            window.titleContent = new GUIContent("Nebula Content");
            window.minSize = new Vector2(840, 540);
            window.Show();
            if (window.pending == null && Selection.activeObject is NebulaPublication asset && window.list != null)
            {
                window.SetPublication(asset);
                window.SetTab(false);
            }
        }

        internal void ApplyDefaults(NebulaSettings settings)
        {
            if (IsBusy || Q<ObjectField>("project") == null)
            {
                return;
            }
            if (settings)
            {
                project = settings;
            }
            Q<ObjectField>("project").SetValueWithoutNotify(project);
            LoadStaging();
            UpdateState();
        }

        internal static void ToggleAccount()
        {
            Open();
            var window = GetWindow<NebulaWorkspace>();
            if (window.IsBusy)
            {
                return;
            }
            window.ApplyDefaults(NebulaProjectSettings.instance.Default);
            if (window.api == null)
            {
                window.Run(window.Login);
            }
            else
            {
                window.Logout();
                window.UpdateState();
            }
        }

        internal static string UsageExample(NebulaPublication.Item entry)
        {
            if (!entry.Source || !ContentEntry.IsAddress(entry.Address))
            {
                return null;
            }
            return entry.Source is GameObject
                ? $"await using var instance = await client.InstantiateAsync(\"{entry.Address}\");"
                : $"await using var asset = await client.LoadAsync<UnityEngine.Object>(\"{entry.Address}\");";
        }

        private T Q<T>(string id) where T : VisualElement => rootVisualElement.Q<T>(id);

        private void ShowElement(string id, bool show) =>
            Q<VisualElement>(id).style.display = show ? DisplayStyle.Flex : DisplayStyle.None;

        private void Enable(string id, bool enabled) => Q<VisualElement>(id).SetEnabled(enabled);

        private void SetPublication(NebulaPublication asset)
        {
            publication = asset;
            Q<ObjectField>("publication").SetValueWithoutNotify(asset);
            ClearFilters();
            selected = asset && asset.Items.Count > 0 ? 0 : -1;
            LoadStaging();
            RefreshContent();
            Status(!asset ? "For publishing, select a Nebula Settings asset with the HTTPS endpoint of your project."
                : "Editing " + asset.name + ". Save your changes before staging.");
        }

        private void SetContainer(string id)
        {
            if (!publication || id == publication.ContainerId)
            {
                return;
            }
            Undo.RecordObject(publication, "Set Nebula container");
            publication.ContainerId = id;
            EditorUtility.SetDirty(publication);
            LoadStaging();
            RefreshContent();
        }

        private void SetTab(bool showReview)
        {
            isReview = showReview;
            ShowElement("review", isReview);
            ShowElement("assets", !isReview);
            Q<Button>("assetsTab").EnableInClassList("current", !isReview);
            Q<Button>("reviewTab").EnableInClassList("current", isReview);
            if (isReview)
            {
                ReviewStaging();
            }
            UpdateState();
        }

        private void RefreshContent()
        {
            Q<TextField>("container").SetValueWithoutNotify(publication ? publication.ContainerId : "");
            RefreshRows();
            Inspect();
            ValidateContent(false);
            if (isReview)
            {
                ReviewStaging();
            }
            UpdateState();
        }

        private void Bind(string name, Action<NebulaPublication.Item, string> change)
        {
            var field = Q<TextField>(name);
            field.isDelayed = true;
            field.RegisterValueChangedCallback(e => Edit(row => change(row, e.newValue)));
        }

        private void Edit(Action<NebulaPublication.Item> change)
        {
            if (Current == null)
            {
                return;
            }
            Undo.RecordObject(publication, "Edit Nebula entry");
            change(Current);
            EditorUtility.SetDirty(publication);
            RefreshRows();
            ValidateContent(false);
        }

        private void Add(Object[] sources)
        {
            if (!publication)
            {
                return;
            }
            Undo.RecordObject(publication, "Add Nebula entries");
            var count = 0;
            string error = null;
            foreach (var source in sources)
            {
                try
                {
                    if (publication.Items.Count >= 512)
                    {
                        error = "A publication supports 512 entries.";
                        break;
                    }
                    publication.Add(source);
                    selected = publication.Items.Count - 1;
                    count++;
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                }
            }
            if (count > 0)
            {
                EditorUtility.SetDirty(publication);
            }
            ClearFilters();
            RefreshContent();
            Status($"Added {count} of {sources.Length}. {error}", error != null);
        }

        private void Remove(int index)
        {
            if (!publication || index < 0 || index >= publication.Items.Count)
            {
                return;
            }
            Undo.RecordObject(publication, "Remove Nebula entry");
            publication.Items.RemoveAt(index);
            EditorUtility.SetDirty(publication);
            selected = Math.Min(index, publication.Items.Count - 1);
            RefreshContent();
        }

        private static void Reveal(Object source)
        {
            if (!source)
            {
                return;
            }
            Selection.activeObject = source;
            EditorGUIUtility.PingObject(source);
        }

        private VisualElement MakeRow()
        {
            var row = new VisualElement();
            row.AddToClassList("item");
            var thumb = new Image();
            thumb.AddToClassList("thumb");
            row.Add(thumb);
            var details = new VisualElement();
            details.AddToClassList("grow");
            row.Add(details);
            foreach (var name in new[] { "title", "subtitle" })
            {
                var label = new Label { name = name, enableRichText = false };
                label.AddToClassList("trim");
                if (name == "subtitle")
                {
                    label.AddToClassList("muted");
                }
                details.Add(label);
            }
            row.AddManipulator(new ContextualMenuManipulator(menu =>
            {
                var index = (int)row.userData;
                var entry = publication.Items[index];
                menu.menu.AppendAction("Show in Project", _ => Reveal(entry.Source));
                menu.menu.AppendAction("Copy address", _ => EditorGUIUtility.systemCopyBuffer = entry.Address);
                var snippet = UsageExample(entry);
                menu.menu.AppendAction("Copy C# example", _ => EditorGUIUtility.systemCopyBuffer = snippet,
                    snippet == null ? DropdownMenuAction.Status.Disabled : DropdownMenuAction.Status.Normal);
                menu.menu.AppendAction("Remove from publication", _ => Remove(index));
            }));
            return row;
        }

        private void BindRow(VisualElement row, int i)
        {
            var index = visible[i];
            row.userData = index;
            var entry = publication.Items[index];
            row.Q<Label>("title").text = entry.Address;
            row.Q<Label>("subtitle").text = (entry.Source ? entry.Source.name : "Missing source") +
                (string.IsNullOrEmpty(entry.Kind) ? "" : "   ·   " + entry.Kind);
            row.Q<Image>().image = entry.Source ? AssetPreview.GetMiniThumbnail(entry.Source) : null;
        }

        private void ClearFilters()
        {
            Q<ToolbarSearchField>("search").SetValueWithoutNotify("");
            Q<DropdownField>("filter").SetValueWithoutNotify("All kinds");
        }

        private void RefreshRows()
        {
            var filter = Q<DropdownField>("filter");
            var previous = filter.value;
            var choices = new List<string> { "All kinds" };
            if (publication)
            {
                choices.AddRange(publication.Items.Select(r => r.Kind).Where(k => !string.IsNullOrEmpty(k)).Distinct().OrderBy(k => k));
            }
            filter.choices = choices;
            filter.SetValueWithoutNotify(choices.Contains(previous) ? previous : choices[0]);
            var query = Q<ToolbarSearchField>("search").value ?? "";
            visible.Clear();
            if (publication)
            {
                for (int i = 0; i < publication.Items.Count; i++)
                {
                    var r = publication.Items[i];
                    if (filter.value != choices[0] && r.Kind != filter.value)
                    {
                        continue;
                    }
                    var text = $"{r.Address} {r.Key} {r.Kind} {(r.Source ? r.Source.name : "")} {string.Join(" ", r.Tags ?? Array.Empty<string>())}";
                    if (text.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        visible.Add(i);
                    }
                }
            }
            if (!visible.Contains(selected))
            {
                selected = visible.Count == 0 ? -1 : visible[0];
                Inspect();
            }
            list.RefreshItems();
            list.SetSelectionWithoutNotify(visible.Contains(selected) ? new[] { visible.IndexOf(selected) } : Array.Empty<int>());
            Q<Label>("total").text = $"CONTENT   /   {visible.Count} OF {(publication ? publication.Items.Count : 0)}";
            Q<Label>("empty").text = !publication ? "Create your first publication" :
                publication.Items.Count == 0 ? "Add your first asset" : "No matching entries";
            Q<Label>("intro").text = !publication
                ? "Choose New above or open an existing publication. You can organize assets and validate locally before signing in."
                : publication.Items.Count == 0 ? "Drag a prefab or ScriptableObject from the Project window."
                : "Try another search or clear the kind filter.";
            ShowElement("list", visible.Count > 0);
            ShowElement("placeholder", visible.Count == 0);
        }

        private void Inspect()
        {
            var item = Current;
            ShowElement("guide", item == null);
            ShowElement("inspector", item != null);
            Q<Label>("guide").text = !publication
                ? "1    Choose a publication.\n\n2    Add your assets and set their stable addresses.\n\n3    Select Build & release to review your targets. Promotion is a separate step."
                : "Select an entry to edit its public address, load key and optional metadata.";
            if (item == null)
            {
                return;
            }
            Q<ObjectField>("source").SetValueWithoutNotify(item.Source);
            Q<TextField>("address").SetValueWithoutNotify(item.Address);
            Q<TextField>("key").SetValueWithoutNotify(item.Key);
            Q<TextField>("kind").SetValueWithoutNotify(item.Kind);
            Q<TextField>("tags").SetValueWithoutNotify(string.Join(", ", item.Tags ?? Array.Empty<string>()));
            Q<TextField>("meta").SetValueWithoutNotify(item.Metadata);
            var image = Q<Image>("preview");
            image.image = null;
            var fingerprint = Q<Label>("fingerprint");
            fingerprint.text = "Assign a valid source.";
            if (!item.Source)
            {
                return;
            }
            try
            {
                var source = item.Source;
                fingerprint.text = "Dependencies   " + NebulaPublication.DependencyFingerprint(source);
                image.image = PublicationExtensions.All.Select(e => e.Preview(source)).FirstOrDefault(t => t);
                if (image.image)
                {
                    return;
                }
                image.image = AssetPreview.GetAssetPreview(source) ?? AssetPreview.GetMiniThumbnail(source);
                image.schedule.Execute(() =>
                {
                    if (source && Current?.Source == source && AssetPreview.GetAssetPreview(source) is Texture2D texture)
                    {
                        image.image = texture;
                    }
                }).StartingIn(350);
            }
            catch (Exception ex)
            {
                Status(ex.Message, true);
            }
        }

        private void Suggestions()
        {
            var source = Current?.Source;
            if (!source)
            {
                return;
            }
            var names = publication.Items.Select(r => r.Kind).Concat(new[] { source.GetType().Name })
                .Concat(PublicationExtensions.All.SelectMany(e => e.Kinds(source)))
                .Where(k => !string.IsNullOrWhiteSpace(k)).Distinct().OrderBy(k => k);
            var menu = new GenericDropdownMenu();
            foreach (var kind in names)
            {
                menu.AddItem(kind, false, () => Q<TextField>("kind").value = kind);
            }
            var button = Q<Button>("suggest");
            menu.DropDown(button.worldBound, button, DropdownMenuSizeMode.Content);
        }

        private bool ValidateContent(bool report)
        {
            var issues = Q<ScrollView>("issues");
            issues.Clear();
            if (!publication)
            {
                ShowElement("issues", false);
                return false;
            }
            var errors = publication.Validate();
            foreach (var error in errors)
            {
                var label = error.Index < 0 ? error.Message : $"Entry {error.Index + 1}   ·   {error.Message}";
                var button = new Button(() =>
                {
                    SetTab(false);
                    if (error.Index < 0)
                    {
                        Q<TextField>("container").Focus();
                        return;
                    }
                    ClearFilters();
                    selected = error.Index;
                    RefreshRows();
                    list.ScrollToItem(selected);
                    Inspect();
                    Reveal(Current?.Source);
                })
                { text = label, tooltip = label, enableRichText = false };
                button.AddToClassList("issue");
                issues.Add(button);
            }
            ShowElement("issues", errors.Count > 0);
            if (report)
            {
                Status(errors.Count == 0 ? "Ready to build." : $"Resolve {errors.Count} issues before building.", errors.Count > 0);
            }
            return errors.Count == 0;
        }
    }
}
