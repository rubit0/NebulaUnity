# User-generated images

[Quick start](../README.md) · [Runtime SDK](SDK.md) · [Publishing](Publishing.md)

Each image has a stable ID, a PNG and an opaque metadata string. The application stores IDs in its inventory, decides who owns each item and chooses how to render it.

## From creation to sharing

```mermaid
flowchart TD
    Upload["Upload image"] -->|Save privately| Private["Private"]
    Upload -->|Request sharing| Policy{"Server policy"}
    Private -->|Share later| Policy
    Policy -->|Manual or external| Pending["Pending review"]
    Policy -->|Automatic| Access{"Requested visibility"}
    Pending -->|Approved| Access
    Access --> Unlisted["Unlisted"]
    Access --> Published["Published by default"]
```

Only the creator can read Private and Pending images. **Unlisted** keeps access limited to the creator and authorized viewers. **Published** allows public access by ID. An image can go straight to Unlisted without ever becoming public.

## Application responsibilities

When access ends, replace any displayed content with a local fallback and release its texture. Keep purchase history for support and refunds. Never execute metadata, treat it as untrusted display data and validate any references against the application's own allowlist. Do not rely on cache deletion to recall content already copied by users.

## Unity API

Use one `NebulaUgcClient` per credential on the Unity main thread. This service is independent of the AssetBundle target, compatibility version, container and release channel. The game shares image IDs through its own social or inventory API. There is no anonymous directory of user uploads.

```csharp
using Nebula.Runtime;
using Nebula.Shared;

// Obtain a short-lived UGC grant from the application's trusted server.
var session = new NebulaApi(settings.Endpoint, grantToken);
using var images = NebulaUgcClient.Create(settings, session);
images.Unavailable += ReplaceWithFallback;

// Save this ID alongside the pending upload. Reuse it with the same bytes on retry.
var requestId = System.Guid.NewGuid();
// Requests public sharing. Use Private for a draft.
var submission = await images.UploadAsync(png, metadata, requestId, ct);
var imageId = submission.Id;
```

Upload accepts a non-interlaced, 8-bit RGB or RGBA PNG up to 1024 × 1024 and 1 MiB. Metadata is an opaque string of up to 4096 UTF-8 bytes without NUL. The backend validates and normalizes the PNG, so its digest and byte count may change. The client returns the submitted ID and initial state. Store the ID in application data. Upload retries are explicit because the caller must retain the original request ID and payload until the outcome is known.

A signed-in User or delegated creator can upload. `NebulaUgcClient.Create(settings)` uses the public App key for published images. Issue delegated tokens and review images **only on trusted servers**. Never ship Integration keys in a game. Published images can be read by all App keys with the ID. Use Unlisted for entitlement-only sharing. A trusted server verifies ownership before granting access to specific unlisted IDs. A revoked image cannot be restored.

```csharp
// Keep the client and event subscription alive for as long as the image is in use.
var check = await images.CheckAsync(new[] { imageId }, ct);
if (check.Items.Length == 1 && check.Items[0].OfflineUntil.HasValue)
{
    var download = await images.DownloadAsync(imageId, ct);
    ApplyImage(download.Png, download.Item.Metadata);
}
```

The game decodes the PNG and owns any Unity textures it creates. When the game stops displaying an image, call `images.Forget(imageId)` after its final use. The SDK keeps no texture references.

## Visibility and reporting

**UploadAsync and ShareAsync request Published visibility by default.** Automatic sharing makes validated images public immediately. Manual and External policies keep them Pending until approved. For restricted content, explicitly pass `UgcVisibility.Unlisted`, including when retrying an upload originally sent as Unlisted.

Choose Private to save a design without submitting it for moderation. To submit later, use the creator’s upload-enabled session and current revision.

```csharp
var draft = await images.UploadAsync(png, metadata, requestId, UgcVisibility.Private, ct);
var receipt = await images.ShareAsync(draft.Id, draft.Revision, ct: ct);
```

Only Private images can be shared this way. Choose Unlisted for limited access or Published for public access. Keep visibility unchanged when retrying an upload. The server applies its Manual, Automatic or External policy. Read the returned state before displaying a success message. Pending means review is outstanding. On a conflict or uncertain sharing outcome, check the ID again before retrying. Offline snapshots can show an earlier state.

