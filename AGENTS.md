# AGENTS.md — Nebula Unity

This file is written for AI coding agents working in this repository. It describes architecture, APIs, data flows, conventions, and safe extension points.

---

## What this project is

**Nebula Unity** is a Unity Package Manager (UPM) library at `Assets/Core/` (`com.studio-delatorre.nebula`). It is **not** the Nebula backend server — it is the **Unity client** that:

1. **Publishes** AssetBundles from the Unity Editor to a remote Nebula API.
2. **Consumes** those bundles at runtime: sync metadata, download zips, load `AssetBundle`s, optionally instantiate prefabs.

There is no game logic here beyond a sample demo. The core deliverable is a reusable asset-delivery SDK.

---

## Repository map

```
NebulaUnity/                          # Git repo root (this README/AGENTS live here)
└── Assets/Core/                      # UPM package root — all package code lives here
    ├── package.json
    ├── Runtime/                      # Assembly: NebulaUnity
    ├── Editor/                       # Assembly: NebulaEditor (Editor platform only)
    ├── Shared/                       # Assembly: NebulaShared
    └── Samples~/MainSample/          # Optional sample; not auto-included
```

`ProjectSettings/` belongs to the development project. Both Nebula interfaces use UI Toolkit. Keep uGUI and TextMesh Pro out of the sample and Editor window.

---

## Assembly dependency graph

```
NebulaShared          (no Nebula deps)
    ↑
NebulaUnity           (references NebulaShared)
NebulaEditor          (references NebulaShared, Editor-only)
```

| Assembly | asmdef path | Platforms | Root namespace |
|----------|-------------|-----------|----------------|
| `NebulaShared` | `Shared/NebulaShared.asmdef` | Any | `Nebula.Shared` |
| `NebulaUnity` | `Runtime/NebulaUnity.asmdef` | Any | `Nebula.Runtime` |
| `NebulaEditor` | `Editor/NebulaEditor.asmdef` | Editor | `Nebula.Editor` |

**Rule:** Runtime code must not reference `Nebula.Editor`. Editor code may use Shared types and optionally duplicate HTTP patterns from Runtime.

External NuGet/UPM deps (via `package.json`):

- `com.unity.nuget.newtonsoft-json` — JSON (de)serialization in web services

Unity 6.7 (6000.7.0f1) is the minimum. Publishing uses `BuildPipeline.BuildAssetBundles` directly.

---

## Domain model

### Backend concepts (external API)

| Concept | Description |
|---------|-------------|
| **Container** | Identified by string `Id`. Holds metadata, access groups, release slots (Dev/Production). |
| **Release** | A versioned publish attempt on a container. Has `Version`, `Notes`, `Timestamp`, and `Packages[]`. |
| **Package** | Platform-specific blob for one release. `PackageDto`: `BlobUrl`, `Platform` (e.g. `IPhonePlayer`, `WebGLPlayer`, `VisionOS`). |
| **Release channel slot** | `Dev` or `Release` — which release is active for clients in that channel. |

### Unity concepts

| Type | Location | Role |
|------|----------|------|
| `NebulaSettings` | `Shared/NebulaSettings.cs` | ScriptableObject with `Endpoint` (API base URL). |
| `AssetProxy` | `Shared/AssetProxy.cs` | Editor-side proxy in the folder to bundle. `Id` = container ID = asset bundle name. |
| `Asset` | `Runtime/Asset.cs` | Local index entry (cached container metadata). |
| `AssetDto` | `Runtime/API/Dtos/AssetDto.cs` | Remote container metadata from `/assets`. |
| `AssetsIndex` | `Runtime/AssetsIndex.cs` | `{ "Assets": [ ... ] }` persisted as `index.json`. |

### Local filesystem layout

Root: `AssetManagementUtils.GetAssetsContainerPath()`

- **Editor:** `<project-root>/AssetContainers/`
- **Player:** `Application.persistentDataPath/AssetContainers/`

Per container `<id>/`:

```
AssetContainers/
├── index.json
└── <containerId>/
    ├── <containerId>              # main AssetBundle file
    ├── <dependencyBundleName>     # optional sub-bundles
    └── content.txt                # optional: "dep1,dep2" for LoadAsset dependency resolution
```

Download flow: buffer zip → extract to a fresh directory → validate flat names and required files → swap directories → replace index. `AssetCache` rolls back a failed index commit. Legacy index entries without a platform are iOS.

---

## Data flows

### Flow A — Publish (Editor)

