using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Hosts;
using NestDeck.Rdp;
using NestDeck.Models.Sessions;
using NestDeck.Resources;
using NestDeck.Styles;
using NestDeck.ViewModels.Sessions;
using NestDeck.Views.Sessions;

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class RdpViewportResolutionUiTests
{
    [TestMethod]
    public void ViewportCalculation_UsesPhysicalPixelsAndScale()
    {
        Assert.AreEqual((1002, 750, 125),
            RdpViewportView.CalculateViewportSize(new Size(801.5, 600), 1.25)!.Value);
        Assert.AreEqual((1602, 1200, 200),
            RdpViewportView.CalculateViewportSize(new Size(801.5, 600), 2)!.Value);
        var large = RdpViewportView.CalculateViewportSize(new Size(10000, 10000), 6)!.Value;
        Assert.AreEqual(500, large.ScalePercent);
        Assert.IsTrue((long)large.Width * large.Height <= RdpConnectionPlan.MaximumDesktopPixels);
        var capped = RdpViewportView.CalculateViewportSize(new Size(8192, 8192), 1)!.Value;
        Assert.AreEqual(100, capped.ScalePercent);
        Assert.IsTrue((long)capped.Width * capped.Height <= RdpConnectionPlan.MaximumDesktopPixels);
        Assert.IsNull(RdpViewportView.CalculateViewportSize(new Size(0, 600), 1));
        Assert.IsNull(RdpViewportView.CalculateViewportSize(new Size(double.NaN, 600), 1));
        Assert.IsNull(RdpViewportView.CalculateViewportSize(new Size(800, 600), double.NaN));
    }

    [TestMethod]
    public async Task ActualViewport_InitialAndResizedDesktopExcludeStatusRail()
    {
        await UiTestRunner.RunAsync(async () =>
        {
            Palette.Apply(dark: false);
            var connection = new FakeRdpSessionConnection();
            var factory = new UiRdpConnectionFactory();
            factory.EnqueueConnection(connection);
            var session = new RdpSessionTabViewModel(CreateHost(), factory);
            var view = new RdpSessionView { DataContext = session };
            var window = new Window { Width = 640, Height = 480, Content = view };
            try
            {
                window.Show();
                await WaitUntilAsync(() => view.ViewportControl.Bounds.Width > 0);
                Dispatcher.UIThread.RunJobs();
                var initial = RdpViewportView.CalculateViewportSize(
                    view.ViewportControl.Bounds.Size, window.RenderScaling)!.Value;
                Assert.AreEqual(view.Bounds.Width, view.ViewportControl.Bounds.Width, 0.1);
                Assert.AreEqual(view.Bounds.Height - 28, view.ViewportControl.Bounds.Height, 0.1);

                await session.ConnectAsync();
                Assert.AreEqual(initial, connection.ViewportAtStart!.Value);
                await WaitUntilAsync(() => connection.ResizeRequests.Count >= 2);

                window.Width = 1440;
                window.Height = 900;
                await WaitUntilAsync(() => view.ViewportControl.Bounds.Width > 700);
                Assert.AreEqual(view.Bounds.Width, view.ViewportControl.Bounds.Width, 0.1);
                Assert.AreEqual(view.Bounds.Height - 28, view.ViewportControl.Bounds.Height, 0.1);
                var resized = RdpViewportView.CalculateViewportSize(
                    view.ViewportControl.Bounds.Size, window.RenderScaling)!.Value;
                await WaitUntilAsync(() => connection.ResizeRequests.LastOrDefault() == resized);
                Assert.AreNotEqual(initial, resized);
            }
            finally
            {
                window.Close();
                await session.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task LateInitialViewport_UsesLatestBeforeStartAndAgainAfterConnected()
    {
        await UiTestRunner.RunAsync(async () =>
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<IRdpSessionConnection>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var connection = new FakeRdpSessionConnection { EmitConnectedOnStart = false };
            var factory = new UiRdpConnectionFactory();
            factory.Enqueue(async (_, _, _, token) =>
            {
                entered.SetResult();
                return await release.Task.WaitAsync(token);
            });
            await using var session = new RdpSessionTabViewModel(CreateHost(), factory);
            var connect = session.ConnectAsync();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            session.SetViewportSize(800, 600, 100);
            session.SetViewportSize(900, 650, 150);
            release.SetResult(connection);
            await connect;
            Assert.AreEqual((900, 650, 150), connection.ViewportAtStart!.Value);

            session.SetViewportSize(1000, 700, 175);
            await WaitUntilAsync(() => connection.ResizeRequests.Count >= 2);
            var cachedRequests = connection.ResizeRequests.Count;
            connection.EmitStatus(new RdpSessionStatus { State = RdpSessionState.Connected });
            await WaitUntilAsync(() => connection.ResizeRequests.Count > cachedRequests);
            Assert.AreEqual((1000, 700, 175), connection.ResizeRequests.Last());
        });
    }

    [TestMethod]
    public async Task ContinuousViewportChanges_AreSerializedAndMergedIncludingScaleOnlyChanges()
    {
        await UiTestRunner.RunAsync(async () =>
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var active = 0;
            var maximumActive = 0;
            var calls = 0;
            var connection = new FakeRdpSessionConnection
            {
                ResizeHandler = async (_, _, _, token) =>
                {
                    var currentActive = Interlocked.Increment(ref active);
                    maximumActive = Math.Max(maximumActive, currentActive);
                    try
                    {
                        if (Interlocked.Increment(ref calls) == 1)
                        {
                            entered.SetResult();
                            await release.Task.WaitAsync(token);
                        }
                    }
                    finally
                    {
                        Interlocked.Decrement(ref active);
                    }
                },
            };
            var factory = new UiRdpConnectionFactory();
            factory.EnqueueConnection(connection);
            await using var session = new RdpSessionTabViewModel(CreateHost(), factory);
            await session.ConnectAsync();
            session.SetViewportSize(640, 480, 100);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            session.SetViewportSize(800, 600, 100);
            session.SetViewportSize(1024, 768, 150);
            session.SetViewportSize(1024, 768, 150);
            release.SetResult();
            await WaitUntilAsync(() => connection.ResizeRequests.Count == 2);
            Assert.AreEqual((1024, 768, 150), connection.ResizeRequests.Last());

            session.SetViewportSize(1024, 768, 175);
            await WaitUntilAsync(() => connection.ResizeRequests.Count == 3);
            session.SetViewportSize(1024, 768, 175);
            await Task.Delay(250);
            Assert.AreEqual(3, connection.ResizeRequests.Count);
            Assert.AreEqual((1024, 768, 175), connection.ResizeRequests.Last());
            Assert.AreEqual(1, maximumActive);
        });
    }

    [TestMethod]
    public async Task ResizeFailure_ShowsNoticeAndKeepsConnectedSession()
    {
        await UiTestRunner.RunAsync(async () =>
        {
            var connection = new FakeRdpSessionConnection
            {
                ResizeHandler = (_, _, _, _) => Task.FromException(
                    new InvalidOperationException("Display resize failed.")),
            };
            var factory = new UiRdpConnectionFactory();
            factory.EnqueueConnection(connection);
            await using var session = new RdpSessionTabViewModel(CreateHost(), factory);
            await session.ConnectAsync();
            session.SetViewportSize(640, 480, 100);

            await WaitUntilAsync(() => session.Notice == Strings.Get("RdpResizeFailed"));
            Assert.IsTrue(session.IsConnected);
        });
    }

    private static HostProfile CreateHost() => new()
    {
        Id = Guid.NewGuid(),
        Name = "Desktop",
        Address = "198.51.100.20",
        Port = 3389,
        Username = "operator",
        Protocol = ConnectionProtocol.Rdp,
    };

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var timeout = Stopwatch.StartNew();
        while (!condition())
        {
            if (timeout.Elapsed > TimeSpan.FromSeconds(5))
            {
                Assert.Fail("The RDP viewport update did not complete.");
            }

            await Task.Delay(25);
        }
    }
}
