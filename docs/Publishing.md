# Publishing with Unity

[Quick start](../README.md) · [Runtime SDK](SDK.md) · [User-generated images](UGC.md)

## Project settings

Open **Edit → Project Settings → Nebula** to select a default runtime asset, test publishing connectivity, sign in through Content Workspace, manage staging preferences and inspect or trim the active target’s public Editor cache. A publishing URL override affects only Editor publishing. Player code needs an explicit reference to the runtime asset. The Editor stores the default asset GUID and preferences in ProjectSettings. Browser sessions stay in memory.

Match the [runtime compatibility version](SDK.md#runtime-settings) when building each target. The sample uses `sample-bundles`.

## Artist workspace

```mermaid
flowchart TD
    Build["Build each target"] --> Draft["Create a release draft"]
    Draft --> Files{"Any files missing?"}
    Files -->|Yes| Upload["Upload missing files"]
    Upload --> Verify["Confirm all files are verified"]
    Files -->|No| Verify
    Verify --> Finalize["Finalize release"]
    Finalize -->|Promote to Dev| Dev["Dev"]
    Finalize -->|Administrator promotes| Production["Production"]
```

Finalizing a release leaves both channels unchanged. The sample workflow promotes to Dev for testing before an administrator promotes the same release to Production.

1. Open **Nebula → Content Workspace**. Choose **New** and save a publication. Select a Nebula Settings asset for the project. Its HTTPS endpoint selects the deployment unless Project Settings specifies a publishing override. Each project has independent content and credentials.
2. Drag saved prefabs or other assets from the Project window. For a scene, create a **Nebula → Scene Reference** ScriptableObject and assign the scene there. Set a stable address such as `shapes/cube` and its Unity load key. Kind is an optional unstructured string. Tags are comma separated. Metadata uses one `key=value` pair per line. Group entries with the same permissions and release schedule in one container.
3. Preview, filter, validate and correct the publication locally. Set the profile's compatibility ID. The workspace builds the items and their shared dependencies together. Publication addresses, tags and metadata are frozen in the release map. Do not assign subjects with different access policies to the same container.
4. Sign in through the browser. Confirm the deployment and enter the displayed code there. Sign-out and domain reload discard the session. Choose an assigned container. Build the active target and import descriptors for any additional targets. Expand **Download sizes on an empty cache** to see each root and dependency cost. Shared downloads of at least 8 MiB per item are flagged for review. Review server changes to compare new file bytes with each active channel, then publish. These are comparison sizes. The server may also reuse files from other releases in the same container, target and compatibility profile. Dev and Production promotion are separate actions and require the corresponding permissions.
5. Keep `Library/Nebula/Workspace` and `Library/Nebula/Jobs` to resume interrupted publishing. Change projects or credentials only after reconciling outstanding work. To add custom local validation, previews or kind suggestions, derive from `PublicationExtension` and call `PublicationExtensions.Register` from an Editor assembly.

## Publishing permissions

Choose **Public** or **Protected** for each container in the server console. Public Production content is available to App keys. Use Protected for content that requires an entitlement. The Unity workspace publishes to existing containers and leaves visibility unchanged. Trusted management tools can update it with `PUT /api/containers/{id}/visibility`.

An Artist signs in with a User session. A Publishing key has kind `Publishing`, prefix `pub_` and subject `publishing:<id>`. Check `IdentityView.CanPublishTo(containerId, permission)`. Either `allContainers` covers current and future containers or `containerIds` lists individual assignments. Scope still requires the action permission. Administrator sessions receive `administrator` and can promote Production. Tester grants Dev read eligibility subject to content access.

Issue Publishing or Integration keys with a lifetime of 1–365 days and exactly one scope, either `"allContainers":true` or a list of 1–100 container IDs. For example, a build credential for one container uses

```json
{"kind":"Publishing","name":"Gallery CI","lifetimeDays":90,"containerIds":["gallery"]}
```

Keep these keys outside the Unity project. Publishing credentials publish and promote Dev. The game backend uses Integration credentials for delegated access.

## Automated publishing

1. Use a saved `NebulaPublication` with stable addresses. Use a different main asset for each address.
2. Select the corresponding build profile. Share a player compatibility ID across the build and runtime configuration. Change it when serialized layouts, Unity versions, target profiles or supported shaders become incompatible. Qualify runtime types and shader stripping on the target player before promotion.
3. In an Editor-only assembly use the following workflow. Read the Publishing key from a CI secret with access to the selected container.

```csharp
using Nebula.Editor;
using Nebula.Shared;
using UnityEditor;

var artifact = BundleBuilder.Build(publication,
    EditorUserBuildSettings.activeBuildTarget, "gallery-player-7");
var publisher = NebulaPublisher.FromPublishingKey(endpoint, publishingKey);
var release = await publisher.PublishAsync(publication.ContainerId,
    new[] { artifact }, "Updated shapes", progress, ct);
await release.PromoteAsync(Channel.Dev, ct);
```

Here `progress` is an optional `IProgress<float>`. Finalization leaves both channels unchanged. To promote after testing, sign in as an Administrator and call `await new NebulaPublisher(adminApi).PromoteAsync(containerId, releaseId, Channel.Production, ct)`. Re-select a previous finalized release for rollback. Review the current channel if another publisher changed it.

For multiple targets build each in its own workspace using Unity batch mode. Run against a checkout not already open in the Editor.

```sh
Unity -batchmode -quit -projectPath "$WORKSPACE" -buildTarget Android \
  -executeMethod Nebula.Editor.BundleBuilder.BuildFromCommandLine \
  -nebulaPublication Assets/Gallery/Publication.asset -nebulaCompatibility gallery-player-7
```

The log reports `NEBULA_ARTIFACT=<path>`. Transfer `artifact.json` and all adjacent `<sha256>.zip` files together. Load all descriptors with `StagedArtifact.Load(path)` and pass the resulting array to one `PublishAsync` call. Supply exactly one descriptor per target. The builder opens the built files and loads each root as its declared Unity type before staging. The publisher verifies all ZIPs before creating the draft. It uploads only pending files and explicitly finalizes even if every artifact was reused.

After an interruption keep `Library/Nebula/Jobs`, the ZIPs and descriptors. Repeat the same call with the original identity, artifacts and notes to reconcile the draft and resume safely. A completed publication removes its checkpoint. Calling again after success creates a new release. Changing the notes or artifacts starts a separate job. Never repurpose a saved job for a different identity.

## Local HTTPS in the Editor

If Unity reports an SSL CA error even though your system trusts the local server, verify the certificate from your own Nebula deployment. From the Unity project root with the backend in a sibling Nebula checkout, run

```sh
mkdir -p Library/Nebula
openssl x509 -in ../Nebula/.nebula-local/localhost.crt -outform DER -out Library/Nebula/localhost-8443.cer
```

The Editor accepts only that exact certificate for Nebula requests to `https://localhost:8443` while the file is present. Repeat after rotating the certificate or clearing Library. Remove the file to restore default validation. Players use normal certificate validation.

## Local verification

Run `unity command test run --mode editor --filter Nebula.Tests --filter-type Assembly --include-explicit true --async-tests true` and poll `unity command test status --id <operation-id>`. The explicit round trip uses an installed target module and enters Play Mode.

The `Nebula.Tests` Edit Mode assembly includes a contract fixture exported by the backend, app-key access through a fake transport, rollback, integrity and extraction checks, interrupted publishing and lease tests. Enable explicit tests with an installed supported target to build, archive and install real AssetBundles, remove the source prefabs, then enter Play Mode and instantiate from the installed bytes. These tests use no live credentials. Before release, separately test the deployed HTTPS endpoint, Azure grants, CORS on WebGL, device storage limits and stripped players.
