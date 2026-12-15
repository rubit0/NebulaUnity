# Nebula Unity

For a new integration start with **[Nebula 2.0 for Unity](docs/Unity-v2.md)**. The SDK publishes Unity 6.7 Content Directories, reads Production updates and storefront content with a public app key, and supports authenticated access to restricted content.

## Legacy v1 AssetBundle API

Nebula is a Unity package (`com.studio-delatorre.nebula`) that connects Unity projects to a remote **Nebula backend** for publishing and consuming **AssetBundles**. It provides:

- **Runtime client** — authenticate, discover, download, and load asset containers on device or in play mode.
- **Editor tooling** — build AssetBundles from project folders and upload platform-specific packages to the backend.
- **Shared configuration** — ScriptableObjects for backend endpoint and per-container build proxies.

The backend is a separate service (not in this repo). This package is the Unity client that talks to it over HTTP.

---

## Requirements

| Requirement | Version |
|-------------|---------|
| Unity | 6.7 LTS (6000.7.0f1) or newer |
| Newtonsoft JSON | `com.unity.nuget.newtonsoft-json` 3.2.2+ |

Nebula builds bundles with Unity’s built-in `BuildPipeline`. If upgrading an existing project, remove Asset Bundle Browser 1.7.0 from Package Manager if it remains installed. Its Editor scripts fail to compile on Unity 6.7.

---

## Installation

### As a UPM package (recommended)

Add the package to your project's `Packages/manifest.json`:

```json
{
  "dependencies": {
    "com.studio-delatorre.nebula": "https://github.com/rubit0/NebulaUnity.git?path=Assets/Core"
  }
}
```

Or reference a local path while developing:

```json
"com.studio-delatorre.nebula": "file:../NebulaUnity/Assets/Core"
```

### Import the sample

The sample uses Universal Render Pipeline (URP) 17.7.0. All quality levels share `Assets/Rendering/Sample URP.asset` and its forward renderer. When importing the sample into another project, configure URP there as well. The SDK itself has no URP dependency.

Rebuild sample AssetBundles after changing render pipelines. Use matching render pipelines for the project that builds the bundles and the player that loads them.

The publishing window and runtime sample both use UI Toolkit. The Editor layout lives in `Editor/AssetsManagerWindow.uxml` and its matching USS file. The sample’s `DemoManager` uses a Panel Renderer with `BrowserPanel.asset`, `Browser.uxml`, and `Browser.uss`. Neither interface needs uGUI or TextMesh Pro.

The sample UI uses Unity’s Input System (`com.unity.inputsystem`). Select **Input System Package (New)** under **Player → Active Input Handling**.

In this checkout, open `Assets/Core/Samples/MainSample/SampleScene.unity`. When preparing a UPM distribution, stage the sample at `Samples~/MainSample` as specified in `package.json`. Consumers of that distribution can use **Package Manager → Nebula → Samples → Main Sample → Import**.

---

## Quick start

### 1. Configure the backend endpoint

Create a **Nebula Settings** asset:

**Assets → Create → Nebula → Create Settings**

Set `Endpoint` to your Nebula API base URL (e.g. `https://api.example.com`).

### 2. Publish assets (Editor)

1. Create an **Asset Proxy** per container you want to publish: **Assets → Create → Nebula → Create Asset Proxy**.
2. Place the proxy asset in the folder whose contents should be bundled. Set:
   - `Id` — backend container ID (must match an existing container on the server).
   - `InternalName` — label shown in the Editor window.
   - `Dependencies` — optional list of other asset bundle names to include as sub-bundles.
3. Open **Nebula → Nebula Assets Manager** and paste your management auth token.
4. Select a proxy, choose build targets (Web / Android / iOS / visionOS), add release notes, and click **Build and release**.

The window builds AssetBundles, zips them (plus a `content.txt` dependency manifest), and uploads each platform package to a new release on the backend.

### 3. Consume assets (Runtime)

