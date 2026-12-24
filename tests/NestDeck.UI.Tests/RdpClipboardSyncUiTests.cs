using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Hosts;
using NestDeck.Styles;
using NestDeck.ViewModels.Sessions;
using NestDeck.Views.Sessions;

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class RdpClipboardSyncUiTests
{
    [TestMethod]
    public async Task RemoteClipboardText_WritesToLocalClipboard()
    {
        await UiTestRunner.RunAsync(async () =>
        {
            Palette.Apply(dark: false);
            var fixture = CreateFixture();
            try
            {
                fixture.Window.Show();
                fixture.Window.Activate();
                await WaitUntilAsync(
                    () => fixture.View.ViewportControl.IsEffectivelyVisible,
                    "The RDP viewport did not become visible.");
                await fixture.Session.ConnectAsync();
                await WaitUntilAsync(
                    () => fixture.Session.IsConnected,
                    "The fake RDP session did not connect.");
                Dispatcher.UIThread.RunJobs();

                var clipboard = GetClipboard(fixture.Window);
                const string localText = "local before";
                const string remoteText = "远端复制文本\r\n第二行";
                await clipboard.SetTextAsync(localText);
                Assert.AreEqual(localText, await clipboard.TryGetTextAsync());

                fixture.Connection.EmitFault(new TimeoutException(), "clipboard worker", isClipboard: true);
                await WaitUntilAsync(() => fixture.Session.HasNotice, "Missing clipboard failure notice.");
                Assert.IsTrue(fixture.Session.IsConnected);
                Assert.IsFalse(fixture.Connection.IsDisposed);
                fixture.Connection.EmitClipboardText(remoteText, 1);
                await WaitForClipboardTextAsync(clipboard, remoteText);
            }
            finally
            {
                fixture.Window.Close();
                await fixture.Session.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task RemoteClipboardText_IgnoresInactiveContexts()
    {
        await UiTestRunner.RunAsync(async () =>
        {
            Palette.Apply(dark: false);
            var fixture = CreateFixture();
            try
            {
                fixture.Window.Show();
                fixture.Window.Activate();
                await WaitUntilAsync(
                    () => fixture.View.ViewportControl.IsEffectivelyVisible,
                    "The RDP viewport did not become visible.");
                await fixture.Session.ConnectAsync();
                await WaitUntilAsync(
                    () => fixture.Session.IsConnected,
                    "The fake RDP session did not connect.");
                Dispatcher.UIThread.RunJobs();

                var clipboard = GetClipboard(fixture.Window);
                const string localText = "local before";
                await clipboard.SetTextAsync(localText);

                fixture.Session.SetSelected(false);
                fixture.Connection.EmitClipboardText("unselected", 1);
                await AssertClipboardStaysAsync(clipboard, localText);

                fixture.Session.SetSelected(true);
                fixture.View.IsVisible = false;
                await WaitUntilAsync(
                    () => !fixture.View.ViewportControl.IsEffectivelyVisible,
                    "The RDP viewport did not hide.");
                fixture.Connection.EmitClipboardText("hidden", 2);
                await AssertClipboardStaysAsync(clipboard, localText);

                fixture.View.IsVisible = true;
                await WaitUntilAsync(
                    () => fixture.View.ViewportControl.IsEffectivelyVisible,
                    "The RDP viewport did not become visible again.");
                fixture.Connection.EmitDisconnected("network");
                await WaitUntilAsync(
                    () => !fixture.Session.IsConnected,
                    "The fake RDP session did not disconnect.");
                fixture.Connection.EmitClipboardText("disconnected", 3);
                await AssertClipboardStaysAsync(clipboard, localText);
            }
            finally
            {
                fixture.Window.Close();
                await fixture.Session.DisposeAsync();
            }
        });
    }

    private static RdpClipboardFixture CreateFixture()
    {
        var connection = new FakeRdpSessionConnection();
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(connection);
        var session = new RdpSessionTabViewModel(CreateHost(), factory);
        var view = new RdpSessionView
        {
            DataContext = session,
        };
        var window = new Window
        {
            Width = 640,
            Height = 480,
            Content = view,
        };
        return new RdpClipboardFixture(window, view, session, connection);
    }

    private static HostProfile CreateHost()
    {
        return new HostProfile
        {
            Id = Guid.NewGuid(),
            Name = "Clipboard sync",
            Address = "[REDACTED]",
            Port = 3389,
            Username = "operator",
            Protocol = ConnectionProtocol.Rdp,
        };
    }

    private static IClipboard GetClipboard(Window window)
    {
        return TopLevel.GetTopLevel(window)?.Clipboard
            ?? throw new AssertFailedException(
                "The headless window did not expose a clipboard.");
    }

    private static async Task WaitForClipboardTextAsync(
        IClipboard clipboard,
        string expected)
    {
        var stopwatch = Stopwatch.StartNew();
        string? actual = null;
        while (stopwatch.Elapsed <= TimeSpan.FromSeconds(3))
        {
            Dispatcher.UIThread.RunJobs();
            actual = await clipboard.TryGetTextAsync();
            if (actual == expected)
            {
                return;
            }

            await Task.Delay(10);
        }

        Assert.Fail(
            $"Expected clipboard text '{expected}', got '{actual}'.");
    }

    private static async Task AssertClipboardStaysAsync(
        IClipboard clipboard,
        string expected)
    {
        await Task.Delay(80);
        Dispatcher.UIThread.RunJobs();
        Assert.AreEqual(expected, await clipboard.TryGetTextAsync());
    }

    private static async Task WaitUntilAsync(
        Func<bool> condition,
        string failureMessage)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            if (stopwatch.Elapsed > TimeSpan.FromSeconds(3))
            {
                Assert.Fail(failureMessage);
            }

            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }
    }

    private sealed record RdpClipboardFixture(
        Window Window,
        RdpSessionView View,
        RdpSessionTabViewModel Session,
        FakeRdpSessionConnection Connection);
}
