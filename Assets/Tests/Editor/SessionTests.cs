using System.Threading.Tasks;
using Nebula.Runtime;
using NUnit.Framework;
using UnityEngine;

namespace Nebula.Tests
{
    public sealed class SessionTests
    {
        [Test]
        public async Task DisposalDestroysCloneBeforeReturningItsLeaseExactlyOnce()
        {
            var clone = new GameObject("Nebula instance");
            var releases = 0;
            var lease = new NebulaPrefab(clone, () =>
            {
                Assert.That(!clone, Is.True);
                releases++;
            });
            var instance = new NebulaInstance(clone, lease);
            try
            {
                await instance.DisposeAsync();
                await instance.DisposeAsync();
                await lease.DisposeAsync();
                Assert.That(releases, Is.EqualTo(1));
            }
            finally
            {
                if (clone)
                {
                    Object.DestroyImmediate(clone);
                }
            }
        }
    }
}
