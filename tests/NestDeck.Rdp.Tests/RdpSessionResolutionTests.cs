using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Protocols.Rdp;

namespace NestDeck.Rdp.Tests;

[TestClass]
public sealed class RdpSessionResolutionTests
{
    [TestMethod]
    public async Task SessionStart_UsesTcpWithDynamicResolution()
    {
        await using var fixture = await RdpTestFixtures.CreateConnectedSessionAsync();

        var options = fixture.Factory.Attempts.Single();
        Assert.AreEqual(RdpTransportMode.Tcp, options.Transport);
        Assert.IsTrue(options.DynamicResolution);
    }

    [TestMethod]
    public async Task ViewportBeforeStart_OverridesImportedSizeAndSetsScale()
    {
        var plan = new RdpConnectionPlan(
            "desktop.example.com", 3389, "operator",
            desktopWidth: 1920, desktopHeight: 1080);
        await using var fixture = RdpTestFixtures.CreateSession(plan);

        await fixture.Session.RequestResizeAsync(900, 650, 150);
        await fixture.StartAndWaitConnectedAsync();

        var options = fixture.Factory.Attempts.Single();
        Assert.AreEqual(900, options.Width);
        Assert.AreEqual(650, options.Height);
        Assert.AreEqual(150, options.DesktopScaleFactor);
        Assert.AreEqual(1920, fixture.Plan.DesktopWidth);
    }

    [TestMethod]
    public async Task NoViewport_PreservesExplicitInitialSize()
    {
        var plan = new RdpConnectionPlan(
            "desktop.example.com", 3389, "operator",
            desktopWidth: 1920, desktopHeight: 1080);
        await using var fixture = RdpTestFixtures.CreateSession(plan);

        await fixture.StartAndWaitConnectedAsync();

        var options = fixture.Factory.Attempts.Single();
        Assert.AreEqual(1920, options.Width);
        Assert.AreEqual(1080, options.Height);
        Assert.AreEqual(100, options.DesktopScaleFactor);
    }

    [TestMethod]
    public async Task ConnectedViewport_ForwardsSizeAndScaleToManagedSession()
    {
        await using var fixture = await RdpTestFixtures.CreateConnectedSessionAsync();

        await fixture.Session.RequestResizeAsync(1100, 750, 175);

        Assert.AreEqual((1100, 750, 175), fixture.Managed.ResizeRequests.Single());
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            fixture.Session.RequestResizeAsync(9000, 750, 175));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            fixture.Session.RequestResizeAsync(1100, 750, 0));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            fixture.Session.RequestResizeAsync(1100, 750, 175, cancelled.Token));
        Assert.AreEqual(1, fixture.Managed.ResizeRequests.Count);
    }
}
