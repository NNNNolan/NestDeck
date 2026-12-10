using Microsoft.VisualStudio.TestTools.UnitTesting;
using Remote.Core.Security;
using Remote.Rdp;
using Remote.Rdp.Native;
using Remote.Rdp.Tests.Fakes;

namespace Remote.Rdp.Tests;

[TestClass]
public sealed class RdpNativePreflightTests
{
    [TestMethod]
    public void Preflight_AcceptsOnlyTheFrozenAbiCapabilityAndVersions()
    {
        RdpNativePreflightRules.Validate(FakeRdpNativeBridge.ValidInfo());

        AssertFailure(
            FakeRdpNativeBridge.ValidInfo() with { AbiVersion = 2 },
            RdpBridgeFailureKind.AbiVersion);
        AssertFailure(
            FakeRdpNativeBridge.ValidInfo() with { Capabilities = 0x1F },
            RdpBridgeFailureKind.Capabilities);
        AssertFailure(
            FakeRdpNativeBridge.ValidInfo() with { FreeRdpRevision = 0 },
            RdpBridgeFailureKind.FreeRdpVersion);
        AssertFailure(
            FakeRdpNativeBridge.ValidInfo() with { WinPrMinor = 33 },
            RdpBridgeFailureKind.WinPrVersion);
    }

    [TestMethod]
    public void DefaultLibraryPath_IsFixedUnderTheApplicationBaseDirectory()
    {
        var expected = Path.GetFullPath(
            Path.Combine(
                AppContext.BaseDirectory,
                "runtimes",
                "win-x64",
                "native",
                "Remote.FreeRdp.Bridge.dll"));

        Assert.AreEqual(expected, NativeRdpBridge.DefaultLibraryPath);
        Assert.IsTrue(Path.IsPathFullyQualified(NativeRdpBridge.ResolveLibraryPath(null)));
    }

    [TestMethod]
    public void ResolveLibraryPath_RejectsRelativeExplicitPaths()
    {
        var exception = Assert.Throws<RdpBridgeException>(
            () => NativeRdpBridge.ResolveLibraryPath(@"runtimes\win-x64\native\Remote.FreeRdp.Bridge.dll"));

        Assert.AreEqual(RdpBridgeFailureKind.InvalidLibraryPath, exception.Kind);
        Assert.Throws<RdpBridgeException>(
            () => NativeRdpBridge.ResolveLibraryPath(" "));
    }

    [TestMethod]
    public void MissingLibrary_FailsBeforeAnySecretRead()
    {
        using var login = SecretMaterial.FromString("must-not-be-read");
        login.Dispose();
        var missing = Path.Combine(
            Path.GetTempPath(),
            $"remote-rdp-missing-{Guid.NewGuid():N}.dll");

        var exception = Assert.Throws<RdpBridgeException>(
            () => new RdpSession(
                RdpTestFixtures.CreatePlan(),
                login,
                nativeLibraryPath: missing));

        Assert.AreEqual(RdpBridgeFailureKind.LibraryLoad, exception.Kind);
    }

    [TestMethod]
    public void PreflightFailure_ReleasesBridgeWithoutReadingSecretOrCreatingSession()
    {
        var expected = new RdpBridgeException(
            RdpBridgeFailureKind.AbiVersion,
            "preflight failed");
        var bridge = new FakeRdpNativeBridge { PreflightException = expected };
        using var login = SecretMaterial.FromString("must-not-be-read");
        login.Dispose();

        var actual = Assert.Throws<RdpBridgeException>(
            () => new RdpSession(
                RdpTestFixtures.CreatePlan(),
                login,
                gatewaySecret: null,
                nativeLibraryPath: null,
                bridgeFactory: _ => bridge));

        Assert.AreSame(expected, actual);
        Assert.AreEqual(1, bridge.PreflightCalls);
        Assert.AreEqual(0, bridge.CreateCalls);
        Assert.AreEqual(1, bridge.DisposeCalls);
    }

    [TestMethod]
    public void CreateFailure_ZeroesCopiedSecretAndReleasesBridge()
    {
        var bridge = new FakeRdpNativeBridge
        {
            CreateException = new RdpBridgeException(
                RdpBridgeFailureKind.Create,
                "create failed")
        };
        using var login = SecretMaterial.FromString("temporary-secret");

        var exception = Assert.Throws<RdpBridgeException>(
            () => new RdpSession(
                RdpTestFixtures.CreatePlan(),
                login,
                gatewaySecret: null,
                nativeLibraryPath: null,
                bridgeFactory: _ => bridge));

        Assert.AreEqual(RdpBridgeFailureKind.Create, exception.Kind);
        Assert.AreEqual(1, bridge.PreflightCalls);
        Assert.AreEqual(1, bridge.CreateCalls);
        Assert.AreEqual(1, bridge.DisposeCalls);
        Assert.IsNotNull(bridge.LastRequest);
        Assert.IsTrue(IsZero(bridge.LastRequest.Credential));
    }

