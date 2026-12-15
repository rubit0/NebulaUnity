# Nebula 2.0 for Unity

Install `com.studio-delatorre.nebula` from `Assets/Core` in a Unity 6000.7.0f1 or newer project. Enable the v2 publication service. Start with one target, a container, one catalog and one prefab. The existing Assets Manager window and Main Sample use the legacy AssetBundle service. V2 has separate namespaces, storage and credentials.

## Public updates and store previews

An administrator creates an **App** credential with `POST /api/v2/credentials` using an authenticated admin session, a new UUID in `Idempotency-Key`, and a JSON body like this one. Replace the ID with the container's actual ID.

```json
{"kind":"App","name":"Gallery previews","containerIds":["gallery"]}
```

Save the returned `key`. Only include containers whose access group lists are empty. This key is safe to distribute only for content intended to be public. Anyone who extracts it can read the same Production assets. Publish product previews here. Use authenticated access groups and server-verified entitlements for purchases. Never ship service, publisher or administrator credentials.

The following code runs in a player or Play Mode. Supply your HTTPS base URL, app key and the same compatibility ID used to build the content. The target follows the active Android, iOS, WebGL or VisionOS profile.

```csharp
using System.Threading;
using System.Threading.Tasks;
using Nebula.Runtime.V2;

public static class StorePreview
{
    public static async Task ShowAsync(string endpoint, string appKey,
        Task previewClosed, CancellationToken ct)
    {
        using var client = new NebulaClient(endpoint, appKey, "gallery-player-7");
        await using var chair = await client.InstantiateAsync("decor/chair", ct: ct);
        // chair.Value is the instantiated GameObject.
        await previewClosed;
    }
}
```

For normal gameplay keep one client for each active identity and call it on Unity's main thread. The SDK initializes on first use. Call `await client.InitializeAsync(ct)` to read public installations before a network request. With an app key this also works on a cold offline start. Public offline content can outlive key expiry or revocation while offline. After an authoritative removal, a new acquisition is denied. Account-bound and delegated clients need a live identity. Protected opens check the server. Never rely on app keys or cached files as a purchase boundary.

## Discover, download and retain

```csharp
await client.RefreshAsync(ct);
var items = client.Find(kind: "Decor", tag: "wood");
var room = new[] { "decor/chair", "decor/table" };
long bytes = await client.GetDownloadSizeAsync(room, ct);
await client.DownloadAsync(room, ct: ct);
await client.RetainAsync("living-room", room, ct: ct);
await client.RetainAsync("preview", new[] { room[0] }, System.DateTimeOffset.UtcNow.AddDays(1), ct);
await client.ReleaseRetentionAsync("living-room", ct);
await client.TrimAsync(removeAllUnpinned: true, ct: ct);
```

An address is stable within a project. Several entries can share one package. Downloading one entry fetches the complete ZIP for its container. Download estimates count each missing ZIP digest once, even when several artifacts share it. The offline index keeps each logical artifact. Use `client.IsInstalled(address)` for a quick local check. The SDK verifies the ZIP before mounting, including after a cold start. `await client.ResolveAsync(addresses, ct)` performs a fresh lookup for 1–256 addresses and returns `Found`, `Missing`, `DownloadBytes` and `PackageBytes`. A hidden item and an absent item both appear in `Missing`. A partial lookup never removes cached packages based on missing addresses. Refresh the full catalog to reconcile removals. The convenience calls require a complete match.

`client.Catalog` exposes the last complete snapshot or the public local index at startup. A batch or individual lookup cannot replace the discovery snapshot. `RefreshAsync` supports ETags, removals and downgrades. Incomplete responses and connection failures leave the last good snapshot intact. Explicit denials invalidate access. Kind and tag filtering is case-sensitive and optional. A `KindMap<TEnum>` lets an application map enum values to stable wire strings explicitly.

