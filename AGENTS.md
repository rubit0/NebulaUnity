# Nebula Unity

This repository is the Unity 6.7+ client and publisher for the Nebula backend. Start with [the sample](README.md), [runtime SDK](docs/SDK.md) and [publishing guide](docs/Publishing.md). Keep the UPM package in `Assets/Core`. The development project owns rendering configuration and test assemblies.

## Boundaries

- `Shared` in NebulaShared contains the HTTP client, device authorization, identity, entry contracts and scene references. NebulaSettings holds runtime defaults and an optional public App key. Keep private credentials outside assets.
- `Runtime` in NebulaUnity and `Editor` in NebulaEditor depend on NebulaShared. Keep UnityEditor out of Runtime and Shared. Both interfaces use UI Toolkit. Keep game code and rendering dependencies out of the SDK.
- `Samples/MainSample` hosts the development scene. Use `python3 scripts/package-upm.py` to stage it at `Samples~/MainSample` for distribution. Keep tests outside the UPM root.

## C# conventions

Use C# 9 and .NET Standard 2.1. Follow .editorconfig, use Allman braces for every conditional and avoid regions. Document public APIs with XML comments. Use PascalCase for public members, camelCase for fields and an optional underscore for nonserialized private fields. Start methods with verbs and boolean names with is, has or can. Keep wire names aligned with the backend.

Expose properties. Serialize private fields with [SerializeField] and shared data properties with [field: SerializeField]. Add tooltips and ranges to tunable values. Keep one MonoBehaviour per matching file. Only nest small related data types one level deep. Order nested types, events, properties, fields, constructors, Unity messages, public methods and private methods. Give shared overload implementations a distinct name.

Cache component references at startup. Avoid allocations in frame loops. Use Task for asynchronous I/O, coroutines for frame sequences and Action events with paired subscriptions and unsubscriptions.

## Publishing

NebulaWorkspace edits NebulaPublication assets, validates sources and stages output from BundleBuilder. Build one AssetBundle per address plus shared dependencies. Build the active target with the intended compatibility ID. Address maps must agree across targets. NebulaPublisher validates ZIP length and digest and reconciles interrupted requests under Library/Nebula/Jobs. Preserve idempotency keys on retries and normalize entry metadata order. Never store private credentials in assets or any credentials in job files. Finalize only after every target verifies. Promotion is explicit and requires a reviewed channel revision.

Use IdentityView.CanPublishTo for scope and action checks. Artist sessions and Publishing keys can cover assigned containers or all present and future containers. Administrator permission is implicit scope. Only an Administrator can promote Production. Backend authorization is authoritative. See the sibling backend's docs/api.md and its synthetic TestHost fixture.

## Runtime

Use one NebulaClient per identity on the Unity main thread. Separate public App credentials, user sessions and delegated grants. Persist only public Production installation descriptors for offline recovery. Full snapshots reconcile removals. Partial resolution misses never revoke a whole offline package. Explicit access changes invalidate stale handles even if bytes are unchanged.

Store and verify ZIPs by SHA-256. Count shared bytes once for download budgets and retain each logical installation. Validate retention names before transferring bytes. Never evict active or pinned content. Dispose instances and typed leases before closing the session. The caller manages scene transitions. Preserve current revisions until old leases drain.

## Validation

Run the Nebula.Tests assembly in Edit Mode including explicit tests as described in README. Preserve coverage for authorization changes, cache recovery and budgets, content registration, downloads, publication retries and UPM boundaries. Document behavior changes alongside regression tests. Use isolated fixtures and never send secrets to logs or source control.
