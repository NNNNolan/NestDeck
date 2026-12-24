using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Security;
using NestDeck.Rdp;
using NestDeck.Rdp.Tests.Fakes;

namespace NestDeck.Rdp.Tests;

[TestClass]
public sealed class RdpConnectionPlanTests
{
    [TestMethod]
    public void Constructor_UsesDesktopDefaultsWithoutSupplyingAGateway()
    {
        var plan = RdpTestFixtures.CreatePlan();

        Assert.AreEqual(RdpConnectionPlan.DefaultDesktopWidth, plan.DesktopWidth);
        Assert.AreEqual(RdpConnectionPlan.DefaultDesktopHeight, plan.DesktopHeight);
        Assert.AreEqual(1280, plan.DesktopWidth);
        Assert.AreEqual(720, plan.DesktopHeight);
        Assert.IsNull(plan.Gateway);
    }

    [TestMethod]
    public void SharedFolders_MapsDistinctPathsWithUniqueDeviceNames()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var first = root.CreateSubdirectory("Downloads").FullName;
            var second = root.CreateSubdirectory("Download2").FullName;
            var third = root.CreateSubdirectory("下载").FullName;
            var drives = RdpSession.ResolveDrives(new RdpDriveSharing(false, [first, second, third, first]));
            CollectionAssert.AreEqual(new[] { first, second, third }, drives.Select(d => d.LocalPath).ToArray());
            Assert.AreEqual(3, drives.Select(d => d.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());
            Assert.IsTrue(drives.All(d => d.Name.Length is >= 1 and <= 8 && d.Name.All(char.IsAsciiLetterOrDigit)));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [TestMethod]
    public void Constructor_PreservesExplicitDesktopAndIndependentGatewayFields()
    {
        var plan = new RdpConnectionPlan(
            "desktop.example.com",
            3390,
            "operator",
            "EXAMPLE",
            1920,
            1080,
            new RdpGateway("gateway.example.com", 8443, "gateway-user", "GW"));

        Assert.AreEqual(1920, plan.DesktopWidth);
        Assert.AreEqual(1080, plan.DesktopHeight);
        Assert.IsNotNull(plan.Gateway);
        Assert.AreEqual("gateway.example.com", plan.Gateway.Host);
        Assert.AreEqual(8443, plan.Gateway.Port);
        Assert.AreEqual("gateway-user", plan.Gateway.Username);
        Assert.AreEqual("GW", plan.Gateway.Domain);
    }

    [TestMethod]
    public void Constructor_RejectsIncompleteDesktopSize()
    {
        Assert.Throws<ArgumentException>(
            () => new RdpConnectionPlan("host", 3389, "user", desktopWidth: 800));
        Assert.Throws<ArgumentException>(
            () => new RdpConnectionPlan("host", 3389, "user", desktopHeight: 600));
    }

    [TestMethod]
    public void Constructor_EnforcesBackendDesktopRangeAndPixelBudget()
    {
        Assert.AreEqual(7680 * 4320, RdpConnectionPlan.MaximumDesktopPixels);
        var maximum = new RdpConnectionPlan("host", 3389, "user", desktopWidth: 7680, desktopHeight: 4320);
        Assert.AreEqual(7680, maximum.DesktopWidth);
        Assert.AreEqual(4320, maximum.DesktopHeight);

        Assert.Throws<ArgumentOutOfRangeException>(
            () => new RdpConnectionPlan("host", 3389, "user", desktopWidth: 0, desktopHeight: 720));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new RdpConnectionPlan("host", 3389, "user", desktopWidth: 8193, desktopHeight: 720));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new RdpConnectionPlan("host", 3389, "user", desktopWidth: 1280, desktopHeight: 0));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new RdpConnectionPlan("host", 3389, "user", desktopWidth: 1280, desktopHeight: 8193));
    }

    [TestMethod]
    public void Constructor_RejectsMissingHostAndInvalidPort()
    {
        Assert.Throws<ArgumentException>(
            () => new RdpConnectionPlan(string.Empty, 3389, "user"));
        Assert.Throws<ArgumentException>(
            () => new RdpConnectionPlan("host", 3389, string.Empty));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new RdpConnectionPlan("host", 0, "user"));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new RdpConnectionPlan("host", 65536, "user"));
    }

    [TestMethod]
    public void Constructor_RejectsNulAndInvalidUtf16()
    {
        Assert.Throws<ArgumentException>(
            () => new RdpConnectionPlan("bad\0host", 3389, "user"));
        Assert.Throws<ArgumentException>(
            () => new RdpConnectionPlan("host", 3389, "bad\uD800user"));
        Assert.Throws<ArgumentException>(
            () => new RdpConnectionPlan("host", 3389, "user", "bad\uDC00domain"));
    }

    [TestMethod]
    public void Constructor_UsesNativeByteLimits()
    {
        var hostAtLimit = new RdpConnectionPlan(new string('h', 4096), 3389, "user");
        Assert.AreEqual(4096, hostAtLimit.Host.Length);
        Assert.Throws<ArgumentException>(
            () => new RdpConnectionPlan(new string('h', 4097), 3389, "user"));
        Assert.Throws<ArgumentException>(
            () => new RdpConnectionPlan(new string('中', 1366), 3389, "user"));

        var metadataAtLimit = new RdpConnectionPlan(
            "host",
            3389,
            new string('u', 32768));
        Assert.AreEqual(32768, metadataAtLimit.Username.Length);
        Assert.Throws<ArgumentException>(
            () => new RdpConnectionPlan("host", 3389, new string('u', 32769)));
    }

    [TestMethod]
    public void Gateway_RequiresIndependentHostAndUsername()
    {
        Assert.Throws<ArgumentException>(
            () => new RdpGateway(string.Empty, 443, "gateway-user"));
        var gatewayHostAtLimit = new RdpGateway(new string('g', 4096), 443, "gateway-user");
        Assert.AreEqual(4096, gatewayHostAtLimit.Host.Length);
        Assert.Throws<ArgumentException>(
            () => new RdpGateway(new string('g', 4097), 443, "gateway-user"));
        Assert.Throws<ArgumentException>(
            () => new RdpGateway("gateway", 443, string.Empty));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new RdpGateway("gateway", 0, "gateway-user"));
    }

    [TestMethod]
    public void Session_RequiresMatchingGatewayCredentialPresence()
    {
        var gatewayPlan = new RdpConnectionPlan(
            "desktop",
            3389,
            "operator",
            gateway: new RdpGateway("gateway", 443, "gateway-user"));
        using var login = SecretMaterial.FromString("login");
        using var gatewaySecret = SecretMaterial.FromString("gateway-secret");
        var factory = new FakeRdpManagedSessionFactory();

        Assert.Throws<ArgumentException>(
            () => new RdpSession(
                gatewayPlan,
                login,
                gatewaySecret: null,
                factory));
        Assert.Throws<ArgumentException>(
            () => new RdpSession(
                RdpTestFixtures.CreatePlan(),
                login,
                gatewaySecret,
                factory));
        Assert.AreEqual(0, factory.Attempts.Count);
    }

    [TestMethod]
    public void Session_RejectsEmptyRequiredGatewayCredentialBeforeCreate()
    {
        var plan = new RdpConnectionPlan(
            "desktop",
            3389,
            "operator",
            gateway: new RdpGateway("gateway", 443, "gateway-user"));
        using var login = SecretMaterial.FromString("login");
        using var gatewaySecret = SecretMaterial.FromUtf8Bytes([]);
        var factory = new FakeRdpManagedSessionFactory();

        Assert.Throws<ArgumentException>(
            () => new RdpSession(
                plan,
                login,
                gatewaySecret,
                factory));
        Assert.AreEqual(0, factory.Attempts.Count);
    }
}
