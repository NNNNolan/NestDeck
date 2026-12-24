using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Mobile.Platform;
using NestDeck.Mobile.Services;

namespace NestDeck.Mobile.Tests;

[TestClass]
public sealed class RdpViewportPlannerTests
{
    [TestMethod]
    public void GetLandscape_AlwaysReturnsLandscapeViewport()
    {
        var viewport = RdpViewportPlanner.GetLandscape(
            new MobileViewport(1080, 2340));

        Assert.IsGreaterThan(
            viewport.Height,
            viewport.Width);
        Assert.AreEqual(0, viewport.Width % 2);
        Assert.AreEqual(0, viewport.Height % 2);
    }

    [TestMethod]
    public void Fit_ScalesIntoMaximumDesktopSize()
    {
        var viewport = RdpViewportPlanner.Fit(
            new MobileViewport(3840, 2160));

        Assert.AreEqual(1920, viewport.Width);
        Assert.AreEqual(1080, viewport.Height);
    }

    [TestMethod]
    public void Fit_KeepsPortraitAspectRatio()
    {
        var viewport = RdpViewportPlanner.Fit(
            new MobileViewport(1080, 2400));

        Assert.IsLessThan(viewport.Height, viewport.Width);
        Assert.AreEqual(486, viewport.Width);
        Assert.AreEqual(1080, viewport.Height);
    }

    [TestMethod]
    public void Fit_ClampsTinyTransientSizesToRdpDisplayMinimum()
    {
        var viewport = RdpViewportPlanner.Fit(
            new MobileViewport(12, 8));

        Assert.AreEqual(200, viewport.Width);
        Assert.AreEqual(200, viewport.Height);
    }

    [TestMethod]
    public async Task StartOrderedAsync_RequestsLandscapeCreatesSessionResizesThenStarts()
    {
        var order = new List<string>();
        var viewport = new MobileViewport(1680, 560);

        var result = await RdpSessionStarter.StartOrderedAsync(
            token =>
            {
                Assert.AreEqual(default, token);
                order.Add("landscape");
                return ValueTask.CompletedTask;
            },
            token =>
            {
                order.Add("create");
                return ValueTask.FromResult("session");
            },
            (session, size, token) =>
            {
                Assert.AreEqual("session", session);
                Assert.AreEqual(viewport, size);
                order.Add("resize");
                return Task.CompletedTask;
            },
            session =>
            {
                Assert.AreEqual("session", session);
                order.Add("start");
            },
            viewport,
            CancellationToken.None);

        Assert.AreEqual("session", result);
        CollectionAssert.AreEqual(
            new[] { "landscape", "create", "resize", "start" },
            order);
    }

    [TestMethod]
    public void MatchesOrientation_FiltersStalePortraitLayoutWhileLandscapeRequested()
    {
        Assert.IsFalse(MobileRdpSession.MatchesOrientation(
            new MobileViewport(486, 1080),
            MobileOrientation.Landscape));
        Assert.IsTrue(MobileRdpSession.MatchesOrientation(
            new MobileViewport(1920, 864),
            MobileOrientation.Landscape));
        Assert.IsFalse(MobileRdpSession.MatchesOrientation(
            new MobileViewport(1920, 864),
            MobileOrientation.Portrait));
        Assert.IsTrue(MobileRdpSession.MatchesOrientation(
            new MobileViewport(486, 1080),
            MobileOrientation.Portrait));
    }

    [TestMethod]
    public async Task StartOrderedAsync_RejectsPortraitInitialViewport()
    {
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () =>
            await RdpSessionStarter.StartOrderedAsync(
                _ => ValueTask.CompletedTask,
                _ => ValueTask.FromResult(1),
                (_, _, _) => Task.CompletedTask,
                _ => { },
                new MobileViewport(720, 1280),
                CancellationToken.None));
    }
}
