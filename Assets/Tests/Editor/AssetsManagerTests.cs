using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;
using Nebula.Editor;
using Nebula.Runtime;
using Nebula.Runtime.API.Dtos;
using Nebula.Runtime.Misc;
using Nebula.Shared;
using Nebula.Shared.API;
using Nebula.Shared.API.Dtos;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Nebula.Tests
{
    public class AssetsManagerTests
    {
        private AssetCache _cache;
        private NebulaSettings _settings;
        private AssetsManager _manager;
        private List<AssetDto> _catalog;
        private bool _offline;
        private int _requests;
        private int _downloads;
        private byte[] _archive;

        [SetUp]
        public void SetUp()
        {
            _cache = new AssetCache(Path.Combine(Application.temporaryCachePath, Guid.NewGuid().ToString("N")));
            _settings = ScriptableObject.CreateInstance<NebulaSettings>();
            _settings.Endpoint = "https://nebula.invalid/";
            _catalog = new List<AssetDto>();
            _offline = false;
            _requests = _downloads = 0;
            _archive = Zip(("demo", "v1"));
            _manager = new AssetsManager(_settings, RuntimePlatform.Android, _cache, Fetch, Download);
        }

        [TearDown]
        public void TearDown()
        {
            _manager.UnloadAll();
            Object.DestroyImmediate(_settings);
            if (Directory.Exists(_cache.Root)) Directory.Delete(_cache.Root, true);
        }

        private Task<WebResponse<List<AssetDto>>> Fetch()
        {
            _requests++;
            return Task.FromResult(_offline
                ? WebResponse<List<AssetDto>>.Failed("offline")
                : WebResponse<List<AssetDto>>.Success(_catalog));
        }

        private Task<WebResponse> Download(string url, string path)
        {
            _downloads++;
            Assert.That(url, Is.EqualTo("https://nebula.invalid/android"));
            File.WriteAllBytes(path, _archive);
            return Task.FromResult(WebResponse.Success());
        }

        private static AssetDto Remote(string id = "demo", int version = 1) => new()
        {
            Id = id, Name = "Name " + version, Version = version,
            Timestamp = DateTimeOffset.FromUnixTimeSeconds(100),
            Packages = new List<PackageDto>
            {
                new() { Platform = "IPhonePlayer", BlobUrl = "https://nebula.invalid/ios" },
                new() { Platform = "Android", BlobUrl = "https://nebula.invalid/android" }
            }
        };

        private static byte[] Zip(params (string name, string content)[] entries)
        {
            using var stream = new MemoryStream();
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
            {
                foreach (var entry in entries)
                {
                    using var writer = new StreamWriter(zip.CreateEntry(entry.name).Open());
                    writer.Write(entry.content);
                }
            }
            return stream.ToArray();
        }

        private async Task SignIn()
        {
            await _manager.InitAsync();
            _manager.LoginUser("test-token");
        }

        [Test]
        public async Task PartialDownloadLeavesNoFiles()
        {
            var result = await _cache.DownloadAndInstall("demo", "unused", (_, path) =>
            {
                File.WriteAllText(path, "partial");
                return Task.FromResult(WebResponse.Failed("interrupted"));
            });
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(Directory.GetFileSystemEntries(_cache.Root), Is.Empty);
        }

        [Test]
        public async Task FileHandlerInstallsLocalZipAndDeletesTemporaryCopy()
        {
            await _cache.Initialize();
            var source = Path.Combine(_cache.Root, "source.zip");
            File.WriteAllBytes(source, _archive);
            var result = await _cache.DownloadAndInstall("demo", new Uri(source).AbsoluteUri,
                AssetManagementUtils.DownloadToFile);
            Assert.That(result.IsSuccess, Is.True, result.ErrorMessage);
            Assert.That(File.ReadAllText(_cache.BundlePath("demo")), Is.EqualTo("v1"));
            Assert.That(Directory.GetFiles(_cache.Root, "*.part"), Is.Empty);
        }

        [Test]
        public void LargeEntryExtractionUsesBoundedManagedMemory()
        {
            var staging = Directory.CreateDirectory(_cache.DirectoryFor("staging"));
            var archive = Path.Combine(_cache.Root, "large.zip");
            var block = new byte[65536];
            const int blocks = 256;
            using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
            using (var entry = zip.CreateEntry("demo").Open())
                for (var i = 0; i < blocks; i++) entry.Write(block, 0, block.Length);

            var before = GC.GetAllocatedBytesForCurrentThread();
            AssetCache.Extract(archive, staging.FullName, "demo");
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.That(allocated, Is.LessThan(1024 * 1024));
            Assert.That(new FileInfo(Path.Combine(staging.FullName, "demo")).Length, Is.EqualTo(blocks * block.Length));
        }

        [Test]
        public async Task MultipartPreservesBinaryPayloadWithBoundedAllocations()
        {
            await _cache.Initialize();
            var archive = Path.Combine(_cache.Root, "large.zip");
            var body = archive + ".body";
            const int size = 16 * 1024 * 1024;
            using (var stream = File.Create(archive))
            {
                stream.SetLength(size);
                stream.Position = size - 1;
                stream.WriteByte(255);
            }
            var before = GC.GetAllocatedBytesForCurrentThread();
            Nebula.Editor.API.ManagementWebService.WriteMultipart(archive, body, RuntimePlatform.Android, "test");
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.That(allocated, Is.LessThan(1024 * 1024));
            using var input = File.OpenRead(body);
            var header = new byte[200];
            input.Read(header, 0, header.Length);
            var text = System.Text.Encoding.ASCII.GetString(header);
            Assert.That(text, Does.Contain("name=\"PackagePlatform\"\r\n\r\nAndroid"));
            Assert.That(text, Does.Contain("name=\"FileMain\"; filename=\"package.zip\""));
            input.Seek(-13, SeekOrigin.End);
            Assert.That(input.ReadByte(), Is.EqualTo(255));
            using var reader = new StreamReader(input);
            Assert.That(reader.ReadToEnd(), Is.EqualTo("\r\n--test--\r\n"));
        }

        [Test]
        public async Task InitializeSharesWorkAndCanRetryAfterCorruptIndex()
        {
            Assert.Throws<InvalidOperationException>(() => _manager.LoginUser("token"));
            await _cache.Initialize();
            var index = Path.Combine(_cache.Root, "index.json");
            File.WriteAllText(index, "null");
            try
            {
                await _manager.InitAsync();
                Assert.Fail("Invalid index accepted.");
            }
            catch (InvalidDataException) { }
            Assert.That(_manager.IsInitialized, Is.False);
            File.Delete(index);
            var first = _manager.InitAsync();
            Assert.That(_manager.InitAsync(), Is.SameAs(first));
            await first;
            Assert.That(_manager.IsInitialized, Is.True);
            Assert.That(_requests, Is.Zero);
        }

        [Test]
        public async Task FailedFetchCannotConsumeAStaleQueue()
        {
            await SignIn();
            _catalog.Add(Remote());
            await _manager.Fetch();
            Assert.That(_manager.AvailableRemoteAssets.Count, Is.EqualTo(1));
            _offline = true;
            var sync = await _manager.SyncAsync();
            Assert.That(sync.FetchError, Is.EqualTo("offline"));
            Assert.That(_downloads, Is.Zero);
            _manager.LoginUser("");
            Assert.That(_manager.IsAuthenticated, Is.False);
            Assert.That(_manager.AvailableRemoteAssets, Is.Empty);
            Assert.That((await _manager.SyncAsync()).IsSuccess, Is.False);
            Assert.That(_requests, Is.EqualTo(2));
        }

        [Test]
        public async Task SyncHandlesPartialFailureChannelSwitchAndPruning()
        {
            await SignIn();
            var unsupported = Remote("other");
            unsupported.Packages.RemoveAt(1);
            _catalog.Add(unsupported);
            _catalog.Add(Remote(version: 2));
            var first = await _manager.SyncAsync();
            Assert.That(first.IsSuccess, Is.False);
            Assert.That(first.Failures["other"], Does.Contain("Android"));
            Assert.That(first.Downloaded.Single().Platform, Is.EqualTo("Android"));
            Assert.That(_manager.AvailableRemoteAssets.Single().Id, Is.EqualTo("other"));
            _catalog.Clear();
            _catalog.Add(Remote());
            await _manager.Sync();
            Assert.That(_manager.UpdateableAssets, Is.Empty);
            Assert.That(_manager.TryGetLocalAsset("demo", out var local), Is.True);
            Assert.That(local.Name, Is.EqualTo("Name 1"));
            Assert.That((await _cache.Read()).Assets.Single().Version, Is.EqualTo(1));
            await _manager.SyncAsync();
            Assert.That(_downloads, Is.EqualTo(2));
            _catalog.Clear();
            Assert.That((await _manager.FetchAsync()).IsSuccess, Is.True);
            Assert.That(_manager.LocalAssets, Is.Empty);
            Assert.That(Directory.Exists(_cache.DirectoryFor("demo")), Is.False);
        }

        [Test]
        public async Task DownloadReturnsInstalledAssetAndDropsRemovedDependencies()
        {
            await SignIn();
            _catalog.Add(Remote());
            await _manager.FetchAsync();
            _archive = Zip(("demo", "v1"), ("dep", "dependency"), ("content.txt", "dep"));
            var result = await _manager.DownloadAssetAsync(_catalog[0]);
            Assert.That(result.Content, Is.SameAs(_manager.LocalAssets.Single()));
            Assert.That(_manager.AvailableRemoteAssets, Is.Empty);
            _archive = Zip(("demo", "v2"));
            Assert.That(await _manager.DownloadAsset(Remote(version: 2)), Is.True);
            Assert.That(Directory.GetFiles(_cache.DirectoryFor("demo")).Length, Is.EqualTo(1));
            Assert.That(File.ReadAllText(_cache.BundlePath("demo")), Is.EqualTo("v2"));
        }

        [Test]
        public async Task MalformedCatalogAndPackagesDoNotDestroyGoodData()
        {
            await SignIn();
            await _manager.DownloadAssetAsync(Remote());
            _catalog.Add(Remote("other"));
            _catalog.Add(Remote("OTHER"));
            Assert.That((await _manager.FetchAsync()).IsSuccess, Is.False);
            _catalog.Clear();
            _catalog.Add(Remote(version: 2));
            foreach (var bad in new[]
            {
                new byte[] { 1, 2 }, Zip(("wrong", "v2")), Zip(("demo", "")),
                Zip(("demo", "v2"), ("content.txt", "missing")),
                Zip(("demo", "v2"), ("content.txt", "../invalid")),
                Zip(("demo", "v2"), ("../escaped", "invalid"))
            })
            {
                _archive = bad;
                var result = await _manager.SyncAsync();
                Assert.That(result.Failures.ContainsKey("demo"), Is.True);
                Assert.That(_manager.UpdateableAssets.Count, Is.EqualTo(1));
                Assert.That(File.ReadAllText(_cache.BundlePath("demo")), Is.EqualTo("v1"));
                Assert.That((await _cache.Read()).Assets.Single().Version, Is.EqualTo(1));
                Assert.That(Directory.GetFileSystemEntries(_cache.Root).Length, Is.EqualTo(2));
            }
        }

        [Test]
        public async Task DuplicateAndMissingPackagesFailWithoutNetworkAccess()
        {
            await SignIn();
            var dto = Remote();
            dto.Packages.Add(dto.Packages.Last());
            Assert.That((await _manager.DownloadAssetAsync(dto)).ErrorMessage, Does.Contain("Multiple"));
            dto.Packages = null;
            Assert.That((await _manager.DownloadAssetAsync(dto)).IsSuccess, Is.False);
            Assert.That(_downloads, Is.Zero);
        }

        [Test]
        public async Task RejectedTokenExpiresSessionWithoutPruningLocalFiles()
        {
            _manager = new AssetsManager(_settings, RuntimePlatform.Android, _cache,
                () => Task.FromResult(new WebResponse<List<AssetDto>> { StatusCode = 401, ErrorMessage = "Unauthorized" }),
                Download);
            await SignIn();
            await _manager.DownloadAssetAsync(Remote());
            var response = await _manager.FetchAsync();
            Assert.That(response.StatusCode, Is.EqualTo(401));
            Assert.That(_manager.IsAuthenticated, Is.False);
            Assert.That(_manager.LocalAssets.Count, Is.EqualTo(1));
            Assert.That(File.Exists(_cache.BundlePath("demo")), Is.True);
        }

        [Test]
        public async Task ChangedSessionDiscardsInFlightCatalog()
        {
            var pending = new TaskCompletionSource<WebResponse<List<AssetDto>>>();
            _manager = new AssetsManager(_settings, RuntimePlatform.Android, _cache, () => pending.Task, Download);
            await SignIn();
            var fetching = _manager.FetchAsync();
            _manager.LoginUser("another-session");
            pending.SetResult(WebResponse<List<AssetDto>>.Success(new List<AssetDto> { Remote() }));
            Assert.That((await fetching).IsSuccess, Is.False);
            Assert.That(_manager.AvailableRemoteAssets, Is.Empty);
        }

        [Test]
        public async Task LegacyIosCacheIsReplacedOnAndroidEvenAtSameVersion()
        {
            await _cache.Initialize();
            var legacy = Path.Combine(_cache.Root, "legacy.zip");
            File.WriteAllBytes(legacy, _archive);
            await _cache.Install("demo", legacy);
            File.WriteAllText(Path.Combine(_cache.Root, "index.json"),
                "{\"Assets\":[{\"Id\":\"demo\",\"Version\":1,\"Timestamp\":\"1970-01-01T00:01:40Z\"}]}");
            await SignIn();
            Assert.That(_manager.LocalAssets.Single().Platform, Is.EqualTo("IPhonePlayer"));
            _catalog.Add(Remote());
            Assert.That(_manager.ResolvePackage(_catalog[0]).Content.Platform, Is.EqualTo("Android"));
            Assert.That((await _manager.SyncAsync()).Downloaded.Single().Platform, Is.EqualTo("Android"));
            Assert.That(_downloads, Is.EqualTo(1));
        }

        [Test]
        public async Task FailedIndexCommitRollsBackDirectorySwap()
        {
            await SignIn();
            await _manager.DownloadAssetAsync(Remote());
            var index = Path.Combine(_cache.Root, "index.json");
            File.Move(index, index + ".previous");
            Directory.CreateDirectory(index);
            _archive = Zip(("demo", "v2"));
            var result = await _manager.DownloadAssetAsync(Remote(version: 2));
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(File.ReadAllText(_cache.BundlePath("demo")), Is.EqualTo("v1"));
            Assert.That(_manager.LocalAssets.Single().Version, Is.EqualTo(1));
        }

        [Test]
        public async Task PruningRollsBackIfIndexCannotBeWritten()
        {
            await SignIn();
            await _manager.DownloadAssetAsync(Remote());
            var index = Path.Combine(_cache.Root, "index.json");
            File.Move(index, index + ".previous");
            Directory.CreateDirectory(index);
            var result = await _manager.FetchAsync();
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(_manager.LocalAssets.Single().Id, Is.EqualTo("demo"));
            Assert.That(File.ReadAllText(_cache.BundlePath("demo")), Is.EqualTo("v1"));
        }

        [Test]
        public async Task MissingDependencyIsRepairedAndExistingReferencesRemainValid()
        {
            await SignIn();
            _archive = Zip(("demo", "v1"), ("dep", "dependency"), ("content.txt", "dep"));
            _catalog.Add(Remote());
            var installed = (await _manager.SyncAsync()).Downloaded.Single();
            File.Delete(_cache.BundlePath("demo", "dep"));
            Assert.That((await _manager.SyncAsync()).Downloaded.Single(), Is.SameAs(installed));
            Assert.That(File.Exists(_cache.BundlePath("demo", "dep")), Is.True);
            await _manager.DownloadAssetAsync(Remote(version: 2));
            Assert.That(installed.Name, Is.EqualTo("Name 2"));
        }

        [Test]
        public async Task ConcurrentDownloadsSerializeIndexWrites()
        {
            _manager = new AssetsManager(_settings, RuntimePlatform.Android, _cache, Fetch,
                (url, path) =>
                {
                    File.WriteAllBytes(path, Zip((new Uri(url).Segments.Last(), "body")));
                    return Task.FromResult(WebResponse.Success());
                });
            await SignIn();
            var tasks = new[] { "one", "two", "three" }.Select(id =>
            {
                var asset = Remote(id);
                asset.Packages[1].BlobUrl = "https://nebula.invalid/" + id;
                return _manager.DownloadAssetAsync(asset);
            });
            Assert.That((await Task.WhenAll(tasks)).All(r => r.IsSuccess), Is.True);
            Assert.That((await _cache.Read()).Assets.Count, Is.EqualTo(3));
        }

        [TestCase("")]
        [TestCase(".")]
        [TestCase("..")]
        [TestCase("../other")]
        [TestCase("other\\demo")]
        [TestCase("/absolute")]
        [TestCase("index.json")]
        public void UnsafeContainerNamesAreRejected(string id) =>
            Assert.Throws<ArgumentException>(() => _cache.DirectoryFor(id));

        [Test]
        public void SampleBuildPlanPreservesExistingLabelsAndExcludesScripts()
        {
            const string path = "Assets/Core/Samples/MainSample/TestAssets/ModernSmartphone";
            var proxy = AssetDatabase.LoadAssetAtPath<AssetProxy>(path + "/SmartphoneMeta.asset");
            var label = AssetImporter.GetAtPath(path).assetBundleName;
            var builds = NebulaPackageBuilder.Collect(proxy);
            Assert.That(builds[0].assetBundleName, Is.EqualTo(proxy.Id));
            Assert.That(builds[1].assetBundleName, Is.EqualTo("common"));
            Assert.That(builds.SelectMany(b => b.assetNames).Any(p =>
                p.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || p == AssetDatabase.GetAssetPath(proxy)), Is.False);
            Assert.That(AssetImporter.GetAtPath(path).assetBundleName, Is.EqualTo(label));
        }

        [TestCase(BuildTarget.iOS, "IPhonePlayer")]
        [TestCase(BuildTarget.Android, "Android")]
        [TestCase(BuildTarget.WebGL, "WebGLPlayer")]
        [TestCase(BuildTarget.VisionOS, "VisionOS")]
        public void PlatformNamesMatchBackend(BuildTarget target, string expected) =>
            Assert.That(NebulaPackageBuilder.GetPlatform(target).ToString(), Is.EqualTo(expected));

        [Test]
        public async Task PublisherAndInstallerAgreeOnManifestAndDottedNames()
        {
            await _cache.Initialize();
            var source = Path.Combine(_cache.Root, "source");
            Directory.CreateDirectory(source);
            foreach (var file in new[] { "demo", "dep.bundle", "demo.manifest", "unrelated" })
                File.WriteAllText(Path.Combine(source, file), file);
            var zip = Path.Combine(source, "package.zip");
            NebulaPackageBuilder.WriteArchive(source, "demo", new[] { "dep.bundle", "demo" }, zip);
            await _cache.Install("demo", zip);
            var installed = _cache.DirectoryFor("demo");
            Assert.That(AssetCache.Dependencies(installed, "demo"), Is.EqualTo(new[] { "dep.bundle" }));
            Assert.That(Directory.GetFiles(installed).Length, Is.EqualTo(3));
        }
    }
}