A signed-in user or delegated viewer can report another creator’s readable image. App keys cannot report. Choose Inappropriate, Harassment, Copyright, Spam or Other.

```csharp
await images.ReportAsync(imageId, UgcReportReason.Spam, ct);
```

Duplicate reports also succeed. Acceptance acknowledges receipt only. Clients learn of access changes through the normal synchronization flow. Moderation decisions remain on trusted servers.

## Withdrawal and offline handling

Suspension temporarily blocks access. Revocation is permanent. The game should replace an active image whenever access ends, even if the server keeps the reason private.

```mermaid
flowchart TD
    Sync["Sync active images"] -->|Access confirmed| Keep["Keep displaying"]
    Sync -->|Missing or denied| Lost["Unavailable event"]
    Sync -->|Network failure| Lease{"Lease still valid?"}
    Lease -->|Yes| Keep
    Lease -->|No| Lost
    Expire["Local expiry check"] -->|Deadline reached| Lost
    Lost --> Fallback["Show fallback and release texture"]
```

- Call `await images.SyncAsync(ct)` when reconnecting, on resume and periodically while online. It checks active IDs in groups of 100 without reloading pixels. Use `CheckAsync` for up to 100 known IDs, including after a restart. Missing IDs include unavailable, unauthorized and unknown items. Only the creator can download Private or Pending images. Check and download responses authorize offline access until the returned deadline. Upload and sharing receipts never grant offline access.
- Call `images.Expire()` periodically even offline. The synchronous `Unavailable` event identifies active images that should be replaced. No background poll or push subscription is installed. While offline the client cannot learn about a new withdrawal until it reconnects or its existing lease expires.
- `images.ReadOffline(id)` returns a verified cached download or null. A successful download saves the server deadline for up to 24 hours, capped by delegated grant expiry. Synchronization renews active access in memory. Download again to refresh the persisted deadline. Ordinary credentials use separate caches. With [embedded player accounts](SDK.md#embedded-game-accounts), the endpoint, subject and secure player secret scope the cache and authenticate the descriptor independently of bearer rotation. The same player can call `ReadOffline` without fetching a bearer until the saved deadline. Rotation never extends that deadline. Local time and local storage are client-controlled, so this is a cooperative offline policy.
- Network failures preserve valid leases. Missing IDs, denied reads and expiry invalidate local access. Handle authorization failures by obtaining a new grant. On sign-out cancel and await outstanding operations, remove displayed images, call `images.Clear()` and dispose the client. Disposal alone preserves the offline cache.
- A separate disk pool evicts the oldest saved PNGs first across credentials. The factory uses the smaller of 64 MiB and the configured cache size. Use `new NebulaUgcClient(session, cacheBytes: 0)` to disable new offline writes. The player supplies its own memory budget for decoded textures.

## Verification

Run the repository's Edit Mode suite including explicit tests as described in the README. `Nebula.Tests.UgcTests` uses temporary directories and generated pixels. It covers upload keys, input constraints, account isolation, offline reopening, integrity, unavailable IDs, expiry and zero-budget behavior.

To repeat the integration check against a disposable deployment, use three temporary subjects. Keep moderator credentials outside Unity.

1. Give the creator upload access. Under Manual policy, submit a synthetic 8 × 8 checkerboard with explicit Unlisted visibility twice with one UUID and confirm both responses identify a single pending image. An unrelated viewer should receive a missing ID.
2. Under manual moderation, approve directly as Unlisted. Check the viewer still has no access. Issue a buyer grant for the ID. Download as the buyer, decode in Unity and compare pixels and metadata.
3. Dispose and recreate the buyer client with the same credential. Read the cached image offline and confirm a different credential cannot read that file.
4. Publish for everyone and download as the viewer. Suspend and sync the buyer. Check the fallback event and invalidated cache. Publish again and reacquire.
5. Permanently revoke, then sync both clients. Both cached reads must return null. Verify the creator cannot retrieve the item either. Use the latest revision for each moderation change.

This sequence passed against the local v2 deployment in the Unity 6.7 Editor. The generated PNG was 85 bytes after normalization. The final state was Revoked at revision 6.

The separate moderation check also passed on the local deployment. A creator uploaded a Private image, shared it for publication and downloaded it while Pending. A second account could only access it after approval. Reporting it twice increased the revision once. Revocation at revision 5 invalidated both clients’ caches on sync.
