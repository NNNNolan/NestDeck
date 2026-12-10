using System.Runtime.InteropServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Remote.Core.Security;
using Remote.Rdp;
using Remote.Rdp.Native;

namespace Remote.Rdp.Tests;

[TestClass]
public sealed class RdpNativeDllTests
{
    [TestMethod]
    [TestCategory("RdpNativeDll")]
    public void PackagedBridge_LoadsExportsAndPreflights()
    {
        if (!OperatingSystem.IsWindows() ||
            RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            Assert.Inconclusive(
                "The packaged native RDP bridge test requires Windows x64.");
        }

        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null &&
               !File.Exists(Path.Combine(directory.FullName, "Remote.slnx")))
        {
            directory = directory.Parent;
        }

        var repositoryRoot = directory ??
            throw new AssertFailedException("The repository root was not found.");
        var path = Path.Combine(
            repositoryRoot.FullName,
            "native",
            "runtimes",
            "win-x64",
            "native",
            "Remote.FreeRdp.Bridge.dll");
        Assert.IsTrue(
            File.Exists(path),
            $"The packaged native RDP bridge was not found at '{path}'.");

        using var bridge = NativeRdpBridge.Load(path);
        var info = bridge.Preflight();

        Assert.AreEqual(RdpNativeConstants.RequiredCapabilities, info.Capabilities);
    }

    [TestMethod]
    [TestCategory("RdpNativeDll")]
    public async Task PreflightCreateAndFree_UseTheConfiguredNativeDll()
    {
        var path = Environment.GetEnvironmentVariable("REMOTE_RDP_BRIDGE_DLL");
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            Assert.Inconclusive("Set REMOTE_RDP_BRIDGE_DLL to run the native bridge smoke test.");
        }

        using (var bridge = NativeRdpBridge.Load(path))
        {
            var info = bridge.Preflight();
            Assert.AreEqual(RdpNativeConstants.AbiVersion, info.AbiVersion);
            Assert.AreEqual(RdpNativeConstants.RequiredCapabilities, info.Capabilities);
            Assert.AreEqual(
                RdpNativeConstants.RequiredFreeRdpMajor,
                info.FreeRdpMajor);
            Assert.AreEqual(
                RdpNativeConstants.RequiredFreeRdpMinor,
                info.FreeRdpMinor);
            Assert.AreEqual(
                RdpNativeConstants.RequiredFreeRdpRevision,
                info.FreeRdpRevision);
            Assert.AreEqual(
                RdpNativeConstants.RequiredWinPrMajor,
                info.WinPrMajor);
            Assert.AreEqual(
                RdpNativeConstants.RequiredWinPrMinor,
                info.WinPrMinor);
            Assert.AreEqual(
                RdpNativeConstants.RequiredWinPrRevision,
                info.WinPrRevision);
        }

        using var login = SecretMaterial.FromString("managed-smoke-secret");
        await using var session = new RdpSession(
            new RdpConnectionPlan("127.0.0.1", 3389, "managed-smoke"),
            login,
            nativeLibraryPath: path);

        Assert.AreEqual(RdpSessionState.Created, session.State);
        await session.DisposeAsync();
        Assert.IsTrue(session.IsDisposed);
    }

    [TestMethod]
    [TestCategory("RdpNativeDll")]
    public async Task ModuleOwnerRelease_UnstartedSessionsCanStillFreeAndNewSessionsAreRejected()
    {
        var path = Environment.GetEnvironmentVariable("REMOTE_RDP_BRIDGE_DLL");
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            Assert.Inconclusive("Set REMOTE_RDP_BRIDGE_DLL to run the native bridge smoke test.");
        }

        using var login = SecretMaterial.FromString("managed-owner-release-secret");
        var module = RdpNativeModule.Prepare(path);
        RdpSession? first = null;
        RdpSession? second = null;
        try
        {
            var plan = new RdpConnectionPlan("127.0.0.1", 3389, "managed-owner-release");
            first = module.CreateSession(plan, login);
            second = module.CreateSession(plan, login);
            Assert.AreEqual(RdpSessionState.Created, first.State);
            Assert.AreEqual(RdpSessionState.Created, second.State);

            module.Dispose();
            Assert.Throws<ObjectDisposedException>(() => module.CreateSession(plan, login));

            await first.DisposeAsync();
            Assert.IsTrue(first.IsDisposed);
            await second.DisposeAsync();
            Assert.IsTrue(second.IsDisposed);
        }
        finally
        {
            if (first is not null)
            {
                await first.DisposeAsync();
            }

            if (second is not null)
            {
                await second.DisposeAsync();
            }

            module.Dispose();
        }
    }
}
