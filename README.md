# Nebula for Unity

Publish Unity AssetBundles and load them by address. Players can also share PNG images with metadata. Requires Unity 6000.7.0f1 or newer and a Nebula server running `/api/v2` over HTTPS.

[Runtime SDK](docs/SDK.md) · [Publishing](docs/Publishing.md) · [User-generated images](docs/UGC.md)

## How content reaches your game

```mermaid
flowchart LR
    Editor["Unity Editor"] -->|Publish| Bundles["AssetBundles"]
    Bundles -->|Load by address| Game["Unity player"]
    Creator["Player creation tool"] -->|Upload| Images["PNG and metadata"]
    Images -->|Fetch by ID| Game
```

## Install

Run `python3 scripts/package-upm.py` from the repository. In Unity Package Manager use **Install package from tarball** and select the printed file. The archive contains the SDK and an optional sample under `Samples~`. Development tests stay outside the package.

## Try the sample

1. **Open the scene.** Import **Main Sample** from the Nebula package in Package Manager, or open [SampleScene](Assets/Core/Samples/MainSample/SampleScene.unity) in this checkout. The sample uses URP.
2. **Choose a target.** Select Android, iOS, WebGL or VisionOS. You need content built for that target.
3. **Connect to your server.** Select the sample’s **Nebula Settings** asset in **Nebula → Project Settings**. Set its HTTPS endpoint in the Inspector. The local default is `https://localhost:8443`. See [local HTTPS setup](docs/Publishing.md#local-https-in-the-editor) for certificate errors.
4. **Publish Shapes if needed.** Select `TestAssets/Shapes/Shapes.asset` and open **Nebula → Content Workspace**. Sign in, choose a container and build with `sample-bundles`. [Publish and promote](docs/Publishing.md#artist-workspace) to Dev for testing. An administrator promotes the release to Production.
5. **Preview a prefab.** Enter Play Mode, supply a public App key or sign in, then select `shapes/cube` and choose **Download & preview**. Already installed items show **Preview**.

The sample reads Production. App keys can read all public Production containers. Keep private credentials out of player builds and source control.

## Development

See [local verification](docs/Publishing.md#local-verification) for the Unity test command and deployment checks.
