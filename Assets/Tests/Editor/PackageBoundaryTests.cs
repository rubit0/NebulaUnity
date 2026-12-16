using System.Reflection;
using System.IO;
using NUnit.Framework;
using Nebula.Editor;
using Nebula.Runtime;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace Nebula.Tests
{
    public class PackageBoundaryTests
    {
        [Test]
        public void ExposeSdkDataThroughProperties()
        {
            var assemblies = new[]
            {
                typeof(NebulaClient).Assembly,
                typeof(Nebula.Shared.NebulaSettings).Assembly,
                typeof(NebulaPublisher).Assembly
            };
            const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
            foreach (var assembly in assemblies)
            {
                foreach (var type in assembly.GetExportedTypes())
                {
                    if (type.IsEnum)
                    {
                        continue;
                    }
                    foreach (var field in type.GetFields(flags))
                    {
                        Assert.IsTrue(field.IsLiteral, $"{type.FullName}.{field.Name} should be a property.");
                    }
                }
            }
        }

        [Test]
        public void PackageUsesAssetBundles()
        {
            Assert.IsNull(typeof(NebulaClient).Assembly.GetType("Nebula.Runtime.AssetsManager"));
            Assert.IsNull(typeof(NebulaPublisher).Assembly.GetType("Nebula.Editor.NebulaPackageBuilder"));
            Assert.IsNull(typeof(Nebula.Shared.NebulaSettings).Assembly.GetType("Nebula.Shared.AssetProxy"));
            Assert.That(File.ReadAllText("Assets/Core/link.xml"), Does.Not.Contain("Runtime.API"));
            Assert.That(File.ReadAllText("Assets/Core/package.json"), Does.Contain("com.unity.modules.assetbundle"));
        }

        [Test]
        public void SampleHasValidPrefabAddressesAndBrowserControls()
        {
            const string root = "Assets/Core/Samples/MainSample/";
            var publication = AssetDatabase.LoadAssetAtPath<NebulaPublication>(root + "TestAssets/Shapes/Shapes.asset");
            Assert.IsNotNull(publication);
            Assert.IsEmpty(publication.Validate());
            Assert.AreEqual(3, publication.Items.Count);
            foreach (var item in publication.Items)
            {
                Assert.IsInstanceOf<GameObject>(item.Source);
                Assert.AreEqual("shapes/" + item.Key, item.Address);
            }
            var browser = AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(root + "Browser.uxml").CloneTree();
            Assert.IsNull(browser.Q<TextField>("profile"));
            Assert.IsNotNull(browser.Q<Button>("public"));
            Assert.IsNotNull(browser.Q<ListView>("entries"));
            Assert.IsNotNull(browser.Q<Button>("sign-in"));
        }

        [Test]
        public void UpmPackageExcludesDevelopmentTests()
        {
            const string root = "Assets/Core";
            var manifest = File.ReadAllText(root + "/package.json");
            Assert.That(manifest, Does.Not.Contain("com.unity.test-framework"));
            Assert.That(manifest, Does.Not.Contain("com.unity.ext.nunit"));

            foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                var parts = path.Replace('\\', '/').Split('/');
                Assert.That(parts, Does.Not.Contain("Tests"), path);
                Assert.That(parts, Does.Not.Contain("Tests~"), path);
                if (path.EndsWith(".cs"))
                {
                    Assert.That(File.ReadAllText(path), Does.Not.Contain("using NUnit."), path);
                }
                if (!path.EndsWith(".asmdef"))
                {
                    continue;
                }

                var assembly = File.ReadAllText(path);
                foreach (var reference in new[] { "TestAssemblies", "Nebula.Tests", "nunit.framework.dll",
                             "UnityEditor.TestRunner", "UnityEngine.TestRunner" })
                {
                    Assert.That(assembly, Does.Not.Contain(reference), path);
                }
            }
        }
    }
}