    [TestMethod]
    public void InvalidSecretEncoding_FailsAfterPreflightAndBeforeCreate()
    {
        var bridge = new FakeRdpNativeBridge();
        const string marker = "visible-secret-fragment";
        var markerBytes = System.Text.Encoding.UTF8.GetBytes(marker);
        var invalidSecret = new byte[markerBytes.Length + 2];
        markerBytes.CopyTo(invalidSecret, 0);
        invalidSecret[^2] = 0xC3;
        invalidSecret[^1] = 0x28;
        using var login = SecretMaterial.FromUtf8Bytes(invalidSecret);

        var exception = Assert.Throws<ArgumentException>(
            () => new RdpSession(
                RdpTestFixtures.CreatePlan(),
                login,
                gatewaySecret: null,
                nativeLibraryPath: null,
                bridgeFactory: _ => bridge));

        Assert.IsNull(exception.InnerException);
        Assert.IsFalse(exception.Message.Contains(marker, StringComparison.Ordinal));
        Assert.IsFalse(exception.ToString().Contains(marker, StringComparison.Ordinal));
        Assert.AreEqual(1, bridge.PreflightCalls);
        Assert.AreEqual(0, bridge.CreateCalls);
        Assert.AreEqual(1, bridge.DisposeCalls);
    }

    [TestMethod]
    public async Task SecretBounds_Accept32768AndReject32769OrNul()
    {
        var acceptedBridge = new FakeRdpNativeBridge();
        using (var login = SecretMaterial.FromUtf8Bytes(Enumerable.Repeat((byte)'a', 32768).ToArray()))
        {
            await using var session = new RdpSession(
                RdpTestFixtures.CreatePlan(),
                login,
                gatewaySecret: null,
                nativeLibraryPath: null,
                bridgeFactory: _ => acceptedBridge);
            Assert.AreEqual(32768, acceptedBridge.LastRequest!.Credential.Length);
            Assert.IsTrue(IsZero(acceptedBridge.LastRequest.Credential));
        }

        var tooLongBridge = new FakeRdpNativeBridge();
        using (var login = SecretMaterial.FromUtf8Bytes(Enumerable.Repeat((byte)'a', 32769).ToArray()))
        {
            Assert.Throws<ArgumentException>(
                () => new RdpSession(
                    RdpTestFixtures.CreatePlan(),
                    login,
                    gatewaySecret: null,
                    nativeLibraryPath: null,
                    bridgeFactory: _ => tooLongBridge));
        }

        Assert.AreEqual(0, tooLongBridge.CreateCalls);

        var nulBridge = new FakeRdpNativeBridge();
        using (var login = SecretMaterial.FromUtf8Bytes("secret\0tail"u8.ToArray()))
        {
            Assert.Throws<ArgumentException>(
                () => new RdpSession(
                    RdpTestFixtures.CreatePlan(),
                    login,
                    gatewaySecret: null,
                    nativeLibraryPath: null,
                    bridgeFactory: _ => nulBridge));
        }

        Assert.AreEqual(0, nulBridge.CreateCalls);
    }

    [TestMethod]
    public async Task SessionCreation_PreflightsBeforeCreateUsingExplicitAbsolutePath()
    {
        var bridge = new FakeRdpNativeBridge();
        using var login = SecretMaterial.FromString("secret");
        var path = Path.Combine(Path.GetTempPath(), "bridge", "Remote.FreeRdp.Bridge.dll");
        string? receivedPath = null;

        await using var session = new RdpSession(
            RdpTestFixtures.CreatePlan(),
            login,
            gatewaySecret: null,
            nativeLibraryPath: path,
            bridgeFactory: value =>
            {
                receivedPath = value;
                return bridge;
            });

        Assert.AreEqual(path, receivedPath);
        CollectionAssert.AreEqual(new[] { "preflight", "create" }, bridge.Calls);
    }

    private static void AssertFailure(
        RdpNativeBridgeInfo info,
        RdpBridgeFailureKind kind)
    {
        var exception = Assert.Throws<RdpBridgeException>(
            () => RdpNativePreflightRules.Validate(info));
        Assert.AreEqual(kind, exception.Kind);
    }

    private static bool IsZero(ReadOnlyMemory<byte> value)
    {
        return value.Span.ToArray().All(item => item == 0);
    }
}
