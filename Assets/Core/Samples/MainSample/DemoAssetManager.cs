using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Nebula.Runtime;
using Nebula.Shared;
using System.Threading;
using UnityEngine;
using UnityEngine.UIElements;

namespace Nebula.Sample.Demo
{
    /// <summary>Connects the sample browser to a runtime client and owns the active preview.</summary>
    [RequireComponent(typeof(PanelRenderer))]
    public class DemoAssetManager : MonoBehaviour
    {
        private bool isSignedIn => _client != null;

        [SerializeField] private NebulaSettings settings;
        private readonly List<ContentInfo> _entries = new();
        private NebulaClient _client;
        private NebulaInstance _preview;
        private CancellationToken _lifetime;
        private VisualElement _root;
        private ListView _list;
        private int _version = -1;
        private bool _isBusy;
        private string _message = "Use an App key or a user account.";
        private PanelRenderer panelRenderer;

        private void Awake()
        {
            panelRenderer = GetComponent<PanelRenderer>();
            _lifetime = destroyCancellationToken;
        }

        private async void OnDestroy()
        {
            _client?.Dispose();
            await ClosePreview();
        }

        private void OnEnable() => panelRenderer.RegisterUIReloadCallback(Bind);

        private void OnDisable() => panelRenderer.UnregisterUIReloadCallback(Bind);

        private void Bind(PanelRenderer panel, VisualElement root, int version)
        {
            if (_version == version && _root == root)
            {
                return;
            }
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
            var key = root.Q<TextField>("app-key");
            if (settings)
            {
                key.SetValueWithoutNotify(settings.PublicAppKey ?? "");
            }
            key.RegisterValueChangedCallback(_ => ShowKeyHint(key.value));
            root.Q<Button>("paste-key").clicked += () =>
            {
                var pasted = GUIUtility.systemCopyBuffer?.Trim() ?? "";
                if (KeyProblem(pasted) == null)
                {
                    key.value = pasted;
                }
                else
                {
                    Report(KeyProblem(pasted));
                }
            };
            ShowKeyHint(key.value);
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

        private static string KeyProblem(string key)
        {
            if (string.IsNullOrEmpty(key))
            {
                return "Paste the App key shown when you issued it. It starts with app_.";
            }
            if (Guid.TryParse(key, out _))
            {
                return "This is a credential ID. Copy the full App key shown at issuance.";
            }
            if (key.StartsWith("pub_") || key.StartsWith("int_"))
            {
                return "Use an App key. Keep server credentials out of the player.";
            }
            if (!key.StartsWith("app_", StringComparison.Ordinal))
            {
                return "Expected a key starting with app_. Copy only the key, without quotes or Bearer.";
            }
            if (key.Length != 68 || !key.Skip(4).All(Uri.IsHexDigit))
            {
                return $"Expected app_ followed by 64 hexadecimal characters. Received {key.Length} characters in total.";
            }
            return null;
        }

        private void ShowKeyHint(string value)
        {
            var problem = KeyProblem(value?.Trim());
            var hint = _root.Q<Label>("key-help");
            hint.text = problem ?? "App key format looks correct.";
            hint.EnableInClassList("invalid", problem != null && !string.IsNullOrEmpty(value));
            if (!_isBusy)
            {
                _root.Q<Label>("status").text = "";
                _root.Q<Label>("status").RemoveFromClassList("invalid");
            }
        }

        private void Report(string message)
        {
            _message = message;
            var status = _root.Q<Label>("status");
            status.text = message;
            status.AddToClassList("invalid");
            Debug.LogWarning($"[Nebula] {message}", this);
        }

        private async Task Connect(bool useApp)
        {
            if (!settings)
            {
                throw new InvalidOperationException("Assign a Nebula Settings asset.");
            }

            var secret = _root.Q<TextField>(useApp ? "app-key" : "password");
            var value = useApp ? secret.value.Trim() : secret.value;
            var code = _root.Q<TextField>("code").value;
            if (useApp && KeyProblem(value) is string problem)
            {
                throw new ArgumentException(problem);
            }

            if (!useApp)
            {
                secret.value = "";
                _root.Q<TextField>("code").value = "";
            }
            Debug.Log($"[Nebula] Connecting to {new Uri(settings.Endpoint).Authority} for {settings.Channel}.", this);
            var api = useApp ? new NebulaApi(settings.Endpoint, value.Trim()) :
                await NebulaApi.LoginAsync(settings.Endpoint, _root.Q<TextField>("email").value.Trim(),
                    value, string.IsNullOrWhiteSpace(code) ? null : code.Trim(), _lifetime);
            _lifetime.ThrowIfCancellationRequested();
            _client = NebulaClient.Create(settings, api);
            try
            {
                await _client.InitializeAsync(_lifetime);
                Populate();
                await Refresh();
                if (useApp)
                {
                    secret.value = settings.PublicAppKey ?? "";
                }
                Debug.Log($"[Nebula] Loaded {_entries.Count} {settings.Channel} entries.", this);
            }
            catch
            {
                if (_entries.Count == 0)
                {
                    await SignOut();
                }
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
            _message = _entries.Count == 0 ? $"No compatible {settings.Channel} content." : "Select an address to install or preview.";
        }

        private async Task ApplySelection()
        {
            if (_list.selectedItem is not ContentInfo entry)
            {
                return;
            }
            await ClosePreview();
            var preview = await entry.InstantiateAsync(ct: _lifetime);
            if (_lifetime.IsCancellationRequested)
            {
                await preview.DisposeAsync();
            }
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
            if (preview != null)
            {
                await preview.DisposeAsync();
            }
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
            if (_isBusy)
            {
                return;
            }
            _isBusy = true;
            _root.Q<Label>("status").RemoveFromClassList("invalid");
            _message = status;
            Render();
            try
            {
                _message = "";
                await operation();
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
            {
            }
            catch (NebulaException error) when (error.Status == 401 || error.Status == 403)
            {
                await SignOut();
                Report($"Access denied (HTTP {error.Status}). Check the key or account for this server.");
            }
            catch (NebulaException error) when (error.Status == 0)
            {
                Report("Could not reach Nebula. Check the endpoint, server and HTTPS certificate.");
            }
            catch (NebulaException error)
            {
                Report($"Nebula request failed (HTTP {error.Status}).");
            }
            catch (InvalidCastException)
            {
                Report("This sample previews GameObject prefabs only.");
            }
            catch (Exception error)
            {
                Report(error.Message);
            }
            finally
            {
                _isBusy = false;
                if (this)
                {
                    Render();
                }
            }
        }

        private void Render()
        {
            if (_root == null)
            {
                return;
            }
            _root.Q("card").EnableInClassList("signed-in", isSignedIn);
            _root.Q("login").style.display = isSignedIn ? DisplayStyle.None : DisplayStyle.Flex;
            _root.Q("library").style.display = isSignedIn ? DisplayStyle.Flex : DisplayStyle.None;
            _root.Q("login").SetEnabled(!_isBusy);
            _root.Q("library").SetEnabled(!_isBusy);
            _root.Q<Label>("status").text = _message;
            UpdateAction();
        }

        private void UpdateAction()
        {
            var selected = _list.selectedItem as ContentInfo;
            var button = _root.Q<Button>("action");
            button.text = selected == null ? "Select content" : selected.IsInstalled ? "Preview" : "Download & preview";
            button.SetEnabled(selected != null && !_isBusy);
        }
    }
}
