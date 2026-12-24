using System.Diagnostics;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Hosts;
using NestDeck.Rdp;
using NestDeck.ViewModels.Sessions;
using NestDeck.Views.Sessions;

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class RdpFramePresentationUiTests
{
    [TestMethod]
    public async Task VisibleSelectedFrames_AreCoalescedTowardSixtyHertz()
    {
        await RunUiAsync(async () =>
        {
            var fixture = await ConnectAsync();
            try
            {
                fixture.Session.SetPresentationContext(true, true);
                var presentedAt = new List<long>();
                var renderedSerials = SubscribeFrameCopies(fixture.Session, presentedAt);
                EmitFrame(fixture.Connection, 1);
                await WaitUntilAsync(
                    () => renderedSerials.Count == 1,
                    "The visible presentation did not render its first frame.");

                uint serial = 1;
                var stopwatch = Stopwatch.StartNew();
                do
                {
                    for (var index = 0; index < 4; index++)
                    {
                        EmitFrame(fixture.Connection, ++serial);
                    }

                    await Task.Delay(1);
                }
                while (stopwatch.Elapsed < TimeSpan.FromMilliseconds(100));

                await WaitUntilAsync(
                    () => renderedSerials[^1] == serial,
                    "The last presentation did not read the newest frame.");

                Assert.IsTrue(
                    renderedSerials.Count < serial,
                    "Every burst frame was presented instead of dropping queued old frames.");
                for (var index = 1; index < presentedAt.Count; index++)
                {
                    var interval = Stopwatch.GetElapsedTime(presentedAt[index - 1], presentedAt[index]);
                    Assert.IsTrue(
                        interval >= TimeSpan.FromMilliseconds(16),
                        $"Frames were presented {interval.TotalMilliseconds:F2} ms apart.");
                }
            }
            finally
            {
                await fixture.Session.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task DefaultPresentationContext_RequiresExplicitActivation()
    {
        await RunUiAsync(async () =>
        {
            var fixture = await ConnectAsync();
            try
            {
                var renderedSerials = SubscribeFrameCopies(fixture.Session);
                EmitFrame(fixture.Connection, 1);
                await Task.Delay(80);
                Dispatcher.UIThread.RunJobs();

                Assert.AreEqual(
                    0,
                    renderedSerials.Count,
                    "A session presented frames before the view supplied an explicit visible/active context.");
            }
            finally
            {
                await fixture.Session.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task InactiveContextsAndSelection_StopThenResumeWithOnlyTheLatestFrame()
    {
        await RunUiAsync(async () =>
        {
            var fixture = await ConnectAsync();
            try
            {
                fixture.Session.SetPresentationContext(true, true);
                var renderedSerials = SubscribeFrameCopies(fixture.Session);
                EmitFrame(fixture.Connection, 1);
                await WaitUntilAsync(
                    () => renderedSerials.Count == 1,
                    "The active presentation did not start.");

                fixture.Session.SetPresentationContext(false, true);
                EmitFrame(fixture.Connection, 2);
                EmitFrame(fixture.Connection, 3);
                await Task.Delay(80);
                Assert.AreEqual(
                    1,
                    renderedSerials.Count,
                    "A hidden presentation rendered frames.");

                fixture.Session.SetPresentationContext(true, false);
                EmitFrame(fixture.Connection, 4);
                await Task.Delay(80);
                Assert.AreEqual(
                    1,
                    renderedSerials.Count,
                    "A presentation in an inactive window rendered frames.");

                fixture.Session.SetPresentationContext(true, true);
                await WaitUntilAsync(
                    () => renderedSerials.Count == 2,
                    "Restoring the presentation context did not redraw the latest frame.");
                Assert.AreEqual(4UL, renderedSerials[^1]);

                fixture.Session.SetSelected(false);
                EmitFrame(fixture.Connection, 5);
                await Task.Delay(80);
                Assert.AreEqual(
                    2,
                    renderedSerials.Count,
                    "An unselected presentation rendered frames.");

                fixture.Session.SetSelected(true);
                await WaitUntilAsync(
                    () => renderedSerials.Count == 3,
                    "Reselecting the tab did not redraw the latest frame.");
                Assert.AreEqual(5UL, renderedSerials[^1]);
            }
            finally
            {
                await fixture.Session.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task AncestorHiddenViewport_StopsPresentationAndResumesOnlyLatestFrame()
    {
        await RunUiAsync(async () =>
        {
            var connection = new FakeRdpSessionConnection();
            var factory = new UiRdpConnectionFactory();
            factory.EnqueueConnection(connection);
            var session = new RdpSessionTabViewModel(CreateHost(), factory);
            await session.ConnectAsync();
            await WaitUntilAsync(
                () => session.IsConnected,
                "The fake RDP session did not connect.");

            var viewport = new RdpViewportView
            {
                DataContext = session,
            };
            var parent = new Grid
            {
                IsVisible = false,
                Children =
                {
                    viewport,
                },
            };
            var window = new Window
            {
                Width = 640,
                Height = 480,
                Content = parent,
            };
            try
            {
                window.Show();
                window.Activate();
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(
                    viewport.IsVisible,
                    "The viewport's own visibility changed instead of its ancestor's.");
                Assert.IsFalse(
                    viewport.IsEffectivelyVisible,
                    "The hidden ancestor did not hide the RDP viewport.");

                var renderedSerials = SubscribeFrameCopies(session);
                EmitFrame(connection, 1);
                EmitFrame(connection, 2);
                await Task.Delay(80);
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(
                    0,
                    renderedSerials.Count,
                    "A viewport below a hidden ancestor presented frames.");

                parent.IsVisible = true;
                await WaitUntilAsync(
                    () => renderedSerials.Count == 1,
                    "Restoring the hidden ancestor did not request the latest frame.");
                await Task.Delay(40);
                Dispatcher.UIThread.RunJobs();

                Assert.AreEqual(1, renderedSerials.Count);
                Assert.AreEqual(2UL, renderedSerials[0]);
            }
            finally
            {
                window.Close();
                await session.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task ReparentingViewport_ReevaluatesVisibilityAndShowsOnlyLatestFrame()
    {
        await RunUiAsync(async () =>
        {
            var connection = new FakeRdpSessionConnection();
            var factory = new UiRdpConnectionFactory();
            factory.EnqueueConnection(connection);
            var session = new RdpSessionTabViewModel(CreateHost(), factory);
            await session.ConnectAsync();
            await WaitUntilAsync(
                () => session.IsConnected,
                "The fake RDP session did not connect.");

            var viewport = new RdpViewportView
            {
                DataContext = session,
            };
            var hiddenParent = new Grid
            {
                IsVisible = false,
                Children =
                {
                    viewport,
                },
            };
            var window = new Window
            {
                Width = 640,
                Height = 480,
                Content = hiddenParent,
            };
            try
            {
                window.Show();
                window.Activate();
                Dispatcher.UIThread.RunJobs();
                var renderedSerials = SubscribeFrameCopies(session);
                EmitFrame(connection, 1);
                EmitFrame(connection, 2);
                await Task.Delay(80);
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(0, renderedSerials.Count);

                hiddenParent.Children.Remove(viewport);
                var visibleParent = new Grid
                {
                    Children =
                    {
                        viewport,
                    },
                };
                window.Content = visibleParent;
                await WaitUntilAsync(
                    () => renderedSerials.Count == 1,
                    "Reparenting to a visible ancestor did not request the latest frame.");

                Assert.AreEqual(2UL, renderedSerials[0]);
            }
            finally
            {
                window.Close();
                await session.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task ButtonFocus_DoesNotStopTheActiveWindowPresentation()
    {
        await RunUiAsync(async () =>
        {
            var connection = new FakeRdpSessionConnection();
            var factory = new UiRdpConnectionFactory();
            factory.EnqueueConnection(connection);
            var session = new RdpSessionTabViewModel(CreateHost(), factory);
            await session.ConnectAsync();
            await WaitUntilAsync(
                () => session.IsConnected,
                "The fake RDP session did not connect.");

            var viewport = new RdpViewportView
            {
                DataContext = session,
            };
            var button = new Button
            {
                Content = "Local",
                Width = 80,
                Height = 32,
            };
            var root = new Grid
            {
                Children =
                {
                    viewport,
                    button,
                },
            };
            var window = new Window
            {
                Width = 640,
                Height = 480,
                Content = root,
            };
            try
            {
                window.Show();
                window.Activate();
                button.Focus();
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(window.IsActive);
                Assert.IsTrue(button.IsFocused);

                var renderedSerials = SubscribeFrameCopies(session);
                EmitFrame(connection, 1);
                await WaitUntilAsync(
                    () => renderedSerials.Count == 1,
                    "Focus on a local button stopped frame presentation.");
                Assert.AreEqual(1UL, renderedSerials[0]);
            }
            finally
            {
                window.Close();
                await session.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task RapidContextEpochChanges_DoNotDropTheNewestFrame()
    {
        await RunUiAsync(async () =>
        {
            var fixture = await ConnectAsync();
            try
            {
                fixture.Session.SetPresentationContext(true, true);
                var renderedSerials = SubscribeFrameCopies(fixture.Session);
                EmitFrame(fixture.Connection, 1);
                await WaitUntilAsync(
                    () => renderedSerials.Count == 1,
                    "The active presentation did not start.");
                renderedSerials.Clear();

                fixture.Session.SetPresentationContext(false, true);
                EmitFrame(fixture.Connection, 2);
                fixture.Session.SetPresentationContext(true, true);
                fixture.Session.SetPresentationContext(false, true);
                fixture.Session.SetPresentationContext(true, true);
                EmitFrame(fixture.Connection, 3);

                await WaitUntilAsync(
                    () => renderedSerials.Count == 1,
                    "The newest frame was not presented after rapid context changes.");
                await Task.Delay(80);
                Dispatcher.UIThread.RunJobs();

                Assert.AreEqual(1, renderedSerials.Count);
                Assert.AreEqual(3UL, renderedSerials[0]);
            }
            finally
            {
                await fixture.Session.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task ActiveContextWithoutPendingFrames_StopsThePresentationTimer()
    {
        await RunUiAsync(async () =>
        {
            var fixture = await ConnectAsync();
            try
            {
                fixture.Session.SetPresentationContext(true, true);
                var renderedSerials = SubscribeFrameCopies(fixture.Session);
                EmitFrame(fixture.Connection, 1);
                await WaitUntilAsync(
                    () => renderedSerials.Count == 1,
                    "The active presentation did not start.");
                await Task.Delay(80);
                Dispatcher.UIThread.RunJobs();

                var timer = GetPresentationTimer(fixture.Session);
                Assert.IsTrue(
                    timer is null || !timer.IsEnabled,
                    "The 60 Hz timer kept waking after the latest-frame slot was empty.");
            }
            finally
            {
                await fixture.Session.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task FirstFrameBeforeConnected_IsPresentedOnceConnected()
    {
        await RunUiAsync(async () =>
        {
            var fixture = await ConnectAsync(emitConnectedOnStart: false);
            try
            {
                fixture.Session.SetPresentationContext(true, true);
                var renderedSerials = SubscribeFrameCopies(fixture.Session);
                EmitFrame(fixture.Connection, 1);
                await Task.Delay(80);
                Assert.AreEqual(
                    0,
                    renderedSerials.Count,
                    "A frame was presented before the session connected.");

                fixture.Connection.EmitConnected();
                await WaitUntilAsync(
                    () => fixture.Session.IsConnected,
                    "The fake RDP session did not connect.");
                await WaitUntilAsync(
                    () => renderedSerials.Count == 1,
                    "Connecting did not request the latest pre-connect frame.");
                Assert.AreEqual(1UL, renderedSerials[0]);
            }
            finally
            {
                await fixture.Session.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task DisconnectAndReconnect_StopsTheOldConnectionAndStartsFromTheNewFrame()
    {
        await RunUiAsync(async () =>
        {
            var first = new FakeRdpSessionConnection();
            var second = new FakeRdpSessionConnection();
            var factory = new UiRdpConnectionFactory();
            factory.EnqueueConnection(first);
            factory.EnqueueConnection(second);
            var session = new RdpSessionTabViewModel(CreateHost(), factory);
            try
            {
                session.SetPresentationContext(true, true);
                var renderedSerials = SubscribeFrameCopies(session);
                await session.ConnectAsync();
                await WaitUntilAsync(
                    () => session.IsConnected,
                    "The first RDP connection did not connect.");
                EmitFrame(first, 1);
                await WaitUntilAsync(
                    () => renderedSerials.Count == 1,
                    "The first RDP connection did not present its frame.");

                first.EmitDisconnected("network");
                await WaitUntilAsync(
                    () => session.State == RdpSessionState.Disconnected,
                    "The fake RDP connection did not disconnect.");
                EmitFrame(first, 2);
                await Task.Delay(80);
                Assert.AreEqual(
                    1,
                    renderedSerials.Count,
                    "The disconnected presentation produced a late frame.");

                await session.ConnectAsync();
                await WaitUntilAsync(
                    () => session.IsConnected && factory.CreateCount == 2,
                    "The RDP tab did not reconnect with a new connection.");
                EmitFrame(second, 1);
                await WaitUntilAsync(
                    () => renderedSerials.Count == 2,
                    "The reconnected presentation did not read the new connection's frame.");
                Assert.AreEqual(1UL, renderedSerials[^1]);
            }
            finally
            {
                await session.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task Dispose_ClearsAPendingFrameWithoutLatePresentation()
    {
        await RunUiAsync(async () =>
        {
            var fixture = await ConnectAsync();
            var renderedSerials = SubscribeFrameCopies(fixture.Session);
            fixture.Session.SetPresentationContext(false, true);
            EmitFrame(fixture.Connection, 1);
            fixture.Session.SetPresentationContext(true, true);
            await fixture.Session.DisposeAsync();
            await Task.Delay(80);
            Dispatcher.UIThread.RunJobs();

            Assert.AreEqual(
                0,
                renderedSerials.Count,
                "Dispose allowed a queued frame to be presented.");
        });
    }

    [TestMethod]
    public void UiCopy_DoesNotPromiseRemoteSixtyFps()
    {
        var root = FindRepositoryRoot();
        var files = Directory
            .EnumerateFiles(
                Path.Combine(root.FullName, "src", "NestDeck"),
                "*.axaml",
                SearchOption.AllDirectories)
            .Concat([
                Path.Combine(root.FullName, "src", "NestDeck", "Resources", "Strings.resx"),
                Path.Combine(root.FullName, "src", "NestDeck", "Resources", "Strings.zh-Hans.resx"),
            ]);

        string[] promises = ["60fps", "60 fps", "60hz", "60 hz", "60帧", "60 帧"];
        foreach (var file in files)
        {
            var text = File.ReadAllText(file);
            foreach (var promise in promises)
            {
                Assert.IsFalse(
                    text.Contains(promise, StringComparison.OrdinalIgnoreCase),
                    $"{file} contains the unsupported UI frame-rate promise '{promise}'.");
            }
        }
    }

    private static async Task<RdpSessionFixture> ConnectAsync(
        bool emitConnectedOnStart = true)
    {
        var connection = new FakeRdpSessionConnection
        {
            EmitConnectedOnStart = emitConnectedOnStart,
        };
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(connection);
        var session = new RdpSessionTabViewModel(CreateHost(), factory);
        await session.ConnectAsync();
        if (emitConnectedOnStart)
        {
            await WaitUntilAsync(
                () => session.IsConnected,
                "The fake RDP session did not connect.");
        }

        return new RdpSessionFixture(session, connection);
    }

    private static List<ulong> SubscribeFrameCopies(
        RdpSessionTabViewModel session,
        List<long>? presentedAt = null)
    {
        var renderedSerials = new List<ulong>();
        session.FrameAvailable += (_, _) =>
        {
            var timestamp = Stopwatch.GetTimestamp();
            if (session.LatestFrame is not { } frame)
            {
                return;
            }

            var destination = new byte[frame.Height * frame.Stride];
            var result = session.CopyFrame(
                destination,
                frame.Stride,
                frame);
            if (result.Status == RdpOperationStatus.Ok &&
                result.Frame is { } copied)
            {
                renderedSerials.Add(copied.Serial);
                presentedAt?.Add(timestamp);
            }
        };
        return renderedSerials;
    }

    private static void EmitFrame(
        FakeRdpSessionConnection connection,
        ulong serial)
    {
        var frame = new RdpFrameInfo(2, 2, 8, 1, serial, null);
        connection.EmitFrame(
            frame,
            [36, 112, 210, 255, 36, 112, 210, 255,
             36, 112, 210, 255, 36, 112, 210, 255]);
    }

    private static DispatcherTimer? GetPresentationTimer(
        RdpSessionTabViewModel session)
    {
        return typeof(RdpSessionTabViewModel)
            .GetField(
                "_framePresentationTimer",
                BindingFlags.Instance | BindingFlags.NonPublic)
            ?.GetValue(session) as DispatcherTimer;
    }

    private static HostProfile CreateHost()
    {
        return new HostProfile
        {
            Name = "Presentation lab",
            Address = "198.51.100.120",
            Port = 3389,
            Username = "administrator",
            Protocol = ConnectionProtocol.Rdp,
            Tags = [],
            Notes = string.Empty,
        };
    }

    private static DirectoryInfo FindRepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null &&
               !File.Exists(Path.Combine(directory.FullName, "NestDeck.slnx")))
        {
            directory = directory.Parent;
        }

        return directory
            ?? throw new AssertFailedException(
                "The repository root was not found.");
    }

    private static Task RunUiAsync(Func<Task> action)
    {
        return UiTestRunner.RunAsync(action);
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

            await Task.Delay(10);
        }
    }

    private sealed record RdpSessionFixture(
        RdpSessionTabViewModel Session,
        FakeRdpSessionConnection Connection);
}
