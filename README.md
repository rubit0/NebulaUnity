# Nebula Unity 2.0

Publish Unity Content Directories, discover assets by address and download verified content from a Nebula v2 server. Requires Unity 6000.7.0f1 or newer and an HTTPS endpoint. The package uses UI Toolkit and Newtonsoft JSON. See the [Unity integration guide](docs/Unity-v2.md) for authentication, cache management, publishing and scene references.

## Install

Run `python3 scripts/package-upm.py` from the repository. In Unity Package Manager use **Install package from tarball** and select the printed file. The archive contains the SDK and an optional sample under `Samples~`. Development tests stay outside the package.

## Try the sample

1. Select the Android, iOS, WebGL or VisionOS build profile that matches the player. Import **Nebula → Samples → Main Sample** or open [SampleScene](Assets/Core/Samples/MainSample/SampleScene.unity) in this checkout. The sample artwork uses URP.
2. Set **Nebula Settings** to the HTTPS deployment URL. The development default is `https://localhost:7185`. Select the sample's `TestAssets/Shapes/Shapes.asset` in the Project window and open **Nebula → Content Workspace**. The workspace picks up a single Settings asset automatically. If you have several, select one. Right-click a content row and choose **Copy C# example** to use it with a configured `client`.
3. Sign in through the browser as an Artist or Administrator. Choose an assigned container to replace the sample ID. Build with compatibility ID `sample-1`, publish and promote to Dev. A Tester with content access or an Administrator can verify Dev. An Administrator promotes the verified release to Production.
4. Enter Play Mode. Use a public App key or sign in with a user account. Choose `shapes/cube`, select **Download & preview** or **Preview** if already installed. Changing previews releases the previous instance. **Trim cache** removes unpinned content in the active scope.

The sample reads Production. Any App key can read every public Production container on the deployment. Keep restricted content in separate containers. Never put Publishing or Integration keys in a player.

## Breaking changes

This release supports only `/api/v2`. Rebuild packages from source as Content Directories and issue fresh credentials. Existing bundle files, proxy assets, saved tokens and indices are unused. The SDK leaves previous local data untouched.

## Tests

Run `unity command test run --mode editor --filter Nebula.Tests --filter-type Assembly --include-explicit true --async-tests true` and poll `unity command test status --id <operation-id>`. The explicit round trip uses an installed target module and enters Play Mode. See [verification](docs/Unity-v2.md#local-verification) for deployment checks.