Retention is per package. Reuse a name to replace its set. Release a name to remove one reason to keep the ZIP. Pins survive client restarts and may have an expiry. A package stays pinned as long as any reason remains. `CacheBudgetBytes` defaults to 8 GiB per scope. The cache favors expired and least recently used unpinned archives. It preserves live leases and reports `InsufficientStorageException` with required and available bytes when space is insufficient. The budget includes stored ZIPs, in-flight reservations and active expanded directories. The SDK checks the expanded size before extraction. Overlapping leases share the verified open directory. Once the last lease closes, the next open checks SHA-256 again on the same stream used to extract the archive. Limits are 2 GiB compressed, 4 GiB extracted and 16,384 files. ZIPs live under `Library/Nebula/V2/Cache` in the Editor or `persistentDataPath/Nebula/V2` in a player. Endpoint, identity, channel, target and compatibility ID partition the cache. Staging and index replacement are atomic. Startup removes abandoned work. Storage requests omit API credentials and can obtain a fresh grant after expiry. Interrupted downloads restart from byte zero.

## Typed assets, scenes and updates

```csharp
await using var asset = await client.LoadAsync<MyItemDefinition>("items/chair", ct);
await using var scene = await client.LoadAsync<Nebula.Shared.V2.NebulaSceneReference>("rooms/gallery", ct);
var sceneId = scene.Value.Scene;
// Use the application's scene system. Keep scene alive until unload completes.
```

Use a ScriptableObject such as your own `MyItemDefinition` as a root to bring along its ordinary Unity dependencies. Use `await client.AcquireAsync(address, ct)` to hold a directory and inspect its `Info` before calling `LoadAsync<T>` or `InstantiateAsync` on the handle. `await client.PreloadAsync<T>(addresses, ct)` returns a disposable group indexed by address. Keep the leases alive while using their objects. Dispose instance and asset leases before the parent handle. The SDK never changes scenes.

Several distinct containers can be open at once. Simultaneous sessions for the same package share one Unity registration and each loaded object is reference counted. Two containers exporting the same Unity object cannot be open together. Package overlapping scenes or objects under one owner. An update can download while old objects are active. **Drain the old revision's leases before opening the new one.** Opening conflicting revisions early raises an exception. Session disposal waits for outstanding leases before unregistering and removing transient extraction files.

Addressless v2 releases still support `var item = await client.GetAsync(containerId, ct)`, `var installed = await item.InstallAsync(ct: ct)`, `await using var session = await installed.OpenAsync(ct)` and `await using var chair = await session.InstantiateAsync("chair", ct: ct)`. Use a catalog entry from `client.Catalog` for public offline access.

## Signed-in players

```csharp
using Nebula.Shared.V2;
using Nebula.Runtime.V2;

var api = await NebulaApi.LoginAsync(endpoint, email, password, authenticatorCode, ct);
using var client = new NebulaClient(api, "gallery-player-7");
var identity = await api.MeAsync(ct);
var features = await api.CapabilitiesAsync(ct);
var entries = await client.RefreshAsync(ct);
```

The client refreshes an active user session close to expiry within the server's refresh window. If the session has already expired, authenticate again and create a fresh client. Dispose open leases, sessions and the old client when switching accounts. A `NebulaException` provides `Status`, `Code`, `Detail`, `TraceId`, `Retryable`, `RetryAfterSeconds` and `MissingTargets`. Do not log request headers, tokens or download URLs.

## Delegated access

If the game already has accounts, its trusted application backend can verify purchases and exchange an **Integration** credential for a short-lived production grant through `POST /api/v2/grants`. Only send the resulting access token to the authorized player. Construct `new NebulaClient(new NebulaApi(endpoint, accessToken), compatibilityId)`. Obtain fresh grants through the application when needed. Never embed Integration credentials or rely on client-provided inventory. Production updates and previews with an App key remain separate from this flow.

## Artist workspace