```
AssetProxy (in folder)
    → NebulaPackageBuilder.Collect resolves folder assets and labeled dependencies
    → Exclude *.cs and AssetProxy assets
    → BuildPipeline.BuildAssetBundles (per selected BuildTarget)
    → Zip bundle files + content.txt (dependencies)
    → ManagementWebService.AddRelease(containerId, notes)
    → ManagementWebService.AppendPackage(containerId, releaseId, zip bytes, platform)
```

**Entry point:** `AssetsManagerWindow.Publish → ContinuePublish`

**Auth:** `EditorPrefs` key `Nebula_AuthToken` (management token, Bearer header).

**Settings:** first `NebulaSettings` asset found in project via `AssetDatabase.FindAssets`.

The Editor stores Activity in `SessionState` and checkpoints a pending build before assembly reload. `CreateGUI` recovers the local staging phase. Never automatically repeat a release or upload POST after an uncertain result. The job stores no management token.

### Flow B — Consume (Runtime)

```
NebulaSettings.Endpoint
    → new AssetsManager(settings) reads the PlayerPrefs token
    → InitAsync() loads local storage, legacy Init() also fetches when authenticated and empty
    → LoginAsync (optional)
    → FetchAsync() compares GET /assets with the local index
        → AvailableRemoteAssets (new)
        → UpdateableAssets (changed release, platform or missing files)
        → removes obsolete local containers after catalog validation
    → DownloadAssetAsync(AssetDto) selects a platform, installs and returns the local Asset
    → LoadAsset(Asset) opens dependencies from content.txt before the main bundle
    → LoadAndInstantiateAll — LoadAllAssetsAsync<GameObject> + Instantiate
    → UnloadAsset — unload main + tracked sub-bundles
```

**Entry point:** `new AssetsManager(settings)` then `await manager.InitAsync()`.

**Auth:** `PlayerPrefs` key `Nebula_AuthToken` (same key name as Editor, different store).

---

## HTTP API reference

Base URL: `NebulaSettings.Endpoint` (no trailing slash assumed in code — endpoints are concatenated as `$"{endpoint}/assets"`).

### Runtime — `AssetsWebservice` (`Nebula.Runtime.API`)

| Method | HTTP | Path | Body | Response |
|--------|------|------|------|----------|
| `Login` | POST | `/auth/login` | WWWForm: `Email`, `Password` | `TokenDto` |
| `GetAllAssets` | GET | `/assets` | — | `List<AssetDto>` |
| `GetAsset` | GET | `/assets/{assetId}` | — | `AssetDto` |

All authenticated calls: `Authorization: Bearer {token}`.

### Editor — `ManagementWebService` (`Nebula.Editor.API`)

Base: `{Endpoint}/manage`

| Method | HTTP | Path | Notes |
|--------|------|------|-------|
| `GetAllContainers` (alias `GetAllContainer`) | GET | `/container` | |
| `GetContainer` | GET | `/container/{id}` | |
| `CreateNewContainer` | POST | `/container` | Form: `Name` |
| `GetReleases` | GET | `/container/{id}/releases` | |
| `GetRelease` | GET | `/container/{id}/releases/{releaseId}` | |
| `AddRelease` | POST | `/container/{id}/releases` | Form: `Notes` |
| `AppendPackage` | POST | `/container/{id}/releases/{releaseId}/packages` | Form: `FileMain` (bytes), `PackagePlatform` |
| `UpdateReleaseChannelSlot` | POST | `/container/{id}/slot/{channel}/{releaseId}` | `channel`: `Dev` \| `Release` |
| `UpdateContainerMeta` | POST | `/container/{id}/meta` | Form: `Meta[key]` entries |
| `UpdateContainerAccessGroups` | POST | `/container/{id}/access` | Repeated `AccessGroups` form fields |

### Response wrapper

`Nebula.Shared.API.WebResponse<T>` / `WebResponse`:

- `IsSuccess`, `Content` (generic), `ErrorMessage`, `StatusCode`
- Factories: `Success(...)`, `Failed(errorMessage)`

---

## Key classes — agent cheat sheet

### `AssetsManager` (`Runtime/AssetsManager.cs`)

**Primary runtime API.** Stateful service object (not a MonoBehaviour).

Construction: `new AssetsManager(NebulaSettings settings)`.

Await `InitAsync()` or `Init()` before use. Concurrent initialization shares a task and failed initialization can be retried. Use one manager per cache. `SyncAsync()` reports catalog and per-ID errors separately.

State buckets after `Fetch()`:

- `LocalAssets` — from `AssetsIndex`
- `AvailableRemoteAssets` — on server, not local
- `UpdateableAssets` — changed version, newer timestamp, platform mismatch or incomplete installation