Keep one manager for the lifetime of the cache. Call it from Unity’s main thread. This example assumes the host supplies `settings`, `email`, `password` and `containerId` and retains the manager in a field. Import `Nebula.Runtime` and `UnityEngine`.

```csharp
_manager = new AssetsManager(settings);
await _manager.InitAsync();

if (!_manager.IsAuthenticated)
{
    var login = await _manager.LoginAsync(email, password);
    if (!login.IsSuccess)
    {
        Debug.LogError(login.ErrorMessage);
        return;
    }
}

var sync = await _manager.SyncAsync();
if (sync.FetchError != null)
{
    Debug.LogError(sync.FetchError);
    return;
}

foreach (var failure in sync.Failures)
    Debug.LogWarning($"{failure.Key}: {failure.Value}");

if (!sync.Failures.ContainsKey(containerId) &&
    _manager.TryGetLocalAsset(containerId, out var asset))
{
    var instances = await _manager.LoadAndInstantiateAll(asset);
}
```

For a picker, use `FetchAsync()` instead of `SyncAsync()`. Bind the three asset lists after a successful fetch. Check `ResolvePackage(dto).IsSuccess` to decide whether to offer a download. `DownloadAssetAsync(dto)` returns a `WebResponse<Asset>` whose successful `Content` can go directly to `LoadAsset`.

For a single prefab, use `var prefab = await manager.LoadAssetAsync<GameObject>(asset, "Chair");` and instantiate it on demand. Prefer the full asset path when names overlap. This avoids loading every prefab in a container.

Native downloads stage one temporary ZIP alongside the installed content. Allow space for that ZIP, the extracted update and the current version until the swap completes. WebGL retains buffered downloads. Newly published bundles use chunked LZ4 for file-backed loading, which can increase package size. The Editor stages one additional multipart file during upload.

Call `UnloadAsset(asset)` or `UnloadAll()` when the instantiated objects are no longer needed. Both unload with `true`, which also destroys loaded objects. Await in-flight operations first.

See `Assets/Core/Samples/MainSample/DemoAssetManager.cs` for a full UI-driven example.

---

## Concepts

### Asset container

A logical bundle of content on the Nebula backend, identified by a string `Id`. Each container has releases; each release can hold one package per platform (WebGL, iOS, visionOS, etc.).

### Asset Proxy (Editor)

A `ScriptableObject` placed in the folder to bundle. Its `Id` becomes the AssetBundle name and must match the backend container ID.

### Local storage

Downloaded containers are stored under:

| Environment | Path |
|-------------|------|
| Editor | `<project-root>/AssetContainers/<containerId>/` |
| Player build | `Application.persistentDataPath/AssetContainers/<containerId>/` |

The root `index.json` records version, timestamp, platform and metadata. Older entries without a platform are treated as iOS. The cache stages each archive in a separate directory and checks for a nonempty main file and every declared dependency. A failed index write restores the previous files. Unity checks bundle compatibility when loading.

A successful catalog response is authoritative. Containers missing from it are unloaded and removed. An empty successful catalog clears the cache. Failed fetches stop sync before any queued downloads.

### Package layout (zip)

Each uploaded/downloaded zip contains:

- Main bundle file named `<containerId>`
- Optional dependency bundle files (names from `AssetProxy.Dependencies`)
- Optional `content.txt` — comma-separated list of dependency bundle names (used at load time)

---

## Runtime API overview

### `AssetsManager`

Use `InitAsync()` for local initialization. The first call determines whether an empty cache triggers a fetch. Concurrent initialization calls share the same task and a failed initialization can be retried. Await initialization before other operations. Invalid configuration, use before initialization, unreadable indexes and bundle load failures throw exceptions.

For API responses, inspect `IsSuccess`, `ErrorMessage` and `StatusCode` (zero if there was no HTTP response). A catalog HTTP 401 marks the current session unauthenticated. A token passed to `LoginUser(token)` is memory-only. Email login persists the token.

