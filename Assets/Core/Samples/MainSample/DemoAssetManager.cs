using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Nebula.Runtime;
using Nebula.Runtime.API.Dtos;
using Nebula.Runtime.Misc;
using Nebula.Shared;
using UnityEngine;
using UnityEngine.UIElements;

namespace Nebula.Sample.Demo
{
    [RequireComponent(typeof(PanelRenderer))]
    public class DemoAssetManager : MonoBehaviour
    {
        [SerializeField] private NebulaSettings settings;

        private sealed class Bundle
        {
            public Asset Local;
            public AssetDto Remote;
            public string Action => Remote == null ? "Instantiate" : Local == null ? "Download" : "Update";
            public string State => Remote == null ? "Ready" : Local == null ? "Remote" : "Update available";
        }

        private readonly List<Bundle> _bundles = new();
        private AssetsManager _manager;
        private VisualElement _root;
        private ListView _list;
        private int _version = -1;
        private bool _busy;
        private bool _signedIn;
        private string _message = "Opening library…";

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
            _list = root.Q<ListView>("bundles");
            _list.makeItem = MakeRow;
            _list.bindItem = BindRow;
            _list.itemsSource = _bundles;
            _list.selectionChanged += _ => UpdateAction();
            root.Q<Button>("sign-in").clicked += () => Run("Signing in…", Login);
            root.Q<Button>("fetch").clicked += () => Run("Refreshing…", Refresh);
            root.Q<Button>("clear").clicked += () => Run("Clearing cache…", Clear);
            root.Q<Button>("action").clicked += () => Run("Working…", ApplySelection);
            Render();
        }

        private static VisualElement MakeRow()
        {
            var row = new VisualElement();
            row.AddToClassList("row");
            row.AddToClassList("bundle");
            var name = new Label { enableRichText = false };
            name.AddToClassList("grow");
            name.AddToClassList("bundle-name");
            row.Add(name);
            var state = new Label();
            state.AddToClassList("state");
            row.Add(state);
            return row;
        }

        private void BindRow(VisualElement row, int index)
        {
            var bundle = _bundles[index];
            ((Label)row[0]).text = bundle.Local?.Name ?? bundle.Remote.Name;
            ((Label)row[1]).text = bundle.State;
        }

        private void Start() => Run("Opening library…", Initialize);

        private async Task Initialize()
        {
            _manager = new AssetsManager(settings);
            await _manager.Init();
            _signedIn = _manager.IsAuthenticated;
            if (!_signedIn) return;
            if (_manager.LocalAssets.Count > 0) await _manager.Fetch();
            Populate();
        }

        private async Task Login()
        {
            var email = _root.Q<TextField>("email").value.Trim();
            var password = _root.Q<TextField>("password");
            if (email.Length == 0 || string.IsNullOrEmpty(password.value))
            {
                _message = "Enter your email and password.";
                return;
            }
            _signedIn = await _manager.LoginUser(email, password.value);
            password.value = "";
            if (_signedIn) await Refresh();
            else _message = "Sign-in failed. Check your credentials and connection.";
        }

        private async Task Refresh()
        {
            await _manager.Fetch();
            Populate();
        }

        private void Populate()
        {
            if (!this) return;
            _list.ClearSelection();
            _bundles.Clear();
            foreach (var asset in _manager.LocalAssets)
                _bundles.Add(new Bundle { Local = asset, Remote = _manager.UpdateableAssets.FirstOrDefault(a => a.Id == asset.Id) });
            foreach (var remote in _manager.AvailableRemoteAssets)
                _bundles.Add(new Bundle { Remote = remote });
            _list.RefreshItems();
        }

        private async Task ApplySelection()
        {
            if (_list.selectedItem is not Bundle bundle) return;
            if (bundle.Remote == null)
            {
                await _manager.LoadAndInstantiateAll(bundle.Local);
                return;
            }
            if (!await _manager.DownloadAsset(bundle.Remote))
            {
                _message = "Download failed. Check the package for this platform.";
                return;
            }
            bundle.Local = _manager.LocalAssets.First(a => a.Id == bundle.Remote.Id);
            bundle.Remote = null;
            if (this) _list.RefreshItems();
        }

        private async Task Clear()
        {
            AssetBundle.UnloadAllAssetBundles(true);
            await AssetManagementUtils.ClearAllAssets();
            await Initialize();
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
            catch (Exception error)
            {
                Debug.LogException(error);
                _message = "Unable to finish. Check the console for details.";
            }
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
            var selected = _list.selectedItem as Bundle;
            var button = _root.Q<Button>("action");
            button.text = selected?.Action ?? "Select a bundle";
            button.SetEnabled(selected != null && !_busy);
        }
    }
}
