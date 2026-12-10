using Microsoft.VisualStudio.TestTools.UnitTesting;
using Remote.Rdp.Native;

namespace Remote.Rdp.Tests;

[TestClass]
public sealed class NativeLibraryLifetimeTests
{
    [TestMethod]
    public void ReleaseOwner_DoesNotUnloadUntilAllSessionLeasesAreReleased()
    {
        var releaseCalls = 0;
        var lifetime = new NativeLibraryLifetime(() => releaseCalls++);
        var first = lifetime.Acquire();
        var second = lifetime.Acquire();

        lifetime.ReleaseOwner();
        Assert.AreEqual(0, releaseCalls);

        first.Dispose();
        first.Dispose();
        Assert.AreEqual(0, releaseCalls);

        second.Dispose();
        Assert.AreEqual(1, releaseCalls);
        Assert.Throws<ObjectDisposedException>(() => lifetime.Acquire());
    }
}
