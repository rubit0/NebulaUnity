using System.IO;
using NUnit.Framework;

namespace Nebula.Tests
{
    public class PackageBoundaryTests
    {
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
                    Assert.That(File.ReadAllText(path), Does.Not.Contain("using NUnit."), path);
                if (!path.EndsWith(".asmdef")) continue;

                var assembly = File.ReadAllText(path);
                foreach (var reference in new[] { "TestAssemblies", "Nebula.Tests", "nunit.framework.dll",
                             "UnityEditor.TestRunner", "UnityEngine.TestRunner" })
                    Assert.That(assembly, Does.Not.Contain(reference), path);
            }
        }
    }
}