1. Open **Nebula → Content Workspace**. Choose **New** and save a publication. Select a Nebula Settings asset for the project. Its HTTPS endpoint selects the deployment. Each project has independent content and credentials.
2. Drag saved prefabs or other assets from the Project window. For a scene, create a **Nebula → Scene Reference** ScriptableObject and assign the scene there. Set a stable address such as `decor/chair` and its Unity load key. Kind is an optional unstructured string. Tags are comma separated. Metadata uses one `key=value` pair per line. Use a single package only for entries sharing update and permission boundaries.
3. Preview, filter, validate and correct the publication locally. Set the profile's compatibility ID. The workspace generates a sibling catalog containing only loadable references. Publication addresses, tags and metadata are frozen in the release map. Do not assign subjects with different access policies to the same container.
4. Sign in through the browser. Confirm the deployment and enter the displayed code there. Sign-out and domain reload discard the session. Choose an assigned container. Build the active target and import descriptors for any additional targets. Review the byte sizes and channel impact, then publish. Dev and Production promotion are separate actions and require the corresponding permissions.
5. Keep `Library/Nebula/V2/Workspace` and `Library/Nebula/V2/Jobs` to resume interrupted publishing. Change projects or credentials only after reconciling outstanding work. To add custom local validation, previews or kind suggestions, derive from `PublicationExtension` and call `PublicationExtensions.Register` from an Editor assembly.

## Build and publish

1. Use a saved `NebulaPublication` with stable addresses. For older addressless content the builder also accepts a **Nebula → Content Catalog** asset with a container ID and saved loadable references. A catalog is the sole root of each Content Directory.
2. Select the corresponding build profile. Share a player compatibility ID across the build and runtime configuration. Change it when serialized layouts, Unity versions, target profiles or supported shaders become incompatible. Qualify runtime types and shader stripping on the target player before promotion.
3. In an Editor-only assembly use the following workflow. Read the Service key from a CI secret or equivalent out-of-project store. It must include this container. Service keys publish and promote to Dev. A human admin explicitly promotes to Production.

```csharp
using Nebula.Editor.V2;
using Nebula.Shared.V2;
using UnityEditor;

var artifact = ContentDirectoryBuilder.Build(publication,
    EditorUserBuildSettings.activeBuildTarget, "gallery-player-7");
var publisher = new NebulaPublisher(new NebulaApi(endpoint, serviceKey));
var release = await publisher.PublishAsync(publication.ContainerId,
    new[] { artifact }, "New chair", progress, ct);
await release.PromoteAsync(Channel.Dev, ct);
```

Here `progress` is an optional `IProgress<float>`. Finalization leaves both channels unchanged. To promote after testing, sign in as an admin and call `await new NebulaPublisher(adminApi).PromoteAsync(containerId, releaseId, Channel.Production, ct)`. Re-select a previous finalized release for rollback. Review the current channel if another publisher changed it.

For multiple targets build each in its own workspace using Unity batch mode. Run against a checkout not already open in the Editor.

```sh
Unity -batchmode -quit -projectPath "$WORKSPACE" -buildTarget Android \
  -executeMethod Nebula.Editor.V2.ContentDirectoryBuilder.BuildFromCommandLine \
  -nebulaCatalog Assets/Gallery/Publication.asset -nebulaCompatibility gallery-player-7
```

The log reports `NEBULA_ARTIFACT=<path>`. Transfer `artifact.json` and adjacent `content.zip` together. Load all descriptors with `StagedArtifact.Load(path)` and pass the resulting array to one `PublishAsync` call. Supply exactly one artifact per target. The publisher verifies all ZIPs before creating the draft.

After an interruption keep `Library/Nebula/V2/Jobs`, the ZIPs and descriptors. Repeat the same call with the original identity, artifacts and notes to reconcile the draft and resume safely. A completed publication removes its checkpoint. Calling again after success creates a new release. Changing the notes or artifacts starts a separate job. Never repurpose a saved job for a different identity.

## Local verification

The `Nebula.Tests` Edit Mode assembly includes a contract fixture exported by the backend, app-key access through a fake transport, rollback, integrity and extraction checks, interrupted publishing and lease tests. Enable explicit tests with an installed supported target to build, archive and install a real Content Directory, remove the source prefab, then enter Play Mode and instantiate from the installed bytes. These tests use no live credentials. Before release, separately test the deployed HTTPS endpoint, Azure grants, CORS on WebGL, device storage limits and stripped players.
