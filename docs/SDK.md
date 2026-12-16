# Unity runtime SDK

[Quick start](../README.md) · [Publishing](Publishing.md) · [User-generated images](UGC.md)

## Load your first prefab

The following code runs in a player or Play Mode. Create a **Nebula → Create Settings** asset and pass it to the client. Set the HTTPS endpoint, public App key and content compatibility version. The target follows the active Android, iOS, WebGL or VisionOS profile.

```csharp
using System.Threading;
using System.Threading.Tasks;
using Nebula.Shared;
using Nebula.Runtime;

public static class StorePreview
{
    public static async Task ShowAsync(NebulaSettings settings,
        Task previewClosed, CancellationToken ct)
    {
        using var client = NebulaClient.Create(settings);
        await using var cube = await client.InstantiateAsync("shapes/cube", ct: ct);
        // cube.Value is the instantiated GameObject.
        await previewClosed;
    }
}
```

For normal gameplay keep one client for each active identity and call it on Unity's main thread. The SDK initializes on first use. Call `await client.InitializeAsync(ct)` to read public installations before a network request. With an app key this also works on a cold offline start. Public offline content can outlive key expiry or revocation while offline. After an authoritative removal, a new acquisition is denied. Built-in account sessions and delegated clients need a live identity. Embedded players can restore previously verified public installations as described below. Protected opens check the server. Never rely on app keys or cached files as a purchase boundary.

## Runtime settings

Set the HTTPS base URL in Nebula Settings. The runtime and Editor both accept `https://localhost:8443` or `https://localhost:8443/api`. For embedded hosts use `https://example.com/nebula` or `https://example.com/nebula/api`. Remove any version suffix from saved URLs. Changing the API endpoint starts a separate local cache.

**Content Compatibility Version** is the exact compatibility ID sent to Nebula. New assets start at `1`. The sample keeps `sample-bundles`. Change it when existing bundles become incompatible, then publish for the new version. Existing staging sessions retain their chosen override. The target follows Unity’s active build profile.

Use `NebulaClient.Create(settings, session)` with a dedicated authenticated NebulaApi for the same endpoint to override the public key. Only Production allows App keys. The key is readable in assets and builds. Leave it empty in public samples and supply it at runtime. Never serialize private credentials.

## Discover, download and retain

For one address, pass a string directly to `GetDownloadSizeAsync`, `DownloadAsync` or `RetainAsync`. Loading automatically downloads missing content. For example, a prefab browser can pass the selected `ContentInfo` from `Find` or `ResolveAsync(...).Found` directly to a preview method.

```csharp
async Task PreviewAsync(ContentInfo selected, Task previewClosed, CancellationToken ct)
{
    await using var instance = await selected.InstantiateAsync(ct: ct);
    await previewClosed;
}
```

Use `selected.LoadAsync<T>()` for data and `selected.AcquireAsync()` for a reusable handle. Dispose each with `await using`. If a refresh replaces the selected release, pick a fresh result before opening it. Use the address-based client methods to follow the current release automatically.

For a group of assets, pass their addresses together so shared downloads count once.

```csharp
await client.RefreshAsync(ct);
var items = client.Find(kind: "Prefab", tag: "sample");
var addresses = new[] { "shapes/cube", "shapes/cylinder" };
long bytes = await client.GetDownloadSizeAsync(addresses, ct);
await client.DownloadAsync(addresses, ct: ct);
await client.RetainAsync("favorites", addresses, ct: ct);
await client.RetainAsync("preview", new[] { addresses[0] }, System.DateTimeOffset.UtcNow.AddDays(1), ct);
await client.ReleaseRetentionAsync("favorites", ct);
await client.TrimAsync(removeAllUnpinned: true, ct: ct);
```

An address is stable within a project. Each address selects one root AssetBundle and an ordered dependency list for the requested target. For example, downloading the sample sphere leaves cube and cylinder untouched. Cube and cylinder reuse their common material. Download estimates count each missing ZIP digest once, even when several artifacts share it. The offline index keeps each logical artifact. Use `client.IsInstalled(address)` for a quick local check. The SDK verifies the ZIP before mounting, including after a cold start. `await client.ResolveAsync(addresses, ct)` performs a fresh lookup in pages of up to 256 distinct addresses and returns `Found`, `Missing`, `DownloadBytes` and `PackageBytes`. A hidden item and an absent item both appear in `Missing`. A partial lookup never removes cached packages based on missing addresses. Refresh the full catalog to reconcile removals. The convenience calls require a complete match. When a container changes release between pages, resolution retries the entire request up to twice. A failed attempt leaves the previous lookup intact. A local plan spanning multiple revisions of one container requires fresh resolution.