| Member / method | Description |
|-----------------|-------------|
| `IsAuthenticated` | Whether a token is available |
| `LocalAssets` | Containers cached on disk |
| `AvailableRemoteAssets` | Remote containers not yet downloaded |
| `UpdateableAssets` | Local containers with a newer remote version |
| `LoadedAssets` | Loaded containers. `LoadedAssetBundle` remains an alias |
| `PackagePlatform` / `ResolvePackage(dto)` | Selected platform and package availability |
| `TryGetLocalAsset(id, out asset)` | Find a cached container without indexing a list |
| `InitAsync()` / `IsInitialized` | Load local state and check readiness |
| `LoginAsync(email, password)` | Sign in and return a result without exposing the token |
| `FetchAsync()` | Return the catalog result and refresh the pending lists |
| `SyncAsync()` | Return `SyncResult` with `FetchError`, `Downloaded`, `Failures` by ID, and `IsSuccess` |
| `DownloadAssetAsync(dto)` | Install one package, return its local asset and remove successful items from pending lists |
| `UnloadAll()` | Unload bundles owned by this manager |
| `Init()` | Initialize storage, load index, optional auto-fetch |
| `LoginUser(email, password)` | Login; persists token to `PlayerPrefs` |
| `LoginUser(authToken)` | Set token without network call |
| `LogoutUser()` | Clear stored token |
| `Fetch()` | Refresh remote/local diff lists |
| `Sync()` | `Fetch()` then download all new and updated assets |
| `DownloadAsset(AssetDto)` | Download one container |
| `LoadAsset(Asset)` | Load bundle + dependency sub-bundles |
| `LoadAssetAsync<T>(Asset, name)` | Load one typed object by name or path |
| `LoadAndInstantiateAll(Asset)` | Load and instantiate all `GameObject` assets |
| `UnloadAsset(Asset)` | Unload bundle from memory |

### `AssetManagementUtils` (static)

Lower-level file and bundle helpers: paths, index read/write, download, delete, `ClearAllAssets()`.

### `AssetsWebservice` (Runtime HTTP)

Used internally by `AssetsManager`. Endpoints (relative to `NebulaSettings.Endpoint`):

| Method | Path | Auth |
|--------|------|------|
| POST | `/auth/login` | — |
| GET | `/assets` | Bearer |
| GET | `/assets/{id}` | Bearer |

---

## Editor API overview

### `AssetsManagerWindow`

Menu: **Nebula → Nebula Assets Manager**

Checks the container, stages all selected builds, creates one release and uploads the zips. A local build failure leaves the backend unchanged. A failed upload can leave a partial release. Check its ID in Activity before retrying. Domain reloads can resume local staging. An interrupted POST is never replayed automatically.

### Build a package offline

Use this in an Editor assembly that references `NebulaEditor` and `NebulaShared`. The chosen target module must be installed. Pass a new output filename.

```csharp
Nebula.Editor.NebulaPackageBuilder.Build(proxy, UnityEditor.BuildTarget.Android, "Builds/demo.zip");
```

The builder uses the proxy folder directly, preserves importer labels and requires each dependency to be a populated AssetBundle label. Bundle names are single filenames. The zip contains the exact manifest bundles plus optional `content.txt`.

### `ManagementWebService` (Editor HTTP)

Base URL: `{Endpoint}/manage`. All calls use Bearer token auth.

| Method | Purpose |
|--------|---------|
| `GetAllContainers()` | List containers. `GetAllContainer()` remains available |
| `GetContainer(id)` | Get one container |
| `CreateNewContainer(dto)` | Create container |
| `GetReleases(id)` / `GetRelease(id, releaseId)` | List/get releases |
| `AddRelease(id, dto)` | Create release |
| `AppendPackage(id, releaseId, dto)` | Upload platform zip |
| `UpdateReleaseChannelSlot(id, channel, releaseId)` | Promote to Dev/Release slot |
| `UpdateContainerMeta(id, dto)` | Update metadata |
| `UpdateContainerAccessGroups(id, dto)` | Update access groups |