`ResolvePackage` compares `PackageDto.Platform` with `PackagePlatform.ToString()`. Players use `Application.platform`. The Editor uses the active target symbols for these platforms. An explicit `RuntimePlatform` constructor argument overrides selection. Match `NebulaPackageBuilder.GetPlatform` when extending the contract.

| BuildTarget | Platform string |
|-------------|-----------------|
| iOS | `IPhonePlayer` |
| Android | `Android` |
| WebGL | `WebGLPlayer` |
| VisionOS | `VisionOS` |

### `AssetManagementUtils` (`Runtime/Misc/AssetManagementUtils.cs`)

Static helpers. Safe to call from runtime or tests.

Notable: `ClearAllAssets()` wipes `AssetContainers/` and re-inits empty index.

### `AssetsManagerWindow` (`Editor/AssetsManagerWindow.cs`)

`EditorWindow` with `[MenuItem("Nebula/Nebula Assets Manager")]`.

Build pipeline details

- `NebulaPackageBuilder.Build(proxy, target, outputPath)` builds offline without modifying folder labels.
- Workspaces live under `Library/Nebula/<job-id>`. Each build cleans its own directory.
- Exclude scripts and proxy assets and fail on missing dependencies.
- Package exact manifest filenames. Write comma-separated dependencies to `content.txt`.
- Stage every selected build before creating a release. Stop on any failed upload.

### `AssetProxy` (`Shared/AssetProxy.cs`)

Fields:

- `Id` — backend container ID (required for window to list proxy)
- `InternalName` — UI label
- `MetaData` — `List<KeyValueEntry>` with `Key` and `Value` (serialized property `Vale` retained)
- `Dependencies` — other bundle names to build and list in `content.txt`

---

## DTO catalog

### Shared

- `PackageDto` — `BlobUrl`, `Platform`
- `WebResponse<T>`, `WebResponse`

### Runtime (`Nebula.Runtime.API.Dtos`)

- `LoginDto` — `Email`, `Password`
- `TokenDto` — `Token`, `Roles`
- `AssetDto` — `Id`, `Name`, `Meta`, `Version`, `Notes`, `Packages`, `Timestamp`

### Editor requests (`Nebula.Editor.API.Dtos.Requests`)

- `CreateContainerDto` — `Name`
- `UploadReleaseDto` — `Notes`
- `UploadPackageDto` — `FileMain`, `PackagePlatform`
- `UpdateContainerMetaDto` — `Meta` dictionary
- `UpdateContainerAccessGroupsDto` — `AccessGroups`
- `ReleaseChannel` enum — `Dev`, `Release`

### Editor responses (`Nebula.Editor.API.Dtos.Responses`)

- `AssetContainerDto` — full container admin view
- `ReleaseDto` — release with packages

---

## Sample code

The development project keeps the scene in `Assets/Core/Samples/MainSample/`. The UPM manifest expects `Samples~/MainSample/` for distribution.

| File | Purpose |
|------|---------|
| `DemoAssetManager.cs` | Full lifecycle UI: login, fetch, download, instantiate |
| `Browser.uxml` and `Browser.uss` | Panel Renderer layout and styles. `DemoAssetManager` binds the bundle ListView. |

**Canonical integration pattern** (from sample):

```csharp
_assetsManager = new AssetsManager(settings);
await _assetsManager.InitAsync();
if (!_assetsManager.IsAuthenticated) { /* show login */ return; }
var fetched = await _assetsManager.FetchAsync();
if (!fetched.IsSuccess) return;
// UI binds to LocalAssets, UpdateableAssets, AvailableRemoteAssets
var download = await _assetsManager.DownloadAssetAsync(assetDto);
if (download.IsSuccess) await _assetsManager.LoadAndInstantiateAll(download.Content);
```

`AssetsManager` is **not** a singleton — the host app owns the instance lifetime.

---

## Conventions for agents

### Naming

- **Container** / **asset container** — backend + local cached unit (id string).
- **Asset** (`Nebula.Runtime.Asset`) — local index model; not `UnityEngine.Object`.
- **AssetDto** — remote API model.
- **Proxy** — `AssetProxy` ScriptableObject for Editor publishing.
- **Package** — platform-specific zip/blob within a release.

### Async patterns

The SDK exposes `Task` APIs and awaits Unity operations directly. Editor and runtime API requests share `NebulaHttp`. Do not assume `async/await` cancellation is implemented.

### Error handling

- Web layer returns `WebResponse` with `IsSuccess == false`; rarely throws.
- `AssetsManager.Fetch()` logs and returns early on auth failure.
- `Sync()` throws if called before `Init()`.

### Serialization