`client.Catalog` exposes the last complete snapshot or the public local index at startup. A batch or individual lookup cannot replace the discovery snapshot. `RefreshAsync` supports ETags, removals and downgrades. Incomplete responses and connection failures leave the last good snapshot intact. Explicit denials invalidate access. Kind and tag filtering is case-sensitive and optional. A `KindMap<TEnum>` lets an application map enum values to stable wire strings explicitly.

A validated resolution page that reports protected access immediately invalidates the corresponding public installations, even if a subsequent page fails. Missing addresses alone do not revoke access. Clients sharing a cache can continue using an older public revision while its leases drain. Only the currently observed revision can replace the offline pointer. A newly promoted rollback is authoritative. Refreshing a container name or metadata updates matching offline entries without downloading files.

If a promotion retires an artifact during download, the server returns `409 staleArtifact`. Refresh the catalog and retry by address. Existing offline installations remain available. On a public grant denial the client checks the complete catalog to confirm the scope of the denial. If that check fails, the affected container loses offline access. Releases without addresses are excluded from discovery and new publications require at least one entry.

Retention covers the selected roots and every transitive dependency. Reuse a name to replace its set. Release a name to remove one reason to keep the ZIP. Pins survive client restarts and may have an expiry. A package stays pinned as long as any reason remains. `CacheBudgetBytes` defaults to 1 GiB per scope. The cache favors expired and least recently used unpinned archives. It preserves live leases and reports `InsufficientStorageException` with required and available bytes when space is insufficient. The budget includes stored ZIPs, in-flight reservations and active expanded directories. The SDK checks the expanded size before extraction. Overlapping leases share the verified open directory. Once the last lease closes, the next open checks SHA-256 again on the same stream used to extract the archive. Limits are 2 GiB compressed, 4 GiB extracted and one member named `content` per archive. ZIPs live under `Library/Nebula/Cache` in the Editor or `persistentDataPath/Nebula` in a player. Endpoint, identity, channel, target and compatibility ID partition the cache. Staging and index replacement are atomic. Startup removes abandoned work. Storage requests omit API credentials and can obtain a fresh grant after expiry. Interrupted downloads restart from byte zero.

### Download limits and retries

By default, batch downloads process up to four addresses concurrently, preserving dependency order per address. The 30-second timeout limits API attempts and idle time on each bundle transfer. Transient reads, resolve calls, grant requests and interrupted bundle transfers retry up to three times with jittered exponential backoff. Long Retry-After delays over 30 seconds return control to the caller. A failed transfer requests a fresh grant and restarts that ZIP only. Cancellation interrupts backoff. After exhausting retries, call the same operation again when connected. Verified files remain reusable. Set Retry Attempts to zero to disable transient retries. Logging defaults to Warnings. Verbose adds request methods without URLs or credentials.

## Typed assets, scenes and updates

```csharp
await using var asset = await client.LoadAsync<MyItemDefinition>("items/example", ct);
await using var scene = await client.LoadAsync<Nebula.Shared.NebulaSceneReference>("scenes/gallery", ct);
var path = scene.Value.ScenePath; // Pass this to SceneManager.LoadSceneAsync when ready.
// Use the application's scene system. Keep scene alive until unload completes.
```

Use a ScriptableObject such as your own `MyItemDefinition` as a root to bring along its ordinary Unity dependencies. Use `await client.AcquireAsync(address, ct)` to hold all required bundles and inspect its `Info` before calling `LoadAsync<T>` or `InstantiateAsync` on the handle. `await client.PreloadAsync<T>(addresses, ct)` returns a disposable group indexed by address. Keep the leases alive while using their objects. Dispose instance and asset leases before the parent handle. The SDK never changes scenes.

The runtime mounts dependencies first and pools bundles by SHA-256 across live sessions. Releasing a root keeps any dependencies used by other sessions alive. An update can download while old objects are active. The builder includes source dependency fingerprints in root names and fingerprints shared assets independently. Updated and old objects can coexist until their leases drain. Rebuild older content if Unity rejects a conflicting internal name. Closing a session waits for its outstanding leases and releases bundles in reverse order.

`client.Catalog` and the result of `await client.GetContainerAsync(containerId, ct)` are keyed by address. Each value describes one item. Addressless releases require rebuilding. Only public Production items with every required archive present are available after an offline restart.

## Delivery model

Two prefabs can share a material in the same container. In this example, the player requests the sphere first and the cube second.