---

## Project structure

```
Assets/Core/
├── package.json              # UPM manifest
├── Runtime/                  # NebulaUnity assembly — player + editor play mode
│   ├── AssetsManager.cs      # Main runtime API
│   ├── Asset.cs / AssetsIndex.cs
│   ├── API/                  # AssetsWebservice + runtime DTOs
│   └── Misc/                 # AssetManagementUtils
├── Editor/                   # NebulaEditor assembly — Editor only
│   ├── AssetsManagerWindow.cs
│   └── API/                  # ManagementWebService + editor DTOs
├── Shared/                   # NebulaShared assembly
│   ├── NebulaSettings.cs
│   ├── AssetProxy.cs
│   └── API/                  # WebResponse, PackageDto
└── Samples/MainSample/      # Development demo, staged as Samples~ for distribution
```

### Namespaces

| Namespace | Assembly | Role |
|-----------|----------|------|
| `Nebula.Runtime` | NebulaUnity | Runtime asset management |
| `Nebula.Runtime.API` | NebulaUnity | Runtime HTTP client |
| `Nebula.Editor` | NebulaEditor | Editor window |
| `Nebula.Editor.API` | NebulaEditor | Management HTTP client |
| `Nebula.Shared` | NebulaShared | Settings, proxies, shared DTOs |

---

## Authentication

| Context | Storage key | Mechanism |
|---------|-------------|-----------|
| Runtime (player) | `PlayerPrefs` key `Nebula_AuthToken` | Email login |
| Editor (publish) | `EditorPrefs` key `Nebula_AuthToken` | Pasted in Assets Manager window |

Runtime and Editor auth are separate stores. Use a management-capable token in the Editor; end-user credentials or tokens at runtime.

---

## Platform support

The publisher and runtime use the same platform strings.

| Build target | Package platform |
|---|---|
| iOS | `IPhonePlayer` |
| Android | `Android` |
| WebGL | `WebGLPlayer` |
| visionOS | `VisionOS` |

Players use `Application.platform`. In the Editor, the four targets above use the active build target. Other Editor targets use the Editor platform. For an explicit selection use `new AssetsManager(settings, RuntimePlatform.Android)`. An override selects a package and cannot make an incompatible bundle loadable.

## Compatibility and limitations

- Existing `Init()`, `Fetch()`, `Sync()`, `LoginUser` and `DownloadAsset` calls remain available. `Init()` retains its first-run auto-fetch. Use the result-returning methods when callers need error details.
- Use `AssetProxy.KeyValueEntry.Value` in new code. Its serialized backing property remains `Vale`.
- One manager serializes catalog, install and load operations. Separate managers do not coordinate writes to a shared cache. Downloads still buffer the zip in memory.
- A release that has already been created must be checked on the backend after an interrupted upload.

---

## Development

The UPM package root is `Assets/Core/`. Keep development tests and fixtures under `Assets/Tests/`, outside the package. Consumers do not need NUnit or Unity Test Framework.

Run `Nebula.Tests` in the Unity Edit Mode Test Runner. With the project open in Unity and Pipeline installed, the following runs the explicit legacy bundle and v2 Content Directory round trips. The v2 test temporarily enters Play Mode to register the directory. Select an installed target from the table above first. Omit `--include-explicit true` to skip the build.

```sh
unity command test run --mode editor --filter Nebula.Tests --filter-type Assembly --include-explicit true --async-tests true
unity command test status --id <operation-id>
```

Tests use isolated temporary storage and do not publish or require backend credentials.

**Version:** see `Assets/Core/package.json` (currently `2.0.0`).

**Author:** Ruben de la Torre — [GitHub](https://github.com/rubit0/NebulaUnity)

For LLM/agent-oriented documentation (architecture, conventions, extension points), see [AGENTS.md](./AGENTS.md).
