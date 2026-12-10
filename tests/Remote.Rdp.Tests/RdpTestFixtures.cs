using Remote.Core.Security;
using Remote.Rdp;
using Remote.Rdp.Tests.Fakes;

namespace Remote.Rdp.Tests;

internal static class RdpTestFixtures
{
    internal static RdpConnectionPlan CreatePlan()
    {
        return new RdpConnectionPlan(
            "desktop.example.com",
            3389,
            "operator",
            "EXAMPLE");
    }

    internal static (
        FakeRdpNativeBridge Bridge,
        FakeRdpNativeSession Native,
        RdpSession Session) CreateSession(
        RdpConnectionPlan? plan = null,
        string loginSecret = "test-secret",
        string? gatewaySecret = null,
        TimeSpan? certificateVerificationTimeout = null)
    {
        var bridge = new FakeRdpNativeBridge();
        using var login = SecretMaterial.FromString(loginSecret);
        using var gateway = gatewaySecret is null
            ? null
            : SecretMaterial.FromString(gatewaySecret);
        var session = new RdpSession(
            plan ?? CreatePlan(),
            login,
            gateway,
            nativeLibraryPath: null,
            bridgeFactory: _ => bridge,
            preflightBridge: true,
            ownsBridge: true,
            certificateVerificationTimeout: certificateVerificationTimeout);
        return (bridge, bridge.Session!, session);
    }

    internal static (
        FakeRdpNativeBridge Bridge,
        FakeRdpNativeSession Native,
        RdpSession Session) CreateConnectedSession(
        RdpConnectionPlan? plan = null)
    {
        var result = CreateSession(plan);
        result.Session.Start();
        result.Native.EmitConnected();
        return result;
    }
}
