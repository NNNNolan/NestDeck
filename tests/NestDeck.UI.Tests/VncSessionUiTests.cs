using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Hosts;
using NestDeck.Core.Security;
using NestDeck.Services.Sessions;
using NestDeck.Models.Sessions;
using NestDeck.Resources;
using NestDeck.ViewModels.Sessions;
using NestDeck.Views.Sessions;
using NestDeck.Protocols.Vnc;

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class VncSessionUiTests
{
    [TestMethod]
    public async Task Clipboard_FailureRetriesAndRemoteTextDoesNotLoopBack()
    {
        await RunUiAsync(async () =>
        {
            Strings.UseCulture(System.Globalization.CultureInfo.GetCultureInfo("en"));
            var session = new FakeVncSession();
            var tab = new VncSessionTabViewModel(
                CreateHost(),
                new UiVncSessionFactory(session));
            try
            {
                await tab.ConnectAsync();
                Assert.IsTrue(tab.IsConnected);

                var attempts = 0;
                session.SendClipboardHandler = (_, _) =>
                    ++attempts == 1
                        ? Task.FromException(new IOException("clipboard busy"))
                        : Task.CompletedTask;

                await tab.SendLocalClipboardAsync("alpha");
                Assert.AreEqual(1, session.ClipboardSendAttempts.Count);
                Assert.IsTrue(tab.HasNotice);

                await tab.SendLocalClipboardAsync("alpha");
                Assert.AreEqual(2, session.ClipboardSendAttempts.Count);

                await tab.SendLocalClipboardAsync("alpha");
                Assert.AreEqual(
                    2,
                    session.ClipboardSendAttempts.Count,
                    "Only a successfully sent clipboard value may be cached.");

                var received = new List<string>();
                tab.ClipboardTextReceived += received.Add;
                session.RaiseClipboardReceived("from-remote");
                await WaitUntilAsync(
                    () => received.SequenceEqual(["from-remote"]),
                    "The remote clipboard text was not delivered.");

                await tab.SendLocalClipboardAsync("from-remote");
                Assert.AreEqual(
                    2,
                    session.ClipboardSendAttempts.Count,
                    "Remote clipboard text was sent back to the server.");
            }
            finally
            {
                await tab.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task Clipboard_OversizedTextIsRejectedWithoutReplacingCachedValue()
    {
        await RunUiAsync(async () =>
        {
            Strings.UseCulture(System.Globalization.CultureInfo.GetCultureInfo("en"));
            var session = new FakeVncSession();
            var tab = new VncSessionTabViewModel(
                CreateHost(),
                new UiVncSessionFactory(session));
            try
            {
                await tab.ConnectAsync();
                await tab.SendLocalClipboardAsync("small");
                Assert.AreEqual(1, session.ClipboardSendAttempts.Count);

                await tab.SendLocalClipboardAsync(new string('x', 256 * 1024 + 1));
                Assert.AreEqual(1, session.ClipboardSendAttempts.Count);
                Assert.AreEqual(Strings.Get("VncClipboardTooLarge"), tab.Notice);

                await tab.SendLocalClipboardAsync("small");
                Assert.AreEqual(
                    1,
                    session.ClipboardSendAttempts.Count,
                    "The rejected oversized text replaced the cached clipboard value.");
            }
            finally
            {
                await tab.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task Clipboard_RemoteUpdateDuringLocalSendWinsOverCompletedSend()
    {
        await RunUiAsync(async () =>
        {
            Strings.UseCulture(System.Globalization.CultureInfo.GetCultureInfo("en"));
            var session = new FakeVncSession();
            var sendStarted = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var completeSend = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            session.SendClipboardHandler = async (_, _) =>
            {
                sendStarted.TrySetResult();
                await completeSend.Task.ConfigureAwait(false);
            };
            var tab = new VncSessionTabViewModel(
                CreateHost(),
                new UiVncSessionFactory(session));
            try
            {
                await tab.ConnectAsync();
                var pendingSend = tab.SendLocalClipboardAsync("local");
                await sendStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

                var received = new List<string>();
                tab.ClipboardTextReceived += received.Add;
                session.RaiseClipboardReceived("remote");
                await WaitUntilAsync(
                    () => received.SequenceEqual(["remote"]),
                    "The remote clipboard update was not delivered.");

                completeSend.SetResult();
                await pendingSend;
                session.SendClipboardHandler = null;

                await tab.SendLocalClipboardAsync("remote");
                Assert.AreEqual(
                    1,
                    session.ClipboardSendAttempts.Count,
                    "A completed local clipboard send overwrote a newer remote update.");
            }
            finally
            {
                completeSend.TrySetResult();
                await tab.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task ManualAndNaturalDisconnect_DisposeSessionAndClearRuntime()
    {
        await RunUiAsync(async () =>
        {
            Strings.UseCulture(System.Globalization.CultureInfo.GetCultureInfo("en"));
            var manualSession = new FakeVncSession();
            var manual = new VncSessionTabViewModel(
                CreateHost("Manual VNC"),
                new UiVncSessionFactory(manualSession));
            try
            {
                await manual.ConnectAsync();
                await manual.DisconnectCommand.ExecuteAsync(null);

                Assert.AreEqual(VncSessionUiState.Disconnected, manual.State);
                Assert.IsFalse(manual.HasSession);
                Assert.AreEqual(1, manualSession.DisposeCount);
                Assert.IsFalse(manualSession.IsConnected);
            }
            finally
            {
                await manual.DisposeAsync();
            }

            var remoteSession = new FakeVncSession();
            var remote = new VncSessionTabViewModel(
                CreateHost("Remote VNC"),
                new UiVncSessionFactory(remoteSession));
            try
            {
                await remote.ConnectAsync();
                remoteSession.IsConnected = false;
                remoteSession.RaiseDisconnected(null);
                await WaitUntilAsync(
                    () => remote.State == VncSessionUiState.Disconnected &&
                          !remote.HasSession,
                    "A server-side VNC disconnect did not release the session.");

                Assert.AreEqual(1, remoteSession.DisposeCount);
            }
            finally
            {
                await remote.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task DisposeRetry_ReleasesFailedSessionOnceWithoutRedundantDispose()
    {
        await RunUiAsync(async () =>
        {
            Strings.UseCulture(System.Globalization.CultureInfo.GetCultureInfo("en"));
            var failingSession = new FakeVncSession
            {
                DisposeFailuresRemaining = 1
            };
            var retrying = new VncSessionTabViewModel(
                CreateHost("Retry VNC"),
                new UiVncSessionFactory(failingSession));
            await retrying.ConnectAsync();

            await Assert.ThrowsExactlyAsync<AggregateException>(
                async () => await retrying.DisposeAsync());
            Assert.AreEqual(1, failingSession.DisposeCount);

            await retrying.DisposeAsync();
            Assert.AreEqual(2, failingSession.DisposeCount);

            var stableSession = new FakeVncSession();
            var stable = new VncSessionTabViewModel(
                CreateHost("Stable VNC"),
                new UiVncSessionFactory(stableSession));
            await stable.ConnectAsync();
            await stable.DisposeAsync();
            await stable.DisposeAsync();
            Assert.AreEqual(
                1,
                stableSession.DisposeCount,
                "A completed VNC dispose was repeated.");
        });
    }

    [TestMethod]
    [DataRow(true, true)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    public async Task CredentialPrompt_OnlyRequiresAndReturnsMissingFields(
        bool usernameRequired,
        bool passwordRequired)
    {
        await RunUiAsync(async () =>
        {
            var interaction = new VncConnectionInteractionViewModel();
            try
            {
                var response = interaction.RequestCredentialAsync(
                    new VncCredentialRequest(
                        CreateHost(),
                        UsernameRequired: usernameRequired,
                        PasswordRequired: passwordRequired),
                    CancellationToken.None);
                await WaitUntilAsync(() => interaction.IsCredentialDialogOpen, "Missing VNC prompt.");
                Assert.AreEqual(usernameRequired, interaction.UsernameRequired);
                Assert.AreEqual(passwordRequired, interaction.PasswordRequired);
                Assert.IsFalse(interaction.ConfirmCredentialCommand.CanExecute(null));
                if (usernameRequired)
                {
                    interaction.CredentialUsername = "  ";
                    Assert.IsFalse(interaction.ConfirmCredentialCommand.CanExecute(null));
                    interaction.CredentialUsername = " operator ";
                }

                if (passwordRequired)
                {
                    Assert.IsFalse(interaction.ConfirmCredentialCommand.CanExecute(null));
                    interaction.CredentialValue = "typed-secret";
                }

                Assert.IsTrue(interaction.ConfirmCredentialCommand.CanExecute(null));
                interaction.ConfirmCredentialCommand.Execute(null);
                using var credentials = await response;
                Assert.IsNotNull(credentials);
                Assert.AreEqual(usernameRequired ? "operator" : null, credentials.Username);
                Assert.AreEqual(passwordRequired ? "typed-secret" : null, credentials.Password?.CopyAsString());
                Assert.IsFalse(interaction.IsCredentialDialogOpen);
                Assert.AreEqual(string.Empty, interaction.CredentialUsername);
                Assert.AreEqual(string.Empty, interaction.CredentialValue);
            }
            finally
            {
                interaction.Dispose();
            }
        });
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task CredentialCancel_MarksAttemptCanceledWithoutFailureNotice(
        bool useCommand)
    {
        await RunUiAsync(async () =>
        {
            Strings.UseCulture(System.Globalization.CultureInfo.GetCultureInfo("en"));
            var session = new FakeVncSession();
            var factory = new CredentialPromptVncSessionFactory(session);
            var tab = new VncSessionTabViewModel(CreateHost(), factory);
            try
            {
                var connecting = tab.ConnectAsync();
                await WaitUntilAsync(
                    () => tab.Interaction.IsCredentialDialogOpen,
                    "The VNC credential dialog did not open.");

                if (useCommand)
                {
                    tab.Interaction.CancelCredentialCommand.Execute(null);
                }
                else
                {
                    tab.Interaction.IsCredentialDialogOpen = false;
                }

                await connecting;
                Assert.AreEqual(VncSessionUiState.Canceled, tab.State);
                Assert.IsFalse(tab.IsBusy);
                Assert.IsFalse(tab.Interaction.IsCredentialDialogOpen);
                Assert.IsFalse(tab.HasSession);
                Assert.IsNull(tab.Notice);
                Assert.AreEqual(0, session.DisposeCount);
            }
            finally
            {
                await tab.DisposeAsync();
            }
        });
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task CredentialPrompt_ShowsStoredCredentialFailure(bool referenceMissing)
    {
        await RunUiAsync(async () =>
        {
            Strings.UseCulture(System.Globalization.CultureInfo.GetCultureInfo("en"));
            var interaction = new VncConnectionInteractionViewModel();
            try
            {
                var request = referenceMissing
                    ? new VncCredentialRequest(
                        CreateHost(),
                        ReferenceMissing: true,
                        PasswordRequired: true)
                    : new VncCredentialRequest(
                        CreateHost(),
                        StoreError: SecretStoreError.Locked,
                        PasswordRequired: true);
                var response = interaction.RequestCredentialAsync(
                    request,
                    CancellationToken.None);
                await WaitUntilAsync(
                    () => interaction.IsCredentialDialogOpen,
                    "The stored VNC credential prompt did not open.");

                Assert.IsTrue(interaction.HasCredentialError);
                Assert.AreEqual(
                    Strings.Get(
                        referenceMissing
                            ? "VncCredentialReferenceMissing"
                            : "VncCredentialStoreUnavailable"),
                    interaction.CredentialError);

                interaction.CancelCredentialCommand.Execute(null);
                Assert.IsNull(await response);
                Assert.IsFalse(interaction.IsCredentialDialogOpen);
                Assert.IsFalse(interaction.HasCredentialError);
            }
            finally
            {
                interaction.Dispose();
            }
        });
    }

    [TestMethod]
    [DataRow(VncCertificateDecision.Reject, true)]
    [DataRow(VncCertificateDecision.AcceptOnce, false)]
    [DataRow(VncCertificateDecision.AcceptAndRemember, true)]
    public async Task CertificatePrompt_ShowsEvidenceAndReturnsDecision(
        VncCertificateDecision decision,
        bool pinMismatch)
    {
        await RunUiAsync(async () =>
        {
            Strings.UseCulture(System.Globalization.CultureInfo.GetCultureInfo("en"));
            var interaction = new VncConnectionInteractionViewModel();
            try
            {
                var host = CreateHost();
                var validFrom = new DateTimeOffset(
                    2026,
                    1,
                    2,
                    3,
                    4,
                    5,
                    TimeSpan.Zero);
                var validUntil = new DateTimeOffset(
                    2027,
                    1,
                    2,
                    3,
                    4,
                    5,
                    TimeSpan.Zero);
                var certificate = new VncCertificateEvidence(
                    host.Address,
                    host.Port,
                    "CN=vnc.example.test",
                    "CN=VNC Lab CA",
                    "AABBCC",
                    validFrom,
                    validUntil);
                var response = interaction.VerifyCertificateAsync(
                    new VncCertificateRequest(host, certificate, pinMismatch),
                    CancellationToken.None);
                await WaitUntilAsync(
                    () => interaction.IsCertificateDialogOpen,
                    "The VNC certificate prompt did not open.");

                Assert.AreEqual(
                    pinMismatch
                        ? Strings.Get("VncCertificateChangedTitle")
                        : Strings.Get("VncCertificateTitle"),
                    interaction.CertificateTitle);
                Assert.AreEqual("vnc.example.test:5900", interaction.CertificateEndpoint);
                Assert.AreEqual("CN=vnc.example.test", interaction.CertificateSubject);
                Assert.AreEqual("CN=VNC Lab CA", interaction.CertificateIssuer);
                Assert.AreEqual("AA:BB:CC", interaction.CertificateFingerprint);
                Assert.AreEqual(
                    Strings.Format(
                        "RdpCertificateValidity",
                        validFrom.ToLocalTime().ToString("g", Strings.Culture),
                        validUntil.ToLocalTime().ToString("g", Strings.Culture)),
                    interaction.CertificateValidity);
                Assert.AreEqual(pinMismatch, interaction.HasCertificateWarning);

                switch (decision)
                {
                    case VncCertificateDecision.Reject:
                        interaction.RejectCertificateCommand.Execute(null);
                        break;
                    case VncCertificateDecision.AcceptOnce:
                        interaction.AcceptCertificateOnceCommand.Execute(null);
                        break;
                    case VncCertificateDecision.AcceptAndRemember:
                        interaction.AcceptAndRememberCertificateCommand.Execute(null);
                        break;
                    default:
                        Assert.Fail("The test declared an unsupported certificate decision.");
                        break;
                }

                Assert.AreEqual(decision, await response);
                Assert.IsFalse(interaction.IsCertificateDialogOpen);
                Assert.AreEqual(string.Empty, interaction.CertificateFingerprint);
            }
            finally
            {
                interaction.Dispose();
            }
        });
    }

    [TestMethod]
    public async Task CancelDuringConnect_DisposesLateSessionAndMarksCanceled()
    {
        await RunUiAsync(async () =>
        {
            Strings.UseCulture(System.Globalization.CultureInfo.GetCultureInfo("en"));
            var session = new FakeVncSession();
            var factory = new DelayedVncSessionFactory();
            var tab = new VncSessionTabViewModel(CreateHost(), factory);
            try
            {
                var connecting = tab.ConnectAsync();
                await factory.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.IsTrue(tab.CanCancel);
                tab.CancelConnectionCommand.Execute(null);
                factory.Session.SetResult(session);
                await connecting;

                Assert.AreEqual(VncSessionUiState.Canceled, tab.State);
                Assert.IsFalse(tab.IsBusy);
                Assert.IsFalse(tab.HasSession);
                Assert.AreEqual(1, session.DisposeCount);
            }
            finally
            {
                await tab.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task View_CtrlVPutsFreshClipboardBeforeBothKeyEvents()
    {
        await RunUiAsync(async () =>
        {
            var session = new FakeVncSession();
            await using var tab = new VncSessionTabViewModel(CreateHost(), new UiVncSessionFactory(session));
            var view = new VncSessionView { DataContext = tab };
            var window = new Window { Width = 480, Height = 320, Content = view };
            var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                window.Show();
                window.Activate();
                var clipboard = window.Clipboard!;
                await clipboard.SetTextAsync("on focus");
                await tab.ConnectAsync();
                await WaitUntilAsync(() => session.ClipboardSendAttempts.Contains("on focus"),
                    "The focused VNC desktop did not receive the clipboard.");

                session.SendClipboardHandler = (_, token) => sent.Task.WaitAsync(token);
                await clipboard.SetTextAsync("just copied");
                window.KeyPress(Key.V, RawInputModifiers.Control, PhysicalKey.V, "v");
                window.KeyRelease(Key.V, RawInputModifiers.Control, PhysicalKey.V, "v");
                await WaitUntilAsync(() => session.ClipboardSendAttempts.Contains("just copied"),
                    "Ctrl+V did not publish fresh clipboard text.");
                Assert.IsTrue(session.KeyEvents.IsEmpty, "A key overtook clipboard publication.");
                sent.SetResult();
                await WaitUntilAsync(() => session.KeyEvents.Count == 2,
                    "The paste shortcut did not complete.");
                CollectionAssert.AreEqual(
                    new[] { ((uint)'v', true), ((uint)'v', false) },
                    session.KeyEvents.ToArray());
            }
            finally
            {
                sent.TrySetResult();
                window.Close();
            }
        });
    }

    [TestMethod]
    public async Task Clipboard_DisabledBlocksBothDirections()
    {
        await RunUiAsync(async () =>
        {
            var session = new FakeVncSession();
            await using var tab = new VncSessionTabViewModel(
                CreateHost(textClipboardEnabled: false), new UiVncSessionFactory(session));
            await tab.ConnectAsync();
            string? received = null;
            tab.ClipboardTextReceived += text => received = text;
            session.RaiseClipboardReceived("remote");
            await tab.SendLocalClipboardAsync("local");
            Dispatcher.UIThread.RunJobs();
            Assert.IsNull(received);
            Assert.AreEqual(0, session.ClipboardSendAttempts.Count);
        });
    }

    [TestMethod]
    public async Task Connection_ClosedBeforeSubscriptionCanReconnect()
    {
        await RunUiAsync(async () =>
        {
            var closed = new FakeVncSession { IsConnected = false };
            var connected = new FakeVncSession();
            await using var tab = new VncSessionTabViewModel(
                CreateHost(), new UiVncSessionFactory(closed, connected));
            await tab.ConnectAsync();
            Assert.AreEqual(VncSessionUiState.Disconnected, tab.State);
            Assert.AreEqual(1, closed.DisposeCount);
            Assert.IsFalse(tab.HasSession);
            await tab.ReconnectCommand.ExecuteAsync(null);
            Assert.IsTrue(tab.IsConnected);
        });
    }

    [TestMethod]
    public async Task View_SwitchBetweenConnectedTabsRestoresTheSelectedDesktop()
    {
        await RunUiAsync(async () =>
        {
            var first = new FakeVncSession();
            var second = new FakeVncSession { FrameWidth = 5 };
            await using var a = new VncSessionTabViewModel(
                CreateHost("A", false), new UiVncSessionFactory(first));
            await using var b = new VncSessionTabViewModel(
                CreateHost("B", false), new UiVncSessionFactory(second));
            var view = new VncSessionView { DataContext = a };
            var window = new Window { Width = 480, Height = 320, Content = view };
            try
            {
                window.Show();
                await a.ConnectAsync();
                await b.ConnectAsync();
                Assert.IsTrue(first.DisplayUpdatesEnabled);
                Assert.IsFalse(second.DisplayUpdatesEnabled);
                view.DataContext = b;
                Dispatcher.UIThread.RunJobs();
                Assert.IsFalse(first.DisplayUpdatesEnabled);
                Assert.IsTrue(second.DisplayUpdatesEnabled);
                Assert.IsTrue(view.HasFrameBitmap);
                Assert.AreEqual("5 × 2", b.ResolutionLabel);
                var previousCopies = first.FullFrameCopyCount;
                view.DataContext = a;
                Dispatcher.UIThread.RunJobs();
                Assert.IsFalse(second.DisplayUpdatesEnabled);
                Assert.IsTrue(first.FullFrameCopyCount > previousCopies);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [TestMethod]
    public async Task View_ClickIgnoresLetterboxAndReleasesAtTheClickedPoint()
    {
        await RunUiAsync(async () =>
        {
            var session = new FakeVncSession { FrameWidth = 100, FrameHeight = 100 };
            await using var tab = new VncSessionTabViewModel(
                CreateHost(textClipboardEnabled: false), new UiVncSessionFactory(session));
            var view = new VncSessionView { DataContext = tab };
            var window = new Window { Width = 600, Height = 322, Content = view };
            try
            {
                window.Show();
                await tab.ConnectAsync();
                Dispatcher.UIThread.RunJobs();
                var surface = FindNamed<Border>(view, "InputSurface");
                var point = surface.TranslatePoint(new Point(300, 150), window)!.Value;
                var margin = surface.TranslatePoint(new Point(10, 150), window)!.Value;
                window.MouseDown(margin, MouseButton.Left);
                window.MouseUp(margin, MouseButton.Left);
                window.MouseDown(point, MouseButton.Left);
                window.MouseWheel(point, new Vector(0, 1), RawInputModifiers.LeftMouseButton);
                window.MouseUp(point, MouseButton.Left);
                tab.SendKey('a', 0x1E, down: true);
                await WaitUntilAsync(() => !session.KeyEvents.IsEmpty, "Input did not reach the session.");
                CollectionAssert.AreEqual(
                    new[]
                    {
                        (VncButtons.Left, 50, 50),
                        (VncButtons.Left | VncButtons.WheelUp, 50, 50),
                        (VncButtons.Left, 50, 50),
                        (VncButtons.None, 50, 50)
                    },
                    session.PointerEvents.ToArray());
            }
            finally
            {
                window.Close();
            }
        });
    }

    [TestMethod]
    public async Task View_HiddenAndMinimized_ReleaseFrameAndCursorAndRestoreFullFrame()
    {
        await RunUiAsync(async () =>
        {
            Strings.UseCulture(System.Globalization.CultureInfo.GetCultureInfo("en"));
            var session = new FakeVncSession();
            var tab = new VncSessionTabViewModel(
                CreateHost(textClipboardEnabled: false),
                new UiVncSessionFactory(session));
            var view = new VncSessionView
            {
                DataContext = tab
            };
            var parent = new Grid
            {
                Children =
                {
                    view
                }
            };
            var window = new Window
            {
                Width = 320,
                Height = 240,
                Content = parent
            };
            try
            {
                window.Show();
                window.Activate();
                await tab.ConnectAsync();
                await WaitUntilAsync(
                    () => view.HasFrameBitmap,
                    "The VNC frame bitmap was not created.");

                var inputSurface = FindNamed<Border>(view, "InputSurface");
                session.RaisePointerChanged(
                    new VncPointer(1, 1, 0, 0, [0, 0, 255, 255]));
                await WaitUntilAsync(
                    () => inputSurface.Cursor is not null,
                    "The VNC cursor was not created.");
                var firstCursor = inputSurface.Cursor;

                session.RaisePointerChanged(
                    new VncPointer(1, 1, 0, 0, [0, 0, 255, 255]));
                await Task.Delay(40);
                Dispatcher.UIThread.RunJobs();
                Assert.AreSame(
                    firstCursor,
                    inputSurface.Cursor,
                    "An identical cursor bitmap was rebuilt.");

                parent.IsVisible = false;
                await WaitUntilAsync(
                    () => !view.HasFrameBitmap && inputSurface.Cursor is null,
                    "Hiding the VNC view retained its bitmap or cursor.");

                var fullCopiesBeforeRestore = session.FullFrameCopyCount;
                parent.IsVisible = true;
                await WaitUntilAsync(
                    () => view.HasFrameBitmap &&
                          session.FullFrameCopyCount > fullCopiesBeforeRestore,
                    "Restoring the VNC view did not request a full frame.");

                window.WindowState = WindowState.Minimized;
                await WaitUntilAsync(
                    () => !view.HasFrameBitmap && inputSurface.Cursor is null,
                    "Minimizing the VNC window retained its bitmap or cursor.");

                var fullCopiesBeforeMinimizeRestore = session.FullFrameCopyCount;
                window.WindowState = WindowState.Normal;
                window.Activate();
                await WaitUntilAsync(
                    () => view.HasFrameBitmap &&
                          session.FullFrameCopyCount > fullCopiesBeforeMinimizeRestore,
                    "Restoring the VNC window did not request a full frame.");

                await tab.CloseByUserAsync();
                Assert.IsFalse(view.HasFrameBitmap);
                Assert.IsNull(inputSurface.Cursor);
            }
            finally
            {
                window.Close();
                await tab.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public void InputMapping_MapsPhysicalKeysAndTextKeysyms()
    {
        Assert.AreEqual(
            ('a', 0x1Eu),
            VncInputMapping.MapPhysicalKey(PhysicalKey.A));
        Assert.AreEqual(
            (0xFFFFu, 0x153u),
            VncInputMapping.MapPhysicalKey(PhysicalKey.Delete));
        Assert.AreEqual(0xFF0Du, VncInputMapping.ToTextKeysym(new Rune('\n')));
        Assert.AreEqual(0x20u, VncInputMapping.ToTextKeysym(new Rune(' ')));
        Assert.AreEqual(0xE9u, VncInputMapping.ToTextKeysym(new Rune('é')));
        Assert.AreEqual(
            0x01004E2Du,
            VncInputMapping.ToTextKeysym(new Rune('中')));
    }

    [TestMethod]
    public void InputMapping_ShortcutRulesRespectPlatformsAndPrintableKeys()
    {
        Assert.IsFalse(VncInputMapping.IsShortcut(
            KeyModifiers.Control | KeyModifiers.Alt,
            "q",
            VncInputMapping.KeyboardPlatform.Windows));
        Assert.IsTrue(VncInputMapping.IsShortcut(
            KeyModifiers.Control | KeyModifiers.Alt,
            "\u0001",
            VncInputMapping.KeyboardPlatform.Windows));
        Assert.IsFalse(VncInputMapping.IsShortcut(
            KeyModifiers.Alt,
            "q",
            VncInputMapping.KeyboardPlatform.MacOS));
        Assert.IsTrue(VncInputMapping.IsShortcut(
            KeyModifiers.Meta,
            "q",
            VncInputMapping.KeyboardPlatform.MacOS));
        Assert.IsTrue(VncInputMapping.IsShortcut(
            KeyModifiers.Control,
            "q",
            VncInputMapping.KeyboardPlatform.Other));
        Assert.IsFalse(VncInputMapping.IsTextKey(Key.A, "\u0001"));
        Assert.IsTrue(VncInputMapping.IsTextKey(Key.A, "a"));
        Assert.IsTrue(VncInputMapping.IsTextKey(Key.A, null));
        Assert.IsFalse(VncInputMapping.IsTextKey(Key.F1, null));
    }

    [TestMethod]
    public void InputMapping_PointerProvidesLetterboxedCoordinatesAndClampsOnlyWhenRequested()
    {
        var viewport = new Size(400, 300);
        Assert.IsTrue(VncInputMapping.TryMapPointer(
            new Point(200, 150),
            viewport,
            100,
            100,
            clampOutside: false,
            out var x,
            out var y));
        Assert.AreEqual(50, x);
        Assert.AreEqual(50, y);

        Assert.IsFalse(VncInputMapping.TryMapPointer(
            new Point(10, 150),
            viewport,
            100,
            100,
            clampOutside: false,
            out _,
            out _));
        Assert.IsTrue(VncInputMapping.TryMapPointer(
            new Point(10, 150),
            viewport,
            100,
            100,
            clampOutside: true,
            out x,
            out y));
        Assert.AreEqual(0, x);
        Assert.AreEqual(50, y);
    }

    private static HostProfile CreateHost(
        string name = "Console lab",
        bool textClipboardEnabled = true) =>
        new()
        {
            Id = Guid.NewGuid(),
            Name = name,
            Address = "vnc.example.test",
            Port = 5900,
            Protocol = ConnectionProtocol.Vnc,
            VncOptions = new VncOptions
            {
                TextClipboardEnabled = textClipboardEnabled
            },
            Revision = 1
        };

    private static T FindNamed<T>(Visual root, string name)
        where T : Control =>
        root.GetVisualDescendants()
            .OfType<T>()
            .Single(control => control.Name == name);

    private static Task RunUiAsync(Func<Task> action) =>
        UiTestRunner.RunAsync(action);

    private static async Task WaitUntilAsync(
        Func<bool> condition,
        string failureMessage)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (stopwatch.Elapsed > TimeSpan.FromSeconds(5))
            {
                Assert.Fail(failureMessage);
            }

            await Task.Delay(25);
        }
    }

    private sealed class CredentialPromptVncSessionFactory(
        IVncSession session) : IVncSessionFactory
    {
        public async ValueTask<IVncSession> ConnectAsync(
            HostProfile host,
            IVncConnectionInteraction interaction,
            CancellationToken cancellationToken)
        {
            var credential = await interaction.RequestCredentialAsync(
                new VncCredentialRequest(host),
                cancellationToken);
            if (credential is null)
            {
                throw new OperationCanceledException(
                    "The VNC credential request was cancelled.");
            }

            credential.Dispose();
            return session;
        }
    }

    private sealed class DelayedVncSessionFactory : IVncSessionFactory
    {
        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<IVncSession> Session { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<IVncSession> ConnectAsync(
            HostProfile host,
            IVncConnectionInteraction interaction,
            CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            return await Session.Task.ConfigureAwait(false);
        }
    }

}
