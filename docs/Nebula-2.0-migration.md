# Nebula 2.0 migration to Unity Content Directories

> See the [Unity v2 guide](Unity-v2.md) for the implemented API, including public offline installs and concurrent directories. This document records the original proposal.

**Proposed design • Unity 6000.7.0f1 minimum • December 2026**

Ship a fresh UPM major version and a separate v2 service contract. Keep Nebula responsible for publishing, authorization, delivery and local installation. Let Unity build the dependency graph and load individual assets. Use UI Toolkit for both interfaces. No Addressables dependency, bundle fallback, automatic v1 data import or server-side Unity installation.

**First milestone** — prove a single prefab survives a network round trip into a stripped player built *before* the content update. Repeat with the network disabled from a cold start. This is the decision point for investing in the full browser and service integration.

## 1. Boundaries and breaking changes

| Current code or behavior | 2.0 destination |
| --- | --- |
| Shared/AssetProxy.cs, folder labels, explicit Dependencies | Editor publication definition linking a container ID to a lightweight runtime catalog asset |
| Editor/NebulaPackageBuilder.cs, BuildAssetBundles, content.txt | ContentDirectoryBuilder, one clean output per container, release, target and player compatibility ID |
| Editor/AssetsManagerWindow.cs, build and release in one operation | Content Browser with separate validate, build, inspect, upload, finalize and promote actions |
| Runtime/Asset.cs, AssetsIndex, timestamp comparison | Immutable artifact descriptors and a versioned installation journal. Compare exact desired artifact IDs, including downgrades |
| Runtime/Misc/AssetCache.cs, flat bundle extraction | Verified staging, immutable directories and atomic active pointers |
| Runtime/LoadedBundle.cs, LoadAsset and LoadAndInstantiateAll | Registered content sessions, typed keys and explicit asset and instance lifetimes |
| Runtime/AssetsManager.cs and both HTTP clients | Small client facade, scoped catalog, installer, Unity loader and generated or contract-tested v2 DTOs |
| DemoAssetManager and existing bundle tests | Explicit select, install, instantiate, destroy and update sample, plus v2 regression tests |

Keep the package ID and split NebulaShared, NebulaUnity and Editor-only NebulaEditor. Put serialized catalog types in Shared so Editor and Runtime use exactly the same definitions. Keep credentials, deployment settings and internal notes out of built content. Preserve asset GUIDs when moving source files. Keep rendering dependencies in the sample host.

Rebuild from Unity source. Inventory each proxy, ID, public entry point and dependency. Map exported prefabs to stable keys, review indirect references and flag missing sources. Preserve business IDs only where the backend owner explicitly maps them. Retire labels and old dependencies after the new fixture passes. Existing zips cannot be converted by renaming files. Leave v1 cache, accounts, slots and blobs untouched. Start v2 with new storage and explicit seed data.

## 2. Authoring and builds