```mermaid
flowchart LR
    Sphere["shapes/sphere"] --> S["Sphere bundle"]
    Sphere --> M["Shared material"]
    Cube["shapes/cube"] --> C["Cube bundle"]
    Cube -.->|Reuse cached file| M
```

The first request downloads the sphere and material. The second downloads only the cube while the material remains cached. Other items in the container stay on the server.

A container controls authorization and promotion. It can contain up to 512 items. A publication assigns each main asset one address. Unity builds the roots together using LZ4. The builder groups shared project assets under `Assets/` by the exact set of roots referencing them. Built-in and package dependencies are left to Unity. Ordinary references to other roots also become dependencies. Unity’s manifest determines the actual transitive closure. Circular bundle references fail the build. Scene references include an additional scene bundle. Use a scene reference as a publication root.

Each target descriptor lists the files and address bindings. Each file has an independent digest, byte length, grant and upload checkpoint. Shared bytes are reused inside a cache scope. The server receives a single draft with all targets. The draft must fit 2 MiB including the bindings. Keep the same address map across targets and rebuild when the source dependencies change.

## Public App keys

Sign in as an Administrator at `/Administrator`. To issue an App key through the API, send an authenticated `POST /api/credentials` with a fresh UUID in `Idempotency-Key`.

```json
{"kind":"App","name":"Gallery previews"}
```

Save the returned key once. Every App key reads all current and future public Production containers. Omit both scope fields. An empty `containerIds` array on an App identity is expected. Anyone who extracts the key can read the same content. Use Protected containers and server-verified entitlements for purchases.

## Signed-in players

```csharp
using Nebula.Shared;
using Nebula.Runtime;

var api = await NebulaApi.LoginAsync(endpoint, email, password, authenticatorCode, ct);
using var client = new NebulaClient(api, "gallery-player-7");
var identity = await api.MeAsync(ct);
var features = await api.CapabilitiesAsync(ct);
var entries = await client.RefreshAsync(ct);
```

The client refreshes an active user session close to expiry within the server's refresh window. If the session has already expired, authenticate again and create a fresh client. Dispose open leases, sessions and the old client when switching accounts. A `NebulaException` provides `Status`, `Code`, `Detail`, `TraceId`, `Retryable`, `RetryAfterSeconds` and `MissingTargets`. Do not log request headers, tokens or download URLs.

## Embedded game accounts

When the host mounts Nebula at `/nebula`, use the HTTPS base ending in `/nebula/api`. Supply the exact stable subject that the host maps to this account. Generate a random 32-byte secret once per player and keep it in platform secure storage. Do not derive it from a bearer token, store it in settings or reuse it between accounts.

```csharp
var api = NebulaApi.ForPlayer(settings.Endpoint, subject, cacheSecret, getBearerAsync);
using var bundles = NebulaClient.Create(settings, api);
using var images = NebulaUgcClient.Create(settings, api);
await bundles.InitializeAsync(ct);
```

`getBearerAsync` is a `Func<CancellationToken, Task<string>>` returning the current raw token. The game owns token renewal. The SDK asks for the token on each API attempt and checks a new token against the expected Player identity using `/me` before using that same token for the request. A 401 invalidates the remembered verification. Refresh credentials in the host and retry deliberately. Mutations are never automatically replayed on an authentication failure. Only the API receives the bearer. ZIP transfers use separate download grants.

```mermaid
flowchart TD
    Start["Initialize bundle client"] --> Proof{"Matching local player proof?"}
    Proof -->|Yes| Restore["Restore public Production installs"]
    Proof -->|No| Verify["Verify player online"]
    Verify -->|Match| Save["Save local proof"]
    Save --> Restore
    Verify -->|Mismatch| Stop["Stop and check the account"]
```

A successful first initialization writes a keyed proof scoped to the endpoint, account and secret. Later startups can restore public Production installations without requesting a token. Protected content still needs online authorization. Losing the secret requires fresh verification and makes earlier image cache files unreadable.

Cancel and await outstanding work, release leases and dispose both clients on logout. Create a new API and new clients for a different account. Never switch subjects by changing a callback on an existing client. The host must select the correct account and secret before offline use. A detected token mismatch blocks further use of that API instance.

## Delegated access

If the game already has accounts, its trusted application backend can verify purchases and exchange an **Integration** credential for a short-lived production grant through `POST /api/grants`. Only send the resulting access token to the authorized player. Construct `new NebulaClient(new NebulaApi(endpoint, accessToken), compatibilityId)`. Obtain fresh grants through the application when needed. Never embed Integration credentials or rely on client-provided inventory. Production updates and previews with an App key remain separate from this flow.
