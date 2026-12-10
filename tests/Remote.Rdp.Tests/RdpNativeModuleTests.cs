using Microsoft.VisualStudio.TestTools.UnitTesting;
using Remote.Core.Security;
using Remote.Rdp;
using Remote.Rdp.Tests.Fakes;

namespace Remote.Rdp.Tests;

[TestClass]
public sealed class RdpNativeModuleTests
{
    [TestMethod]
    public async Task Prepare_ValidatesOnceAndModuleOwnsTheBridge()
    {
        var bridge = new FakeRdpNativeBridge();
        using var login = SecretMaterial.FromString("test-secret");
        var module = RdpNativeModule.Prepare(
            @"C:\bridge\Remote.FreeRdp.Bridge.dll",
            _ => bridge);
        try
        {
            Assert.AreEqual(1, bridge.PreflightCalls);
            Assert.AreEqual(0, bridge.CreateCalls);
            Assert.AreEqual(1u, module.Info.AbiVersion);
            Assert.AreEqual(0x6Fu, module.Info.Capabilities);

            await using (var session = module.CreateSession(
                RdpTestFixtures.CreatePlan(),
                login))
            {
                Assert.AreEqual(1, bridge.PreflightCalls);
                Assert.AreEqual(1, bridge.CreateCalls);
                Assert.AreEqual(0, bridge.DisposeCalls);

                module.Dispose();
                Assert.AreEqual(1, bridge.DisposeCalls);

                session.Start();
                Assert.AreEqual(1, bridge.Session!.StartCalls);
            }

            Assert.AreEqual(1, bridge.DisposeCalls);
        }
        finally
        {
            module.Dispose();
        }

        Assert.AreEqual(1, bridge.DisposeCalls);
    }

    [TestMethod]
    public void PrepareFailure_ReleasesTheBridge()
    {
        var expected = new RdpBridgeException(
            RdpBridgeFailureKind.Preflight,
            "preflight failed");
        var bridge = new FakeRdpNativeBridge { PreflightException = expected };

        var actual = Assert.Throws<RdpBridgeException>(() =>
            RdpNativeModule.Prepare(nativeLibraryPath: null, _ => bridge));

        Assert.AreSame(expected, actual);
        Assert.AreEqual(1, bridge.PreflightCalls);
        Assert.AreEqual(1, bridge.DisposeCalls);
    }

    [TestMethod]
    public void DisposedModule_RejectsNewSessions()
    {
        var bridge = new FakeRdpNativeBridge();
        using var login = SecretMaterial.FromString("test-secret");
        var module = RdpNativeModule.Prepare(nativeLibraryPath: null, _ => bridge);
        module.Dispose();

        Assert.Throws<ObjectDisposedException>(() =>
            module.CreateSession(RdpTestFixtures.CreatePlan(), login));
    }
}