- Use one NebulaCatalog ScriptableObject per directory with schema version, container ID and entries. Start with prefab entries holding a stable key and Unity.Loading.Loadable<GameObject>. Require lowercase ASCII keys, unique within a catalog, independent of file names. Validate missing references, duplicate keys and mismatched IDs before building. Add other concrete typed lists when needed. Defer scenes until SceneManager unload completion is covered.
- Keep direct references lightweight. Unity loads roots on registration. Inspect unexpectedly eager dependencies and circular references in the build report. Deduplication is scoped to a build. Group tightly coupled content together and report repeated bytes across builds. [Unity introduction](https://docs.unity.com/en-us/engine/6000.7/manual/assets-and-media/assets-managing-runtime/content-directories/introduction) and [root asset setup](https://docs.unity.com/en-us/engine/6000.7/manual/assets-and-media/assets-managing-runtime/content-directories/create)
- Call [BuildPipeline.BuildContentDirectory](https://docs.unity.com/en-us/engine/6000.7/script-reference/unityeditor/buildpipeline/buildcontentdirectory) with BuildContentDirectoryParameters, explicit rootAssetPaths and a fresh outputPath. Verify the active target and subtarget against the requested profile. Run one Unity process per target in isolated workspaces in CI. In the Editor require a matching active profile. Keep type trees enabled. Fail on unsuccessful BuildReport or missing output.
- Archive the complete runtime output with original names at ZIP root. Keep analysis reports, source paths and Nebula metadata outside the Unity directory. Use a stored ZIP for already compressed output initially. Measure transfer size, temporary disk usage and load time before tuning compression. Upload whole artifacts in 2.0. Defer differential delivery.
- Generate a player compatibility ID from a canonical build profile covering exact Unity version, target/subtarget, serialization schema, content-facing assemblies and rendering configuration. Share it through CI with player and publisher. Content-only changes retain the ID. A new component type, changed serialized layout or unsupported shader variant requires player qualification and a new ID. Record the source revision separately.
- Feed baseline content metadata into BuildPlayerOptions.previousBuildMetadataLocations for stripping. Maintain explicit preservation rules for supported future types and shader variants. Test post-ship updates with production stripping and URP on device. Reject unqualified profiles before upload. [Unity build and stripping guidance](https://docs.unity.com/en-us/engine/6000.7/manual/assets-and-media/assets-managing-runtime/content-directories/introduction)

## 3. Backend agreement

The companion Nebula repository contains `docs/Nebula-2.0-migration.md` and `docs/api-v2.md`. The backend team owns the ASP.NET Core implementation plan, OpenAPI, EF schema, storage and authorization. The Unity team owns the artifact producer and consumer. Agree on the following semantics before implementing either HTTP client. Route names below are proposals. Freeze exact names, enum casing, example JSON, errors and binary fixtures in one versioned backend contract.

| Operation under /api/v2 | Required behavior |
| --- | --- |
| Create draft for a container | Build all targets first. Declare release notes, one compatibility ID per target, byte lengths and digests. Return release ID and revision. Leave both channels unchanged |
| Upload artifact to draft | Stream bytes to private storage. Verify length and SHA-256, enforce limits and uniqueness per release and target. Identical retries succeed, conflicting bytes fail |
| Finalize release | Require every declared pair verified, seal artifacts and manifest. No automatic promotion |
| Promote a channel | Explicit Dev or Production selection of a sealed release with revision precondition, audit trail and permissions. Allow reselecting a previous compatible release |
| Read authorized catalog | Resolve channel and access groups server-side. Return one scoped snapshot with complete=true and exact compatible descriptors. Deny new opens for omitted entries without assuming why they disappeared |
| Request download by artifact ID | Recheck access, issue a short-lived scoped URL. Refresh expired grants without changing artifact identity |

The catalog scope carries channel, target and compatibilityId. Each item includes containerId, releaseId, version, artifactId, sha256 and byteLength. Keep format, catalog schema and Unity version in the build profile. Bound actual extracted bytes locally. Use Android, iOS, WebGL and VisionOS as provisional target strings. Use opaque IDs and stable wire targets independent of Unity enum names. Use UTC timestamps for display only. Derive local paths from validated digests. Never persist signed URLs. Authorize management separately from player reads and keep tokens out of logs. Require TLS for remote service calls.

Use idempotency keys for mutations. Reconcile interrupted uploads by querying draft state. Handle 401 with reauthentication, 403 with access invalidation, 409/412 with refresh and 429/5xx with bounded retries respecting Retry-After. Treat digest failure as corruption. Test a publication interrupted after the first platform. The current backend can assign both slots on first release creation in ManageController. Eliminate that behavior in v2.

The backend targets net9.0. The default CLI reported SDK 8.0.204 and runtime 8.0.4 during planning. The backend audit also found a user SDK 9.0.200 and a separate .NET 10 toolchain. Pin .NET 10 LTS, align ASP.NET Core, EF provider, CI and hosting, and validate fresh database creation without touching live data.

## 4. Runtime and ownership

Proposed public API sketch, subject to the lifetime prototype.

```csharp
await client.InitializeAsync(ct);
var catalog = await client.RefreshAsync(ct);
var installed = await client.InstallAsync(catalog.Get("showroom"), progress, ct);
await using var session = await client.OpenAsync(installed, ct);
await using var preview = await session.InstantiateAsync("chair", parent, ct);
await WaitForPreviewClosedAsync(ct);
```

The host supplies an authenticated session and owns the client. Initialize reads local state without network access. Refresh computes a diff without deleting anything. Install verifies and stages bytes. Open selects a validated directory. Offer typed LoadAsync<T> leases for non-instantiated use, per-item sync results, cancellation and progress. Define errors for missing keys, type mismatch, incompatibility, busy content, insufficient space, corruption and authorization. Keep Unity calls on the main thread.

1. Scope the v2 cache by endpoint, account, channel, target and compatibility ID beneath persistentDataPath, with a separate Editor root. Store immutable artifacts by digest, a small active index and a recoverable staging journal. Serialize writes per artifact and coalesce concurrent requests.
2. Stream to a temporary file without sending API credentials to storage. Resume only on a matching ETag and 206 response for the same artifact. Enforce independent byte, file count and expansion limits. Verify SHA-256 against authenticated metadata before extraction. Reject traversal, rooted paths, symlinks, duplicate or case-colliding names and invalid layouts. Extract to a sibling staging directory and preserve Unity output exactly. Recover abandoned writes on startup.
3. Register only a complete local directory via ContentLoadManager.RegisterContentDirectory. Resolve GetRootAssets<NebulaCatalog>(handle) and check identity, schema and keys. Unity searches directories in reverse registration order. Start with one active Nebula directory per process, shared across clients, and test collisions with host-registered content. Block conflicting opens until drained. Qualify simultaneous independent containers separately. [Unity loading rules](https://docs.unity.com/en-us/engine/6000.7/manual/assets-and-media/assets-managing-runtime/content-directories/load)
4. Track one underlying Loadable per entry with a reference count and shared in-flight load. Each caller gets an independent disposable lease. A cancelled waiter leaves other consumers intact. Release the Unity reference once after the final lease and any pending load complete. Keep instance leases until objects are destroyed. Reject new work while closing, drain instances and loads, then unregister. [Unity reference ownership](https://docs.unity.com/en-us/engine/6000.7/manual/assets-and-media/assets-managing-runtime/content-directories/references)
5. Download updates while old content is in use. Defer activation until idle, unregister old content, register and smoke-test the candidate, then atomically replace the index. On failure unregister the candidate. Keep previous bytes for recovery, reopening only if still authorized or explicitly promoted again. Keep one previous version within a configurable disk budget. Never evict active or staged content.
6. Permit cold offline use only within an agreed cached entitlement lifetime. Require online authorization until that policy exists. On logout or confirmed revocation deny new opens, drain and purge the affected scope. Never infer revocation from timeouts, partial pages or incompatible builds. Server promotion and local recovery must both honor access policy.

## 5. Editor experience

Extend the existing UI Toolkit window. **Content** lists definitions, keys, target and validation findings. **Analyze** links to [Unity Build Analysis](https://docs.unity.com/en-us/engine/6000.7/manual/building-and-publishing/build-analyze-builds/build-analysis-window-reference) and displays sizes and duplicate dependencies where reports support them. **Build** shows profile, compatibility and output. **Publish** shows draft completeness, transfer progress, channel differences and explicit promotion. Treat analysis data as optional. Keep the player independent of build history.

Persist job ID, target, draft ID and artifact digest across domain reloads. Resume by checking server state. Avoid replaying an uncertain publish. Add a CLI entry point using the same builder and validation as the window. Return nonzero on validation or build failure and emit a machine-readable artifact descriptor for CI.

## 6. Delivery sequence and acceptance

| Phase | Owner | Exit gate |
| --- | --- | --- |
| 0 Inventory and contract | Both | Choose first device, agree on target IDs, profile rules, entitlement policy and error fixtures. Backend confirms toolchain and isolated test storage |
| 1 Vertical slice | Unity, parallel with backend audit | Build prefab A, build stripped player, then build changed B. Serve ZIPs locally over HTTP. Install A, instantiate, release, activate B and reopen offline under a test grant. No source asset fallback |
| 2 Service and authoring | Backend and Editor in parallel | Contract tests pass against a disposable service. Two-target draft remains invisible until complete and promoted. Editor and CLI produce equivalent catalogs |
| 3 Runtime | Unity | Pass corruption, cancellation, crash recovery, concurrent lease, account switch, expired grant and old-version reselection tests |
| 4 Integrated sample | Both | Publish from Editor, sign in as tester and regular user, verify channel isolation, update a live preview after close and verify failed activation recovery |
| 5 Qualification and release | Both | Clean UPM consumer, production device builds, fresh backend deployment rehearsal, measured budgets and migration guide approved |

**Device matrix.** Start with Editor Play Mode and one native IL2CPP player. Qualify iOS, Android and visionOS individually with matching profiles, cold starts, memory pressure and repeated load/unload. Gate Web separately on downloaded files being synchronously accessible to Unity, persistence after browser restart and quota failure. A preloaded web demo alone does not qualify remote updates. Advertise only passing targets.

**Regression suite.** Keep tests under Assets/Tests outside Assets/Core. Port relevant cache, platform and HTTP tests. Add malformed ZIPs, truncated downloads, index write failures, conflicting catalogs, wrong target, missing types, shader stripping, unload during load and repeated disposal. Exercise real player builds separately from Edit Mode. Verify a clean project imports Samples~/MainSample through UPM by staging the current Samples/MainSample correctly. Ensure no test assemblies, management secrets, TMP, uGUI or Addressables dependency enters the SDK.

**Release checklist.** Record baseline and candidate transfer bytes, peak staging space, time to first instance, memory after repeated unload and failure counts by stage. Set budgets from the first device run. Correlate logs by release and artifact ID without credentials. Update README, AGENTS.md, changelog, sample and API migration examples. Remove old bundle APIs and obsolete preservation entries after replacements pass. Publish a 2.0 prerelease against isolated v2 storage, rehearse channel reselection, then tag 2.0.0 after the gates pass.

**Decisions before general availability.** Agree on offline grant duration, supported concurrent containers, retention and storage limits, and required launch platforms. Defer scene loading, cross-container sharing, delta downloads and background activation until the core workflow is proven.
