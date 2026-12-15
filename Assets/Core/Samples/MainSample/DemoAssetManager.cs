using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Nebula.Runtime.V2;
using Nebula.Shared.V2;
using System.Threading;
using Nebula.Shared;
using UnityEngine;
using UnityEngine.UIElements;

namespace Nebula.Sample.Demo
{
    [RequireComponent(typeof(PanelRenderer))]
    public class DemoAssetManager : MonoBehaviour
    {
        [SerializeField] private NebulaSettings settings;

        private readonly List<ContentInfo> _entries = new();
        private NebulaClient _client;
        private NebulaInstance _preview;
        private CancellationToken _lifetime;
        private VisualElement _root;
        private ListView _list;
        private int _version = -1;
        private bool _busy;
        private bool _signedIn => _client != null;
        private string _message = "Use an App key or a user account.";

        private void Awake() => _lifetime = destroyCancellationToken;

        private async void OnDestroy()
        {
            _client?.Dispose();
            await ClosePreview();
        }

        private void OnEnable() => GetComponent<PanelRenderer>().RegisterUIReloadCallback(Bind);
        private void OnDisable() => GetComponent<PanelRenderer>().UnregisterUIReloadCallback(Bind);

        private void Bind(PanelRenderer panel, VisualElement root, int version)
        {
            if (_version == version && _root == root) return;
            _version = version;
            _root = root;
            var screen = root.Q("screen");
            screen.RegisterCallback<GeometryChangedEvent>(e =>
                screen.EnableInClassList("compact", e.newRect.height < 410 || e.newRect.width < 380));
            _list = root.Q<ListView>("entries");
            _list.makeItem = MakeRow;
            _list.bindItem = BindRow;
            _list.itemsSource = _entries;
            _list.selectionChanged += _ => UpdateAction();
            root.Q<Button>("public").clicked += () => Run("Opening…", () => Connect(true));
            root.Q<Button>("exit").clicked += () => Run("Closing…", SignOut);
            root.Q<Button>("sign-in").clicked += () => Run("Signing in…", () => Connect(false));
            root.Q<Button>("fetch").clicked += () => Run("Refreshing…", Refresh);
            root.Q<Button>("clear").clicked += () => Run("Clearing cache…", Clear);
            root.Q<Button>("action").clicked += () => Run("Working…", ApplySelection);
            Render();
        }

        private static VisualElement MakeRow()
        {
            var row = new VisualElement();
            row.AddToClassList("row");
            row.AddToClassList("entry");
            var name = new Label { enableRichText = false };
            name.AddToClassList("grow");
            name.AddToClassList("entry-name");
            row.Add(name);
            var state = new Label();
            state.AddToClassList("state");
            row.Add(state);
            return row;
        }

        private void BindRow(VisualElement row, int index)
        {
            var entry = _entries[index];
            ((Label)row[0]).text = entry.Address;
            ((Label)row[1]).text = entry.IsInstalled ? "Installed" : "Remote";
        }

        private async Task Connect(bool useApp)
        {
            if (!settings) throw new InvalidOperationException("Assign a Nebula Settings asset.");
            var profile = _root.Q<TextField>("profile").value.Trim();
            var secret = _root.Q<TextField>(useApp ? "app-key" : "password");
            var value = secret.value;
            var code = _root.Q<TextField>("code").value;
            secret.value = "";
            _root.Q<TextField>("code").value = "";
            if (useApp && !value.StartsWith("app_", StringComparison.Ordinal))
                throw new ArgumentException("Enter a public App key.");
            var api = useApp ? new NebulaApi(settings.Endpoint, value.Trim()) :
                await NebulaApi.LoginAsync(settings.Endpoint, _root.Q<TextField>("email").value.Trim(),
                    value, string.IsNullOrWhiteSpace(code) ? null : code.Trim(), _lifetime);
            _lifetime.ThrowIfCancellationRequested();
            _client = new NebulaClient(api, profile);
            try
            {
                await _client.InitializeAsync(_lifetime);
                Populate();
                await Refresh();
            }
            catch
            {
                if (_entries.Count == 0) await SignOut();
                throw;
            }
        }

        private async Task Refresh()
        {
            await _client.RefreshAsync(_lifetime);
            Populate();
        }

        private void Populate()
        {
            _entries.Clear();
            _entries.AddRange(_client.Find());
            _list.ClearSelection();
            _list.Rebuild();
            _message = _entries.Count == 0 ? "No compatible Production content." : "Select an address to install or preview.";
        }

        private async Task ApplySelection()
        {
            if (_list.selectedItem is not ContentInfo entry) return;
            await ClosePreview();
            var preview = await entry.InstantiateAsync(ct: _lifetime);
            if (_lifetime.IsCancellationRequested) await preview.DisposeAsync();
            else
            {
                _preview = preview;
                _list.RefreshItems();
            }
            _message = "Previewing " + entry.Address;
        }

        private async Task ClosePreview()
        {
            var preview = _preview;
            _preview = null;
            if (preview != null) await preview.DisposeAsync();
        }

        private async Task Clear()
        {
            await ClosePreview();
            var freed = await _client.TrimAsync(true, _lifetime);
            _list.RefreshItems();
            _message = $"Freed {freed / 1048576d:F1} MiB of unpinned content.";
        }

        private async Task SignOut()
        {
            await ClosePreview();
            _client?.Dispose();
            _client = null;
            _entries.Clear();
            _list.ClearSelection();
            _list.Rebuild();
            _message = "Signed out.";
        }

        private async void Run(string status, Func<Task> operation)
        {
            if (_busy) return;
            _busy = true;
            _message = status;
            Render();
            try
            {
                _message = "";
                await operation();
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
            catch (NebulaException error) when (error.Status == 401 || error.Status == 403)
            {
                await SignOut();
                _message = "Access denied. Check your credentials.";
            }
            catch (InvalidCastException) { _message = "This sample previews GameObject prefabs only."; }
            catch (Exception error) { _message = error.Message; }
            finally
            {
                _busy = false;
                if (this) Render();
            }
        }

        private void Render()
        {
            if (_root == null) return;
            _root.Q("card").EnableInClassList("signed-in", _signedIn);
            _root.Q("login").style.display = _signedIn ? DisplayStyle.None : DisplayStyle.Flex;
            _root.Q("library").style.display = _signedIn ? DisplayStyle.Flex : DisplayStyle.None;
            _root.Q("login").SetEnabled(!_busy);
            _root.Q("library").SetEnabled(!_busy);
            _root.Q<Label>("status").text = _message;
            UpdateAction();
        }

        private void UpdateAction()
        {
            var selected = _list.selectedItem as ContentInfo;
            var button = _root.Q<Button>("action");
            button.text = selected == null ? "Select content" : selected.IsInstalled ? "Preview" : "Download & preview";
            button.SetEnabled(selected != null && !_busy);
        }
    }
}