- Index + API: **Newtonsoft.Json** (`JsonConvert`)
- `AssetsIndex` / `Asset` stored as JSON on disk

### What not to do

- Do not reference `UnityEditor` from `Runtime/` or `Shared/`.
- Do not include `.cs` files in `AssetBundleBuild.assetNames`.
- Do not assume Editor and Runtime share auth persistence (`EditorPrefs` vs `PlayerPrefs`).
- Do not add game-specific logic to Core — keep it in the consuming project or sample.

---

## Common agent tasks

### Add a new player platform for downloads

1. Add the target to `NebulaPackageBuilder.GetPlatform` and to `AssetsManager.DefaultPlatform` for Editor preview.
2. Add a toggle in `AssetsManagerWindow.uxml`, bind it in `CreateGUI` and include it in `Publish`.
3. Test the platform string against the backend contract in `Nebula.Tests`.

### Expose runtime API to game code

- Prefer wrapping `AssetsManager` in a project-specific service MonoBehaviour.
- Inject `NebulaSettings` via SerializeField or addressables.
- Call `Init()` from `Start` or an explicit bootstrap phase.

### Create containers programmatically (Editor)

```csharp
var client = new ManagementWebService(settings.Endpoint, authToken);
var response = await client.CreateNewContainer(new CreateContainerDto { Name = "My Bundle" });
// Assign response.Content.Id to new AssetProxy.Id
```

---

## Known bugs and quirks (do not "fix" silently without user intent)

| Issue | Location | Notes |
|-------|----------|-------|
| Serialized spelling | `AssetProxy.KeyValueEntry` | Use `Value` while keeping the serialized `Vale` property |
| Interrupted POST | `AssetsManagerWindow` | Check the backend for a partial release before retrying |
| Shared cache | `AssetsManager` | Operations are serialized within one instance only |
| Legacy aliases | Runtime and Editor | Prefer `LoadedAssets` and `GetAllContainers()` in new code |

For v2, partial resolution misses do not revoke an entire offline package. Only authoritative access changes can do that. Keep logical artifact records separate when ZIP digests match and count identical bytes once for downloads. Publisher retries normalize entry metadata order. Reject empty UUIDs and validate retention names before transferring bytes.

Regression coverage includes platform selection, pending list cleanup, failed fetches, dependency unloading, cache rollback and local packaging. Keep these cases covered when changing the API.

When fixing behavioral bugs, add a brief comment in commit/PR and update this section.

---

## Testing

The development project has an Edit Mode assembly at `Assets/Tests/Editor/Nebula.Tests.asmdef`. Run `unity command test run --mode editor --filter Nebula.Tests --filter-type Assembly --include-explicit true --async-tests true`, then poll `unity command test status --id <operation-id>`. The explicit round trip uses an installed active target. See README for the offline test scope.

Manual integration checks with an authorized backend:

1. Open sample scene after importing Main Sample.
2. Configure `Nebula Settings` asset with a reachable endpoint.
3. Play mode: login → fetch → download → instantiate.
4. Editor: create `AssetProxy`, run **Build and release**, verify status log and backend release.

For CI, Unity batchmode builds are possible but not configured in this repo.

---

## Versioning and release

- Package version: `Assets/Core/package.json` → `version`
- Unity minimum: `unity` + `unityRelease` fields in `package.json`
- Bump version when publishing to npm/git UPM consumers

---

## Quick file index

| Need to… | Open |
|----------|------|
| Change runtime sync/load behavior | `Runtime/AssetsManager.cs` |
| Change local storage | `Runtime/Misc/AssetCache.cs`, `Runtime/Misc/AssetManagementUtils.cs` |
| Change runtime HTTP | `Runtime/API/AssetsWebService.cs` |
| Change publish/build/upload | `Editor/AssetsManagerWindow.cs`, `Editor/NebulaPackageBuilder.cs` |
| Change management HTTP | `Editor/API/ManagementWebService.cs` |
| Change endpoint config | `Shared/NebulaSettings.cs` |
| Change bundle folder mapping | `Shared/AssetProxy.cs` |
| See integration example | `Samples/MainSample/DemoAssetManager.cs` |
| Package metadata | `Assets/Core/package.json` |

---

## Glossary

| Term | Meaning |
|------|---------|
| Nebula backend | External HTTP API serving containers, releases, and blob storage |
| Container | Top-level content unit identified by `Id` |
| Release | Versioned publish record on a container |
| Package | Per-platform binary payload (zip) for a release |
| Proxy | `AssetProxy` SO linking a Unity folder to a container `Id` |
| Index | `AssetsIndex` / `index.json` tracking local cache metadata |
