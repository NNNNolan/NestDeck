using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Connections;
using NestDeck.Core.Hosts;
using NestDeck.Core.Security;
using NestDeck.Rdp;
using NestDeck.Services.Hosts;
using NestDeck.Services.Sessions;
using NestDeck.Models.Sessions;
using NestDeck.Resources;
using NestDeck.Styles;
using NestDeck.ViewModels.Sessions;
using NestDeck.ViewModels.Workspace;
using NestDeck.Views.Sessions;
using NestDeck.Views.Workspace;
using SkiaSharp;
using Arc = TKCode.Arc;

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class RdpSessionUiTests
{
    private string _testDirectory = null!;
    private HostLibraryService _service = null!;

    [TestInitialize]
    public void Initialize()
    {
        _testDirectory = Path.Combine(
            Path.GetTempPath(),
            "NestDeck.UI.Tests",
            Guid.NewGuid().ToString("N"));
        _service = HostLibraryService.CreateDefault(
            Path.Combine(_testDirectory, "remote.db"));
    }

    [TestCleanup]
    public void Cleanup()
    {
        _service.Dispose();
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_testDirectory))
        {
            Directory.Delete(_testDirectory, recursive: true);
        }
    }

    [TestMethod]
    public async Task Workspace_OpensRdpHostInOneTabWithoutSshSession()
    {
        var host = await CreateRdpHostAsync("Windows lab", "198.51.100.20");
        var sshFactory = new UiSshConnectionFactory();
        var connection = new FakeRdpSessionConnection();
        var rdpFactory = new UiRdpConnectionFactory();
        rdpFactory.EnqueueConnection(connection);

        await RunUiAsync(async () =>
        {
            Palette.Apply(dark: false);
            var workspace = new WorkspaceViewModel(
                _service,
                sshFactory,
                rdpFactory: rdpFactory);
            try
            {
                await workspace.ConnectHostAsync(host);
                await WaitUntilAsync(
                    () => workspace.SelectedRdpSession?.IsConnected == true,
                    "The RDP tab did not reach the connected state.");

                Assert.AreEqual(1, workspace.Tabs.Count);
                Assert.AreEqual(0, workspace.Sessions.Count);
                Assert.IsTrue(workspace.IsRdpSessionVisible);
                Assert.IsFalse(workspace.IsSshSessionVisible);
                Assert.AreEqual(1, rdpFactory.CreateCount);
                Assert.AreEqual(1, connection.StartCount);
                Assert.AreEqual(0, sshFactory.ConnectCount);
            }
            finally
            {
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task Workspace_MixesSshAndRdpTabsWithoutDuplicateState()
    {
        var sshHost = await CreateSshHostAsync("Linux lab", "192.0.2.70");
        var rdpHost = await CreateRdpHostAsync("Windows lab", "198.51.100.21");
        var sshFactory = new UiSshConnectionFactory();
        sshFactory.EnqueueConnection(
            new FakeSshSessionConnection(new FakeSshTerminalChannel()));
        var rdpConnection = new FakeRdpSessionConnection();
        var rdpFactory = new UiRdpConnectionFactory();
        rdpFactory.EnqueueConnection(rdpConnection);

        await RunUiAsync(async () =>
        {
            Palette.Apply(dark: false);
            var workspace = new WorkspaceViewModel(
                _service,
                sshFactory,
                rdpFactory: rdpFactory);
            try
            {
                await workspace.ConnectHostAsync(sshHost);
                await WaitUntilAsync(
                    () => workspace.SelectedSession?.IsConnected == true,
                    "The SSH tab did not connect.");
                var sshSession = workspace.SelectedSession!;

                await workspace.ConnectHostAsync(rdpHost);
                await WaitUntilAsync(
                    () => workspace.SelectedRdpSession?.IsConnected == true,
                    "The RDP tab did not connect.");
                var rdpSession = workspace.SelectedRdpSession!;

                Assert.AreEqual(2, workspace.Tabs.Count);
                Assert.AreEqual(1, workspace.Sessions.Count);
                Assert.AreSame(sshSession, workspace.Sessions[0]);
                Assert.IsTrue(workspace.IsRdpSessionVisible);

                workspace.SelectedSession = sshSession;
                Assert.IsTrue(workspace.IsSshSessionVisible);
                Assert.IsFalse(workspace.IsRdpSessionVisible);

                await workspace.CloseSessionAsync(rdpSession);
                Assert.AreEqual(1, workspace.Sessions.Count);
                Assert.AreEqual(1, workspace.Tabs.Count);
                Assert.AreSame(sshSession, workspace.SelectedSession);
                Assert.AreEqual(1, rdpConnection.DisposeCount);
            }
            finally
            {
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task RdpCredentialPrompt_CompletesConnectionAfterConfirmation()
    {
        var host = await CreateRdpHostAsync("Credential lab", "198.51.100.22");
        var connection = new FakeRdpSessionConnection();
        var rdpFactory = new UiRdpConnectionFactory();
        var credential = string.Empty;
        rdpFactory.Enqueue(async (current, interaction, _, token) =>
        {
            using var secret = await interaction.RequestCredentialAsync(
                new RdpCredentialRequest(
                    current,
                    RdpCredentialKind.Desktop),
                token);
            credential = secret?.CopyAsString() ?? string.Empty;
            return connection;
        });

        await RunUiAsync(async () =>
        {
            Palette.Apply(dark: false);
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                rdpFactory: rdpFactory);
            try
            {
                var connectTask = workspace.ConnectHostAsync(host);
                await WaitUntilAsync(
                    () => workspace.SelectedRdpSession?
                        .Interaction.IsCredentialDialogOpen == true,
                    "The RDP credential dialog did not open.");
                var session = workspace.SelectedRdpSession!;
                Assert.AreEqual(
                    Strings.Format(
                        "RdpDesktopCredentialTitle",
                        host.Username,
                        host.Address),
                    session.Interaction.CredentialTitle);

                session.Interaction.CredentialValue = "desktop-password";
                session.Interaction.ConfirmCredentialCommand.Execute(null);
                await connectTask;
                await WaitUntilAsync(
                    () => session.IsConnected,
                    "The RDP tab did not connect after the credential prompt.");

                Assert.AreEqual("desktop-password", credential);
                Assert.IsFalse(session.Interaction.IsCredentialDialogOpen);
            }
            finally
            {
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task RdpGatewayCredentialPrompt_UsesGatewayUsername()
    {
        var host = (await CreateRdpHostAsync(
            "Gateway credential lab",
            "198.51.100.24")) with
        {
            RdpOptions = new RdpOptions
            {
                GatewayMode = RdpGatewayMode.Required,
                GatewayHost = "gateway.example.test",
                GatewayUsername = "gateway-user",
            },
        };

        await RunUiAsync(async () =>
        {
            var interaction = new RdpConnectionInteractionViewModel();
            try
            {
                var credential = interaction.RequestCredentialAsync(
                    new RdpCredentialRequest(
                        host,
                        RdpCredentialKind.Gateway),
                    CancellationToken.None);
                await WaitUntilAsync(
                    () => interaction.IsCredentialDialogOpen,
                    "The RDP gateway credential dialog did not open.");

                Assert.AreEqual(
                    Strings.Format(
                        "RdpGatewayCredentialTitle",
                        "gateway-user",
                        host.Address),
                    interaction.CredentialTitle);
                Assert.IsFalse(
                    interaction.CredentialTitle.Contains(
                        host.Username,
                        StringComparison.Ordinal));

                interaction.CancelPendingRequests();
                Assert.IsNull(await credential);
            }
            finally
            {
                interaction.Dispose();
            }
        });
    }

    [TestMethod]
    [DataRow(RdpCertificateDecision.AcceptOnce)]
    [DataRow(RdpCertificateDecision.AcceptAndRemember)]
    [DataRow(RdpCertificateDecision.Reject)]
    public async Task RdpCertificatePrompt_ReturnsChosenDecision(RdpCertificateDecision expected)
    {
        var host = await CreateRdpHostAsync("Certificate lab", "198.51.100.23");
        var request = CreateCertificateRequest(host);

        await RunUiAsync(async () =>
        {
            var accept = new RdpConnectionInteractionViewModel();
            try
            {
                var decision = accept.VerifyCertificateAsync(
                    request,
                    CancellationToken.None);
                await WaitUntilAsync(
                    () => accept.IsCertificateDialogOpen,
                    "The RDP certificate dialog did not open.");
                Assert.AreEqual(
                    "198.51.100.23:3389",
                    accept.CertificateEndpoint);
                Assert.AreEqual(
                    "AA:BB:CC",
                    accept.CertificateFingerprint);
                Assert.IsTrue(accept.HasCertificateWarning);

                switch (expected)
                {
                    case RdpCertificateDecision.AcceptOnce:
                        accept.AcceptCertificateOnceCommand.Execute(null);
                        break;
                    case RdpCertificateDecision.AcceptAndRemember:
                        accept.AcceptAndRememberCertificateCommand.Execute(null);
                        break;
                    default:
                        accept.RejectCertificateCommand.Execute(null);
                        break;
                }

                Assert.AreEqual(expected, await decision);
                Assert.IsFalse(accept.IsCertificateDialogOpen);
            }
            finally
            {
                accept.Dispose();
            }
        });
    }

    [TestMethod]
    [DataRow("en", false, RdpCertificatePurpose.Desktop)]
    [DataRow("zh-Hans", false, RdpCertificatePurpose.Gateway)]
    [DataRow("en", true, RdpCertificatePurpose.Gateway)]
    [DataRow("zh-Hans", true, RdpCertificatePurpose.Desktop)]
    public async Task RdpCertificateDialog_FitsLargeSurfaceAndReturnsPermanentTrust(
        string culture,
        bool changed,
        RdpCertificatePurpose purpose)
    {
        var host = await CreateRdpHostAsync(
            "Certificate layout lab",
            "198.51.100.52");
        var fingerprint = string.Join(
            ":",
            Enumerable.Range(0, 32).Select(value => value.ToString("X2")));
        var previousFingerprint = changed
            ? string.Join(":", Enumerable.Range(32, 32).Select(value => value.ToString("X2")))
            : null;
        var request = CreateCertificateRequest(host, fingerprint, previousFingerprint, purpose);

        await RunUiAsync(async () =>
        {
            var originalCulture = Strings.Culture;
            Strings.UseCulture(CultureInfo.GetCultureInfo(culture));
            Palette.Apply(dark: false);
            var interaction = new RdpConnectionInteractionViewModel();
            var view = new RdpConnectionInteractionView
            {
                DataContext = interaction,
            };
            var window = new Window
            {
                Width = 900,
                Height = 600,
                Content = view,
            };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var decision = interaction.VerifyCertificateAsync(
                    request,
                    CancellationToken.None);
                await WaitUntilAsync(
                    () =>
                    {
                        Dispatcher.UIThread.RunJobs();
                        return interaction.IsCertificateDialogOpen &&
                               FindNamed<Arc.Dialog>(
                                   window,
                                   "CertificateDialog").IsOpen;
                    },
                    "The native Arc certificate dialog did not open.");
                Dispatcher.UIThread.RunJobs();

                var dialog = FindNamed<Arc.Dialog>(
                    window,
                    "CertificateDialog");
                var body = FindNamed<ScrollViewer>(
                    window,
                    "CertificateBody");
                var endpoint = FindNamed<SelectableTextBlock>(
                    window,
                    "CertificateEndpointText");
                var certificateFingerprint = FindNamed<SelectableTextBlock>(
                    window,
                    "CertificateFingerprintText");
                var oldFingerprint = FindNamed<SelectableTextBlock>(
                    window,
                    "PreviousCertificateFingerprintText");
                var reject = FindNamed<Arc.Button>(
                    window,
                    "RejectCertificateButton");
                var accept = FindNamed<Arc.Button>(
                    window,
                    "AcceptCertificateOnceButton");
                var remember = FindNamed<Arc.Button>(
                    window,
                    "AcceptAndRememberCertificateButton");

                Assert.AreEqual(Arc.ControlSize.Large, dialog.Size);
                Assert.IsTrue(
                    dialog.Surface.Bounds.Width > 0 &&
                    dialog.Surface.Bounds.Width <= 560.5,
                    "The Arc Large certificate surface must not exceed 560 pixels.");
                Assert.IsTrue(
                    body.Viewport.Width > 0,
                    "The certificate body has no measured viewport.");
                Assert.IsTrue(
                    body.Extent.Width <= body.Viewport.Width + 0.5,
                    $"Certificate content overflows horizontally: extent {body.Extent.Width:F1}, viewport {body.Viewport.Width:F1}.");
                Assert.AreEqual(interaction.CertificateEndpoint, endpoint.Text);
                Assert.AreEqual(
                    fingerprint,
                    certificateFingerprint.Text);
                Assert.AreEqual(changed, interaction.HasPreviousCertificateFingerprint);
                Assert.AreEqual(changed, oldFingerprint.IsVisible);
                Assert.AreEqual(previousFingerprint ?? string.Empty, oldFingerprint.Text);
                Assert.AreEqual(Strings.Get(changed
                    ? "RdpCertificateChangedTitle"
                    : purpose == RdpCertificatePurpose.Gateway
                        ? "RdpGatewayCertificateTitle"
                        : "RdpDesktopCertificateTitle"), dialog.Title);
                Assert.IsTrue(interaction.HasCertificateWarning);
                Assert.AreEqual("CN=rdp.test", interaction.CertificateSubject);
                Assert.AreEqual("CN=test-issuer", interaction.CertificateIssuer);
                Assert.AreEqual("rdp.test", interaction.CertificateName);
                Assert.IsFalse(string.IsNullOrWhiteSpace(interaction.CertificateValidity));
                Assert.AreEqual(Arc.ButtonVariant.Secondary, accept.Variant);
                Assert.AreEqual(Arc.ButtonVariant.Primary, remember.Variant);
                Assert.AreEqual(culture == "en" ? "Trust this certificate" : "信任此证书", remember.Content);
                Assert.IsTrue(
                    endpoint.IsEffectivelyVisible &&
                    certificateFingerprint.IsEffectivelyVisible,
                    "The endpoint and fingerprint values are not visible.");
                AssertHorizontalBounds(
                    body,
                    endpoint,
                    "certificate endpoint");
                AssertHorizontalBounds(
                    body,
                    certificateFingerprint,
                    "certificate fingerprint");
                if (changed)
                {
                    AssertHorizontalBounds(body, oldFingerprint, "previous certificate fingerprint");
                }

                await DialogLayoutAssertions.WaitForActionsInsideAsync(
                    window,
                    dialog.Surface,
                    Strings.Get("RdpRejectCertificate"),
                    Strings.Get("RdpAcceptCertificateOnce"),
                    Strings.Get("RdpAcceptAndRememberCertificate"));

                var rememberPoint = default(Point);
                await WaitUntilAsync(
                    () =>
                    {
                        Dispatcher.UIThread.RunJobs();
                        return TryGetHittableButtonPoint(
                                   window,
                                   reject,
                                   out _) &&
                               TryGetHittableButtonPoint(
                                   window,
                                   accept,
                                   out _) &&
                               TryGetHittableButtonPoint(
                                   window,
                                   remember,
                                   out rememberPoint);
                    },
                    "The certificate footer buttons did not become hittable.");

                CaptureVerificationScreenshot(
                    window,
                    @"session-polish\r09-certificate-dialog",
                    $"certificate-dialog-{culture}-{(changed ? "changed" : "new")}-light.png");

                window.MouseDown(
                    rememberPoint,
                    MouseButton.Left,
                    RawInputModifiers.None);
                window.MouseUp(
                    rememberPoint,
                    MouseButton.Left,
                    RawInputModifiers.None);
                Assert.AreEqual(
                    RdpCertificateDecision.AcceptAndRemember,
                    await decision
                        .AsTask()
                        .WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.AreEqual(3, (int)RdpCertificateDecision.AcceptAndRemember);
            }
            finally
            {
                interaction.CancelPendingRequests();
                window.Close();
                interaction.Dispose();
                Dispatcher.UIThread.RunJobs();
                Strings.UseCulture(originalCulture);
            }
        });
    }

    [TestMethod]
    public async Task RdpCertificatePrompt_CancellationClearsPendingTrustDecision()
    {
        var host = await CreateRdpHostAsync("Certificate cancellation lab", "198.51.100.24");
        await RunUiAsync(async () =>
        {
            var interaction = new RdpConnectionInteractionViewModel();
            try
            {
                using var cancellation = new CancellationTokenSource();
                var decision = interaction.VerifyCertificateAsync(CreateCertificateRequest(host), cancellation.Token).AsTask();
                await WaitUntilAsync(() => interaction.IsCertificateDialogOpen,
                    "The RDP certificate dialog did not open.");

                cancellation.Cancel();
                await WaitUntilAsync(() => !interaction.IsCertificateDialogOpen,
                    "The cancelled RDP certificate dialog remained open.");
                await Assert.ThrowsAsync<OperationCanceledException>(() => decision);
                interaction.AcceptAndRememberCertificateCommand.Execute(null);
                Assert.IsTrue(decision.IsCanceled);
                Assert.IsFalse(interaction.HasOpenDialog);
                Assert.AreEqual(string.Empty, interaction.CertificateFingerprint);
                Assert.AreEqual(string.Empty, interaction.PreviousCertificateFingerprint);
            }
            finally
            {
                interaction.Dispose();
            }
        });
    }

    [TestMethod]
    public async Task RdpViewport_RoutesInputOnlyAfterAFrameIsPresented()
    {
        var host = await CreateRdpHostAsync(
            "Input routing lab",
            "198.51.100.53");
        var connection = new FakeRdpSessionConnection();
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(connection);

        await RunUiAsync(async () =>
        {
            var session = new RdpSessionTabViewModel(host, factory);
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
            try
            {
                window.Show();
                await session.ConnectAsync();
                await WaitUntilAsync(
                    () => session.IsConnected,
                    "The RDP session did not connect.");
                var viewport = FindNamed<RdpViewportView>(
                    view,
                    "Viewport");
                viewport.Focus();
                Dispatcher.UIThread.RunJobs();

                RaiseKey(
                    viewport,
                    Key.A,
                    PhysicalKey.A,
                    release: false);
                RaiseKey(
                    viewport,
                    Key.A,
                    PhysicalKey.A,
                    release: true);
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(
                    0,
                    connection.InputEvents.Count,
                    "Input was sent before a remote frame was presented.");

                var frame = new RdpFrameInfo(800, 600, 3200, 1, 1, null);
                connection.EmitFrame(
                    frame,
                    FrameBytes(800, 600, 3200));
                await WaitUntilAsync(
                    () => session.HasRemoteFrame,
                    "The viewport did not present the remote frame.");
                Dispatcher.UIThread.RunJobs();

                viewport.Focus();
                var image = FindNamed<Image>(viewport, "FrameImage");
                var pointer = image.TranslatePoint(
                    new Point(
                        image.Bounds.Width / 2,
                        image.Bounds.Height / 2),
                    window) ?? throw new AssertFailedException(
                    "The RDP frame center could not be mapped to the window.");

                RaiseKey(
                    viewport,
                    Key.A,
                    PhysicalKey.A,
                    release: false);
                RaiseKey(
                    viewport,
                    Key.A,
                    PhysicalKey.A,
                    release: true);
                window.MouseMove(
                    pointer,
                    RawInputModifiers.None);
                window.MouseDown(
                    pointer,
                    MouseButton.Left,
                    RawInputModifiers.None);
                window.MouseUp(
                    pointer,
                    MouseButton.Left,
                    RawInputModifiers.None);
                window.MouseWheel(
                    pointer,
                    new Vector(0, 1),
                    RawInputModifiers.None);
                Dispatcher.UIThread.RunJobs();

                var events = connection.InputEvents;
                Assert.AreEqual(
                    6,
                    events.Count,
                    $"Unexpected input sequence: {DescribeInput(events)}");
                AssertKeyboard(
                    events[0],
                    0x1E,
                    RdpKeyboardFlags.None);
                AssertKeyboard(
                    events[1],
                    0x1E,
                    RdpKeyboardFlags.Release);
                AssertMouse(
                    events[2],
                    RdpMouseFlags.Move,
                    400,
                    300);
                AssertMouse(
                    events[3],
                    RdpMouseFlags.Down | RdpMouseFlags.Button1,
                    400,
                    300);
                AssertMouse(
                    events[4],
                    RdpMouseFlags.Button1,
                    400,
                    300);
                AssertMouse(
                    events[5],
                    RdpMouseFlags.Wheel |
                        (RdpMouseFlags)120,
                    400,
                    300);

                connection.InputEvents.Clear();
                RaiseKey(
                    viewport,
                    Key.A,
                    PhysicalKey.A,
                    release: false);
                window.MouseDown(
                    pointer,
                    MouseButton.Left,
                    RawInputModifiers.None);
                Assert.AreEqual(
                    2,
                    connection.InputEvents.Count,
                    "The held input was not recorded before focus loss.");

                viewport.RaiseEvent(
                    new FocusChangedEventArgs(
                        InputElement.LostFocusEvent));
                Dispatcher.UIThread.RunJobs();

                Assert.AreEqual(4, connection.InputEvents.Count);
                Assert.IsTrue(
                    connection.InputEvents.Any(input =>
                        input.Type == RdpInputType.Keyboard &&
                        input.Code == 0x1E &&
                        ((RdpKeyboardFlags)input.Flags)
                            .HasFlag(RdpKeyboardFlags.Release)),
                    "Focus loss did not release the held keyboard key.");
                Assert.IsTrue(
                    connection.InputEvents.Any(input =>
                        input.Type == RdpInputType.Mouse &&
                        ((RdpMouseFlags)input.Flags) ==
                            RdpMouseFlags.Button1),
                    "Focus loss did not release the held mouse button.");
            }
            finally
            {
                window.Close();
                await session.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task RejectedPress_DoesNotProduceOrphanReleases()
    {
        var host = await CreateRdpHostAsync(
            "Rejected input lab",
            "198.51.100.54");
        var connection = new FakeRdpSessionConnection
        {
            QueueInputStatus = RdpOperationStatus.QueueFull,
        };
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(connection);

        await RunUiAsync(async () =>
        {
            var session = new RdpSessionTabViewModel(host, factory);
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
            try
            {
                window.Show();
                await session.ConnectAsync();
                await WaitUntilAsync(
                    () => session.IsConnected,
                    "The RDP session did not connect.");
                var frame = new RdpFrameInfo(800, 600, 3200, 1, 1, null);
                connection.EmitFrame(
                    frame,
                    FrameBytes(800, 600, 3200));
                await WaitUntilAsync(
                    () => session.HasRemoteFrame,
                    "The viewport did not present the remote frame.");

                var viewport = FindNamed<RdpViewportView>(
                    view,
                    "Viewport");
                var image = FindNamed<Image>(viewport, "FrameImage");
                var pointer = image.TranslatePoint(
                    new Point(
                        image.Bounds.Width / 2,
                        image.Bounds.Height / 2),
                    window) ?? throw new AssertFailedException(
                    "The RDP frame center could not be mapped to the window.");

                RaiseKey(
                    viewport,
                    Key.A,
                    PhysicalKey.A,
                    release: false);
                connection.QueueInputStatus = RdpOperationStatus.Ok;
                RaiseKey(
                    viewport,
                    Key.A,
                    PhysicalKey.A,
                    release: true);
                Assert.AreEqual(
                    0,
                    connection.InputEvents.Count,
                    "A rejected key press produced an unpaired release.");

                connection.QueueInputStatus = RdpOperationStatus.QueueFull;
                window.MouseDown(
                    pointer,
                    MouseButton.Left,
                    RawInputModifiers.None);
                connection.QueueInputStatus = RdpOperationStatus.Ok;
                window.MouseUp(
                    pointer,
                    MouseButton.Left,
                    RawInputModifiers.None);
                Dispatcher.UIThread.RunJobs();

                Assert.AreEqual(
                    0,
                    connection.InputEvents.Count,
                    "A rejected mouse press produced an unpaired release.");
            }
            finally
            {
                window.Close();
                await session.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task HeldRelease_QueueFullRetriesOnceOnTheOriginalConnection()
    {
        var host = await CreateRdpHostAsync(
            "Release retry lab",
            "198.51.100.57");
        var connection = new FakeRdpSessionConnection();
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(connection);

        await RunUiAsync(async () =>
        {
            var session = new RdpSessionTabViewModel(host, factory);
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
            try
            {
                window.Show();
                await session.ConnectAsync();
                await WaitUntilAsync(
                    () => session.IsConnected,
                    "The RDP session did not connect.");
                var frame = new RdpFrameInfo(800, 600, 3200, 1, 1, null);
                connection.EmitFrame(
                    frame,
                    FrameBytes(800, 600, 3200));
                await WaitUntilAsync(
                    () => session.HasRemoteFrame,
                    "The RDP frame was not presented.");

                var viewport = FindNamed<RdpViewportView>(
                    view,
                    "Viewport");
                viewport.Focus();
                Dispatcher.UIThread.RunJobs();
                RaiseKey(
                    viewport,
                    Key.A,
                    PhysicalKey.A,
                    release: false);
                Assert.AreEqual(1, connection.InputEvents.Count);
                var callsBeforeRelease = connection.QueueInputCalls;

                connection.QueueInputStatus = RdpOperationStatus.QueueFull;
                viewport.RaiseEvent(
                    new FocusChangedEventArgs(
                        InputElement.LostFocusEvent));
                Dispatcher.UIThread.RunJobs();

                Assert.AreEqual(
                    callsBeforeRelease + 1,
                    connection.QueueInputCalls);
                Assert.AreEqual(1, connection.InputEvents.Count);
                viewport.RaiseEvent(
                    new FocusChangedEventArgs(
                        InputElement.LostFocusEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(
                    callsBeforeRelease + 1,
                    connection.QueueInputCalls);

                connection.QueueInputStatus = RdpOperationStatus.Ok;
                await WaitUntilAsync(
                    () => connection.InputEvents.Count == 2,
                    "The queued key release was not retried.");

                AssertKeyboard(
                    connection.InputEvents[1],
                    0x1E,
                    RdpKeyboardFlags.Release);
                Assert.AreEqual(
                    callsBeforeRelease + 2,
                    connection.QueueInputCalls);
                await Task.Delay(80);
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(
                    callsBeforeRelease + 2,
                    connection.QueueInputCalls);
                Assert.AreEqual(2, connection.InputEvents.Count);
                Assert.AreEqual(1, factory.CreateCount);
            }
            finally
            {
                window.Close();
                await session.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task HeldRelease_RepressWaitsForPendingReleaseBeforeSendingNewDown()
    {
        var host = await CreateRdpHostAsync(
            "Release repress lab",
            "198.51.100.61");
        var connection = new FakeRdpSessionConnection();
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(connection);

        await RunUiAsync(async () =>
        {
            var session = new RdpSessionTabViewModel(host, factory);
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
            try
            {
                window.Show();
                await session.ConnectAsync();
                await WaitUntilAsync(
                    () => session.IsConnected,
                    "The RDP session did not connect.");
                var frame = new RdpFrameInfo(800, 600, 3200, 1, 1, null);
                connection.EmitFrame(
                    frame,
                    FrameBytes(800, 600, 3200));
                await WaitUntilAsync(
                    () => session.HasRemoteFrame,
                    "The RDP frame was not presented.");

                var viewport = FindNamed<RdpViewportView>(
                    view,
                    "Viewport");
                viewport.Focus();
                Dispatcher.UIThread.RunJobs();
                RaiseKey(
                    viewport,
                    Key.A,
                    PhysicalKey.A,
                    release: false);
                Assert.AreEqual(1, connection.InputEvents.Count);

                connection.QueueInputStatus = RdpOperationStatus.QueueFull;
                viewport.RaiseEvent(
                    new FocusChangedEventArgs(
                        InputElement.LostFocusEvent));
                connection.QueueInputStatus = RdpOperationStatus.Ok;
                var callsBeforeRepress = connection.QueueInputCalls;

                RaiseKey(
                    viewport,
                    Key.A,
                    PhysicalKey.A,
                    release: false);
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(
                    1,
                    connection.InputEvents.Count,
                    "A new key down overtook its pending release.");
                Assert.AreEqual(
                    callsBeforeRepress,
                    connection.QueueInputCalls,
                    "A blocked repress still reached the native queue.");

                await WaitUntilAsync(
                    () => connection.InputEvents.Count == 2,
                    "The pending key release was not retried.");
                AssertKeyboard(
                    connection.InputEvents[1],
                    0x1E,
                    RdpKeyboardFlags.Release);

                RaiseKey(
                    viewport,
                    Key.A,
                    PhysicalKey.A,
                    release: false);
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(3, connection.InputEvents.Count);
                AssertKeyboard(
                    connection.InputEvents[2],
                    0x1E,
                    RdpKeyboardFlags.None);

                RaiseKey(
                    viewport,
                    Key.A,
                    PhysicalKey.A,
                    release: true);
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(4, connection.InputEvents.Count);
                AssertKeyboard(
                    connection.InputEvents[3],
                    0x1E,
                    RdpKeyboardFlags.Release);
            }
            finally
            {
                window.Close();
                await session.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task HeldRelease_TransientQueueFullBeyondEightyMillisecondsStillRetries()
    {
        var host = await CreateRdpHostAsync(
            "Release budget lab",
            "198.51.100.62");
        var connection = new FakeRdpSessionConnection();
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(connection);

        await RunUiAsync(async () =>
        {
            var session = new RdpSessionTabViewModel(host, factory);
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
            try
            {
                window.Show();
                await session.ConnectAsync();
                await WaitUntilAsync(
                    () => session.IsConnected,
                    "The RDP session did not connect.");
                var frame = new RdpFrameInfo(800, 600, 3200, 1, 1, null);
                connection.EmitFrame(
                    frame,
                    FrameBytes(800, 600, 3200));
                await WaitUntilAsync(
                    () => session.HasRemoteFrame,
                    "The RDP frame was not presented.");

                var viewport = FindNamed<RdpViewportView>(
                    view,
                    "Viewport");
                viewport.Focus();
                Dispatcher.UIThread.RunJobs();
                RaiseKey(
                    viewport,
                    Key.A,
                    PhysicalKey.A,
                    release: false);
                connection.QueueInputStatus = RdpOperationStatus.QueueFull;
                viewport.RaiseEvent(
                    new FocusChangedEventArgs(
                        InputElement.LostFocusEvent));

                await Task.Delay(120);
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(
                    RdpSessionState.Connected,
                    session.State,
                    "The release retry budget expired too early.");
                Assert.AreEqual(1, connection.InputEvents.Count);

                connection.QueueInputStatus = RdpOperationStatus.Ok;
                await WaitUntilAsync(
                    () => connection.InputEvents.Count == 2,
                    "The release was not retried after a 120 ms delay.");
                AssertKeyboard(
                    connection.InputEvents[1],
                    0x1E,
                    RdpKeyboardFlags.Release);
            }
            finally
            {
                window.Close();
                await session.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task HeldRelease_PendingDoesNotFollowReconnect()
    {
        var host = await CreateRdpHostAsync(
            "Release reconnect lab",
            "198.51.100.58");
        var first = new FakeRdpSessionConnection();
        var second = new FakeRdpSessionConnection();
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(first);

        await RunUiAsync(async () =>
        {
            var session = new RdpSessionTabViewModel(host, factory);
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
            try
            {
                window.Show();
                await session.ConnectAsync();
                await WaitUntilAsync(
                    () => session.IsConnected,
                    "The first RDP session did not connect.");
                var frame = new RdpFrameInfo(2490, 1429, 9960, 1, 1, null);
                first.EmitFrame(
                    frame,
                    FrameBytes(2490, 1429, 9960));
                await WaitUntilAsync(
                    () => session.HasRemoteFrame,
                    "The first RDP frame was not presented.");

                var viewport = FindNamed<RdpViewportView>(
                    view,
                    "Viewport");
                viewport.Focus();
                Dispatcher.UIThread.RunJobs();
                RaiseKey(
                    viewport,
                    Key.A,
                    PhysicalKey.A,
                    release: false);
                first.QueueInputStatus = RdpOperationStatus.QueueFull;
                viewport.RaiseEvent(
                    new FocusChangedEventArgs(
                        InputElement.LostFocusEvent));

                first.EmitDisconnected();
                await WaitUntilAsync(
                    () => session.State == RdpSessionState.Disconnected,
                    "The first RDP session did not disconnect.");
                Assert.IsNull(FindNamed<Image>(viewport, "FrameImage").Source);
                Assert.IsFalse(session.HasRemoteFrame);
                Assert.IsTrue(first.IsDisposed);
                first.QueueInputStatus = RdpOperationStatus.Ok;
                factory.EnqueueConnection(second);
                await session.ReconnectCommand.ExecuteAsync(null);
                await WaitUntilAsync(
                    () => session.IsConnected,
                    "The RDP session did not reconnect.");

                await Task.Delay(80);
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(1, first.InputEvents.Count);
                Assert.AreEqual(0, second.InputEvents.Count);
            }
            finally
            {
                window.Close();
                await session.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task HeldRelease_BoundedQueueFullFailureStopsAndShowsInputError()
    {
        var host = await CreateRdpHostAsync(
            "Release failure lab",
            "198.51.100.59");
        var connection = new FakeRdpSessionConnection();
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(connection);

        await RunUiAsync(async () =>
        {
            var session = new RdpSessionTabViewModel(host, factory);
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
            try
            {
                window.Show();
                await session.ConnectAsync();
                await WaitUntilAsync(
                    () => session.IsConnected,
                    "The RDP session did not connect.");
                var frame = new RdpFrameInfo(800, 600, 3200, 1, 1, null);
                connection.EmitFrame(
                    frame,
                    FrameBytes(800, 600, 3200));
                await WaitUntilAsync(
                    () => session.HasRemoteFrame,
                    "The RDP frame was not presented.");

                var viewport = FindNamed<RdpViewportView>(
                    view,
                    "Viewport");
                viewport.Focus();
                Dispatcher.UIThread.RunJobs();
                RaiseKey(
                    viewport,
                    Key.A,
                    PhysicalKey.A,
                    release: false);
                connection.QueueInputStatus = RdpOperationStatus.QueueFull;
                viewport.RaiseEvent(
                    new FocusChangedEventArgs(
                        InputElement.LostFocusEvent));

                await WaitUntilAsync(
                    () => session.StatusTitle ==
                        Strings.Get("RdpInputReleaseFailed"),
                    "Exhausted release retries did not fail the input path.");
                Assert.AreEqual(RdpSessionState.Cancelled, session.State);
                Assert.AreEqual(1, connection.CancelCount);
                Assert.AreEqual(RdpCancelReason.User, connection.LastCancelReason);
                Assert.AreEqual(
                    Strings.Get("RdpInputReleaseFailed"),
                    session.StatusTitle);
                Assert.IsTrue(session.IsStatusVisible);
                Assert.IsFalse(session.CanSendInput);
                Assert.AreEqual(1, connection.InputEvents.Count);
                Assert.AreEqual(12, connection.QueueInputCalls);

                connection.EmitConnected();
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(
                    RdpSessionState.Cancelled,
                    session.State,
                    "A stale connected status revived a failed input session.");
                Assert.AreEqual(
                    Strings.Get("RdpInputReleaseFailed"),
                    session.StatusTitle);
                Assert.IsFalse(session.CanSendInput);

                var callsAfterFailure = connection.QueueInputCalls;
                connection.QueueInputStatus = RdpOperationStatus.Ok;
                await Task.Delay(120);
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(
                    callsAfterFailure,
                    connection.QueueInputCalls);

                var second = new FakeRdpSessionConnection();
                factory.EnqueueConnection(second);
                await session.ReconnectCommand.ExecuteAsync(null);
                await WaitUntilAsync(
                    () => session.IsConnected,
                    "The RDP session did not reconnect after an input failure.");
                Assert.AreEqual(1, connection.DisposeCount);
                Assert.AreEqual(1, second.StartCount);
                Assert.AreEqual(2, factory.CreateCount);

                second.EmitFrame(
                    frame,
                    FrameBytes(800, 600, 3200));
                await WaitUntilAsync(
                    () => session.HasRemoteFrame,
                    "The reconnected RDP frame was not presented.");
                Assert.IsTrue(session.CanSendInput);
            }
            finally
            {
                window.Close();
                await session.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task HeldRelease_PendingIsClearedOnDispose()
    {
        var host = await CreateRdpHostAsync(
            "Release dispose lab",
            "198.51.100.60");
        var connection = new FakeRdpSessionConnection();
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(connection);

        await RunUiAsync(async () =>
        {
            var session = new RdpSessionTabViewModel(host, factory);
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
            try
            {
                window.Show();
                await session.ConnectAsync();
                await WaitUntilAsync(
                    () => session.IsConnected,
                    "The RDP session did not connect.");
                var frame = new RdpFrameInfo(800, 600, 3200, 1, 1, null);
                connection.EmitFrame(
                    frame,
                    FrameBytes(800, 600, 3200));
                await WaitUntilAsync(
                    () => session.HasRemoteFrame,
                    "The RDP frame was not presented.");

                var viewport = FindNamed<RdpViewportView>(
                    view,
                    "Viewport");
                viewport.Focus();
                Dispatcher.UIThread.RunJobs();
                RaiseKey(
                    viewport,
                    Key.A,
                    PhysicalKey.A,
                    release: false);
                connection.QueueInputStatus = RdpOperationStatus.QueueFull;
                viewport.RaiseEvent(
                    new FocusChangedEventArgs(
                        InputElement.LostFocusEvent));
                Dispatcher.UIThread.RunJobs();

                await session.DisposeAsync();
                var callsAfterDispose = connection.QueueInputCalls;
                connection.QueueInputStatus = RdpOperationStatus.Ok;
                await Task.Delay(80);
                Dispatcher.UIThread.RunJobs();

                Assert.AreEqual(
                    callsAfterDispose,
                    connection.QueueInputCalls);
                Assert.AreEqual(1, connection.InputEvents.Count);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [TestMethod]
    public async Task SwitchingRdpTabs_ReleasesInputHeldByTheOldConnection()
    {
        var firstHost = await CreateRdpHostAsync(
            "Input first",
            "198.51.100.55");
        var secondHost = await CreateRdpHostAsync(
            "Input second",
            "198.51.100.56");
        var firstConnection = new FakeRdpSessionConnection();
        var secondConnection = new FakeRdpSessionConnection();
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(firstConnection);
        factory.EnqueueConnection(secondConnection);

        await RunUiAsync(async () =>
        {
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                rdpFactory: factory);
            var view = new RdpSessionView();
            view.Bind(
                StyledElement.DataContextProperty,
                new Binding(nameof(WorkspaceViewModel.SelectedRdpSession))
                {
                    Source = workspace,
                });
            view.Bind(
                Visual.IsVisibleProperty,
                new Binding(nameof(WorkspaceViewModel.IsRdpSessionVisible))
                {
                    Source = workspace,
                });
            var window = new Window
            {
                Width = 1000,
                Height = 700,
                Content = view,
            };
            try
            {
                window.Show();
                await workspace.ConnectHostAsync(firstHost);
                await WaitUntilAsync(
                    () => workspace.SelectedRdpSession?.IsConnected == true,
                    "The first RDP session did not connect.");
                var first = workspace.SelectedRdpSession!;
                firstConnection.EmitFrame(
                    new RdpFrameInfo(800, 600, 3200, 1, 1, null),
                    FrameBytes(800, 600, 3200));
                await WaitUntilAsync(
                    () => first.HasRemoteFrame,
                    "The first RDP frame was not presented.");
                Dispatcher.UIThread.RunJobs();

                var viewport = FindNamed<RdpViewportView>(
                    window,
                    "Viewport");
                viewport.Focus();
                var image = FindNamed<Image>(viewport, "FrameImage");
                var pointer = image.TranslatePoint(
                    new Point(
                        image.Bounds.Width / 2,
                        image.Bounds.Height / 2),
                    window) ?? throw new AssertFailedException(
                    "The RDP frame center could not be mapped to the window.");

                RaiseKey(
                    viewport,
                    Key.A,
                    PhysicalKey.A,
                    release: false);
                window.MouseDown(
                    pointer,
                    MouseButton.Left,
                    RawInputModifiers.None);
                Assert.AreEqual(2, firstConnection.InputEvents.Count);

                await workspace.ConnectHostAsync(secondHost);
                await WaitUntilAsync(
                    () =>
                    {
                        Dispatcher.UIThread.RunJobs();
                        return workspace.SelectedRdpSession is
                               {
                                   IsConnected: true,
                               } selected &&
                               selected.Host.Id == secondHost.Id;
                    },
                    "The second RDP session did not become active.");
                Dispatcher.UIThread.RunJobs();

                Assert.AreEqual(
                    4,
                    firstConnection.InputEvents.Count,
                    "Switching tabs did not release all input held by the old connection.");
                Assert.IsTrue(
                    firstConnection.InputEvents.Any(input =>
                        input.Type == RdpInputType.Keyboard &&
                        input.Code == 0x1E &&
                        ((RdpKeyboardFlags)input.Flags)
                            .HasFlag(RdpKeyboardFlags.Release)),
                    "The old connection did not receive the key release.");
                Assert.IsTrue(
                    firstConnection.InputEvents.Any(input =>
                        input.Type == RdpInputType.Mouse &&
                        ((RdpMouseFlags)input.Flags) ==
                            RdpMouseFlags.Button1),
                    "The old connection did not receive the mouse release.");
                Assert.AreEqual(
                    0,
                    secondConnection.InputEvents.Count,
                    "The old held input leaked to the newly selected connection.");
            }
            finally
            {
                window.Close();
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task SupersededAttempt_CannotOpenCredentialsOrReplaceCertificate()
    {
        var host = await CreateRdpHostAsync("Superseded lab", "198.51.100.38");
        var factory = new UiRdpConnectionFactory();
        var entered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        IRdpConnectionInteraction? oldInteraction = null;
        RdpCertificateVerifier? oldVerifier = null;
        factory.Enqueue(async (_, interaction, verifier, token) =>
        {
            oldInteraction = interaction;
            oldVerifier = verifier;
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return new FakeRdpSessionConnection();
        });

        await RunUiAsync(async () =>
        {
            var session = new RdpSessionTabViewModel(host, factory);
            try
            {
                var connectTask = session.ConnectAsync();
                await entered.Task;
                session.CancelConnectionCommand.Execute(null);
                await connectTask;
                Assert.AreEqual(RdpSessionState.Cancelled, session.State);
                Assert.IsNotNull(oldInteraction);
                Assert.IsNotNull(oldVerifier);

                var currentHost = host with
                {
                    Address = "203.0.113.38",
                    Port = 3390,
                };
                var currentDecision = session.Interaction.VerifyCertificateAsync(
                    CreateCertificateRequest(currentHost),
                    CancellationToken.None);
                await WaitUntilAsync(
                    () => session.Interaction.IsCertificateDialogOpen,
                    "The current certificate prompt did not open.");
                Assert.AreEqual(
                    "203.0.113.38:3390",
                    session.Interaction.CertificateEndpoint);

                var staleDecision = await oldVerifier!(
                    CreateCertificateRequest(host),
                    CancellationToken.None);
                Assert.AreEqual(RdpCertificateDecision.Reject, staleDecision);
                Assert.AreEqual(
                    "203.0.113.38:3390",
                    session.Interaction.CertificateEndpoint);
                Assert.IsTrue(session.Interaction.IsCertificateDialogOpen);

                var staleSecret = await oldInteraction!.RequestCredentialAsync(
                    new RdpCredentialRequest(host, RdpCredentialKind.Desktop),
                    CancellationToken.None);
                Assert.IsNull(staleSecret);
                Assert.IsFalse(
                    session.Interaction.IsCredentialDialogOpen);

                session.Interaction.RejectCertificateCommand.Execute(null);
                Assert.AreEqual(
                    RdpCertificateDecision.Reject,
                    await currentDecision);
            }
            finally
            {
                await session.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task CertificateCallbackAfterStartReturn_RemainsValidUntilConnectionEnds()
    {
        var host = await CreateRdpHostAsync("Late certificate lab", "198.51.100.39");
        var connection = new FakeRdpSessionConnection();
        var factory = new UiRdpConnectionFactory();
        RdpCertificateVerifier? verifier = null;
        factory.Enqueue((_, _, currentVerifier, _) =>
        {
            verifier = currentVerifier;
            return Task.FromResult<IRdpSessionConnection>(connection);
        });

        await RunUiAsync(async () =>
        {
            var session = new RdpSessionTabViewModel(host, factory);
            try
            {
                await session.ConnectAsync();
                await WaitUntilAsync(
                    () => session.IsConnected,
                    "The RDP session did not connect.");
                Assert.IsNotNull(verifier);

                var accepted = Task.Run(() => verifier!(
                    CreateCertificateRequest(host),
                    CancellationToken.None));
                await WaitUntilAsync(
                    () => session.Interaction.IsCertificateDialogOpen,
                    "The late certificate prompt did not open.");
                session.Interaction.AcceptCertificateOnceCommand.Execute(null);
                Assert.AreEqual(
                    RdpCertificateDecision.AcceptOnce,
                    await accepted);

                connection.EmitDisconnected();
                await WaitUntilAsync(
                    () => session.State == RdpSessionState.Disconnected,
                    "The RDP session did not disconnect.");
                Assert.AreEqual(
                    RdpCertificateDecision.Reject,
                    await verifier!(
                        CreateCertificateRequest(host),
                        CancellationToken.None));
            }
            finally
            {
                await session.DisposeAsync();
            }

            Assert.AreEqual(
                RdpCertificateDecision.Reject,
                await verifier!(
                    CreateCertificateRequest(host),
                    CancellationToken.None));
        });
    }

    [TestMethod]
    public async Task FrameUpdates_AreDeliveredOnlyWhileSelectedAndConnected()
    {
        var host = await CreateRdpHostAsync("Frame lab", "198.51.100.24");
        var connection = new FakeRdpSessionConnection();
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(connection);

        await RunUiAsync(async () =>
        {
            var session = new RdpSessionTabViewModel(host, factory);
            var notifications = 0;
            session.FrameAvailable += (_, _) => notifications++;
            try
            {
                await session.ConnectAsync();
                await WaitUntilAsync(
                    () => session.IsConnected,
                    "The RDP session did not connect.");
                await WaitUntilAsync(
                    () => connection.DisplayUpdateRequests.Count > 0 &&
                          !connection.DisplayUpdateRequests[^1],
                    "The initially hidden RDP tab did not pause display updates after connecting.");

                session.SetPresentationContext(visible: true, windowActive: true);
                await WaitUntilAsync(
                    () => connection.DisplayUpdateRequests.LastOrDefault(),
                    "The visible selected RDP tab did not resume display updates.");
                var first = new RdpFrameInfo(2, 2, 8, 1, 1, null);
                connection.EmitFrame(first, FrameBytes(2, 2, 8));
                await WaitUntilAsync(
                    () => notifications == 1,
                    "The selected RDP tab did not receive its frame.");

                session.SetSelected(false);
                await WaitUntilAsync(
                    () => connection.DisplayUpdateRequests.Count >= 2 &&
                          !connection.DisplayUpdateRequests[^1],
                    "The deselected RDP tab did not pause display updates.");
                var second = first with { Generation = 2, Serial = 2 };
                connection.EmitFrame(second, FrameBytes(2, 2, 8));
                await Task.Delay(50);
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(1, notifications);

                var destination = new byte[2 * 8];
                var copy = session.CopyFrame(destination, 8, second);
                Assert.AreEqual(
                    RdpOperationStatus.NotConnected,
                    copy.Status);

                session.SetSelected(true);
                await WaitUntilAsync(
                    () => connection.DisplayUpdateRequests.Count >= 3 &&
                          connection.DisplayUpdateRequests[^1],
                    "The reselected RDP tab did not resume display updates.");
                await WaitUntilAsync(
                    () => notifications == 2,
                    "The reselected RDP tab did not redraw the latest frame.");
            }
            finally
            {
                await session.DisposeAsync();
            }
        });
    }

    [DataTestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task RdpViewport_PresentsFramesWithoutResizingForEitherStatusOrder(
        bool connectedBeforeFrame)
    {
        var host = await CreateRdpHostAsync(
            "First frame lab",
            "198.51.100.34");
        var connection = new FakeRdpSessionConnection
        {
            EmitConnectedOnStart = connectedBeforeFrame,
        };
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(connection);

        await RunUiAsync(async () =>
        {
            var session = new RdpSessionTabViewModel(host, factory);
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
            try
            {
                window.Show();
                await session.ConnectAsync();
                var clientSize = window.ClientSize;
                if (connectedBeforeFrame)
                {
                    await WaitUntilAsync(
                        () => session.IsConnected,
                        "The RDP session did not connect before its first frame.");
                }
                else
                {
                    Assert.AreEqual(
                        RdpSessionState.Connecting,
                        session.State);
                }

                var first = new RdpFrameInfo(800, 600, 3200, 1, 1, null);
                connection.EmitFrame(
                    first,
                    FrameBytes(800, 600, 3200));
                if (!connectedBeforeFrame)
                {
                    await Task.Delay(30);
                    Dispatcher.UIThread.RunJobs();
                    Assert.AreEqual(
                        0,
                        connection.CopyCount,
                        "A frame was presented before the session connected.");
                    Assert.IsFalse(session.HasRemoteFrame);
                    connection.EmitConnected();
                }

                await WaitUntilAsync(
                    () => session.HasRemoteFrame,
                    "The first RDP frame was not presented.");
                using (var rendered = CaptureRenderedWindow(window))
                {
                    AssertCenterRgb(
                        rendered,
                        255,
                        0,
                        0,
                        "The first RDP frame");
                }

                var copiesBefore = connection.CopyCount;
                var second = first with { Serial = 2 };
                connection.EmitFrame(
                    second,
                    FrameBytes(800, 600, 3200, blue: 255, red: 0));
                await WaitUntilAsync(
                    () => connection.CopyCount > copiesBefore,
                    "The same-size second RDP frame was not presented.");
                await Task.Delay(10);
                Dispatcher.UIThread.RunJobs();

                using (var rendered = CaptureRenderedWindow(window))
                {
                    AssertCenterRgb(
                        rendered,
                        0,
                        0,
                        255,
                        "The same-size second RDP frame");
                }

                Assert.AreEqual(
                    clientSize,
                    window.ClientSize,
                    "The window was resized while presenting RDP frames.");
            }
            finally
            {
                window.Close();
                await session.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task RdpViewport_RedrawsLatestFrameWhenTabIsReselected()
    {
        var host = await CreateRdpHostAsync(
            "Reselection frame lab",
            "198.51.100.35");
        var connection = new FakeRdpSessionConnection();
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(connection);

        await RunUiAsync(async () =>
        {
            var session = new RdpSessionTabViewModel(host, factory);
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
            try
            {
                window.Show();
                await session.ConnectAsync();
                await WaitUntilAsync(
                    () => session.IsConnected,
                    "The RDP session did not connect.");

                var first = new RdpFrameInfo(800, 600, 3200, 1, 1, null);
                connection.EmitFrame(
                    first,
                    FrameBytes(800, 600, 3200));
                await WaitUntilAsync(
                    () => session.HasRemoteFrame,
                    "The first RDP frame was not presented.");
                using (var rendered = CaptureRenderedWindow(window))
                {
                    AssertCenterRgb(
                        rendered,
                        255,
                        0,
                        0,
                        "The selected RDP tab");
                }

                var clientSize = window.ClientSize;
                session.SetSelected(false);
                var copiesBefore = connection.CopyCount;
                var second = first with { Serial = 2 };
                connection.EmitFrame(
                    second,
                    FrameBytes(800, 600, 3200, blue: 255, red: 0));
                await Task.Delay(30);
                Dispatcher.UIThread.RunJobs();

                Assert.AreEqual(
                    copiesBefore,
                    connection.CopyCount,
                    "A hidden RDP tab presented its frame.");
                using (var rendered = CaptureRenderedWindow(window))
                {
                    AssertCenterRgb(
                        rendered,
                        255,
                        0,
                        0,
                        "The inactive RDP tab before a new frame is presented");
                }

                session.SetSelected(true);
                await WaitUntilAsync(
                    () => connection.CopyCount > copiesBefore,
                    "The reselected RDP tab did not present its latest frame.");
                await Task.Delay(10);
                Dispatcher.UIThread.RunJobs();

                using (var rendered = CaptureRenderedWindow(window))
                {
                    AssertCenterRgb(
                        rendered,
                        0,
                        0,
                        255,
                        "The reselected RDP tab");
                }

                Assert.AreEqual(
                    clientSize,
                    window.ClientSize,
                    "Reselecting the RDP tab resized the window.");
            }
            finally
            {
                window.Close();
                await session.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task RdpViewport_RestoresLastFrameBeforeFreshFrameArrives()
    {
        var host = await CreateRdpHostAsync(
            "Reselection cache lab",
            "[REDACTED]");
        var connection = new FakeRdpSessionConnection();
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(connection);

        await RunUiAsync(async () =>
        {
            var session = new RdpSessionTabViewModel(host, factory);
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
            try
            {
                window.Show();
                window.Activate();
                await session.ConnectAsync();
                await WaitUntilAsync(
                    () => session.IsConnected,
                    "The RDP session did not connect.");

                var frame = new RdpFrameInfo(800, 600, 3200, 1, 1, null);
                connection.EmitFrame(
                    frame,
                    FrameBytes(800, 600, 3200));
                await WaitUntilAsync(
                    () => session.HasRemoteFrame,
                    "The first RDP frame was not presented.");

                view.DataContext = null;
                await WaitUntilAsync(
                    () => session.HasCachedFrameBitmap,
                    "The inactive RDP tab did not retain its last frame.");
                var viewport = FindNamed<RdpViewportView>(view, "Viewport");
                Assert.IsFalse(
                    viewport.HasFrameBitmap,
                    "The unbound viewport kept the inactive tab's frame bitmap.");

                var copiesBefore = connection.CopyCount;
                connection.CopyFrameHandler = (_, _, _) =>
                    new RdpFrameReadResult(RdpOperationStatus.NotConnected, null);
                view.DataContext = session;
                await WaitUntilAsync(
                    () => connection.CopyCount > copiesBefore,
                    "The reactivated RDP tab did not request a fresh frame.");
                using (var rendered = CaptureRenderedWindow(window))
                {
                    AssertCenterRgb(
                        rendered,
                        255,
                        0,
                        0,
                        "The reactivated RDP tab while waiting for a fresh frame");
                }

                copiesBefore = connection.CopyCount;
                connection.CopyFrameHandler = null;
                connection.EmitFrame(
                    frame with { Serial = 2 },
                    FrameBytes(800, 600, 3200, blue: 255, red: 0));
                await WaitUntilAsync(
                    () => connection.CopyCount > copiesBefore,
                    "The reactivated RDP tab did not present the fresh frame.");
                await Task.Delay(10);
                Dispatcher.UIThread.RunJobs();
                using (var rendered = CaptureRenderedWindow(window))
                {
                    AssertCenterRgb(
                        rendered,
                        0,
                        0,
                        255,
                        "The reactivated RDP tab after its fresh frame arrived");
                }
            }
            finally
            {
                window.Close();
                await session.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task WorkspaceMinimizeAndTrayHide_ReleasesRdpBitmapAndRestoresLatestFrame()
    {
        var host = await CreateRdpHostAsync("Bitmap release", "198.51.100.30");
        var connection = new FakeRdpSessionConnection();
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(connection);
        await RunUiAsync(async () =>
        {
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                rdpFactory: factory);
            var window = new WorkspaceWindow(workspace);
            try
            {
                window.Show();
                window.Activate();
                await workspace.ConnectHostAsync(host);
                await WaitUntilAsync(
                    () => workspace.SelectedRdpSession?.IsConnected == true,
                    "The RDP session did not connect.");
                var frame = new RdpFrameInfo(800, 600, 3200, 1, 1, null);
                connection.EmitFrame(frame, FrameBytes(800, 600, 3200));
                var view = window.RdpViewport!;
                await WaitUntilAsync(() => view.HasFrameBitmap, "The RDP bitmap was not created.");

                window.WindowState = WindowState.Minimized;
                Assert.IsFalse(view.HasFrameBitmap);
                window.WindowState = WindowState.Normal;
                await WaitUntilAsync(() => view.HasFrameBitmap, "The RDP bitmap was not restored.");

                window.HideTrayWindows();
                Assert.IsFalse(view.HasFrameBitmap);
                window.Show();
                window.Activate();
                window.RestoreTrayWindows();
                await WaitUntilAsync(() => view.HasFrameBitmap, "The RDP bitmap was not restored from the tray.");

                var session = workspace.SelectedRdpSession!;
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                connection.DisposeDelay = release.Task;
                var close = workspace.CloseSessionAsync(session);
                try
                {
                    Assert.IsFalse(close.IsCompleted);
                    Assert.IsFalse(view.HasFrameBitmap);
                    Assert.IsFalse(session.HasRemoteFrame);
                    Assert.IsFalse(session.HasCachedFrameBitmap);
                }
                finally
                {
                    release.SetResult();
                    await close;
                }
                Assert.IsFalse(workspace.Tabs.Contains(session));
            }
            finally
            {
                window.Close();
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task WorkspaceMinimizeTrayHideAndSessionEnd_ReleaseInactiveRdpFrameCaches(bool closeTab)
    {
        var firstHost = await CreateRdpHostAsync(
            "Inactive cache first",
            "[REDACTED]");
        var secondHost = await CreateRdpHostAsync(
            "Inactive cache second",
            "[REDACTED]");
        var firstConnection = new FakeRdpSessionConnection();
        var secondConnection = new FakeRdpSessionConnection();
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(firstConnection);
        factory.EnqueueConnection(secondConnection);

        await RunUiAsync(async () =>
        {
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                rdpFactory: factory);
            var window = new WorkspaceWindow(workspace);
            try
            {
                window.Show();
                window.Activate();
                await workspace.ConnectHostAsync(firstHost);
                await WaitUntilAsync(
                    () => workspace.SelectedRdpSession?.IsConnected == true,
                    "The first RDP session did not connect.");
                var firstSession = workspace.SelectedRdpSession!;
                var viewport = window.RdpViewport!;
                var frame = new RdpFrameInfo(800, 600, 3200, 1, 1, null);
                firstConnection.EmitFrame(
                    frame,
                    FrameBytes(800, 600, 3200));
                await WaitUntilAsync(
                    () => viewport.HasFrameBitmap,
                    "The first RDP frame bitmap was not created.");

                await workspace.ConnectHostAsync(secondHost);
                await WaitUntilAsync(
                    () => workspace.SelectedRdpSession is { IsConnected: true } selected &&
                          !ReferenceEquals(selected, firstSession) &&
                          ReferenceEquals(viewport.DataContext, selected),
                    "The second RDP tab did not become active.");
                var secondSession = workspace.SelectedRdpSession!;
                Assert.IsTrue(
                    firstSession.HasCachedFrameBitmap,
                    "The inactive first RDP tab did not retain its last frame.");
                Assert.IsFalse(
                    viewport.HasFrameBitmap,
                    "The active second RDP tab displayed the first tab's frame.");

                window.WindowState = WindowState.Minimized;
                Assert.IsFalse(
                    firstSession.HasCachedFrameBitmap,
                    "Minimizing retained an inactive RDP frame cache.");
                window.WindowState = WindowState.Normal;
                window.Activate();
                await WaitUntilAsync(
                    () => window.IsActive &&
                          ReferenceEquals(viewport.DataContext, secondSession) &&
                          viewport.IsEffectivelyVisible,
                    "The workspace did not restore after minimizing.");

                workspace.SelectedTab = firstSession;
                await WaitUntilAsync(
                    () => ReferenceEquals(viewport.DataContext, firstSession) &&
                          viewport.HasFrameBitmap,
                    "The first RDP tab did not recreate its frame after minimizing.");
                workspace.SelectedTab = secondSession;
                await WaitUntilAsync(
                    () => ReferenceEquals(viewport.DataContext, secondSession) &&
                          firstSession.HasCachedFrameBitmap,
                    "The inactive RDP tab did not retain its restored frame.");

                window.HideTrayWindows();
                Assert.IsFalse(
                    firstSession.HasCachedFrameBitmap,
                    "Hiding to the tray retained an inactive RDP frame cache.");
                window.Show();
                window.Activate();
                window.RestoreTrayWindows();
                await WaitUntilAsync(
                    () => window.IsVisible &&
                          window.IsActive &&
                          ReferenceEquals(viewport.DataContext, secondSession),
                    "The workspace did not restore from the tray.");

                workspace.SelectedTab = firstSession;
                await WaitUntilAsync(
                    () => ReferenceEquals(viewport.DataContext, firstSession) &&
                          viewport.HasFrameBitmap,
                    "The first RDP tab did not recreate its frame after tray restore.");
                workspace.SelectedTab = secondSession;
                await WaitUntilAsync(
                    () => ReferenceEquals(viewport.DataContext, secondSession) &&
                          firstSession.HasCachedFrameBitmap,
                    "The inactive RDP tab did not retain its frame before disconnect.");

                if (closeTab)
                {
                    secondConnection.EmitFrame(frame, FrameBytes(800, 600, 3200));
                    await WaitUntilAsync(() => viewport.HasFrameBitmap, "The second RDP frame was not presented.");
                    await workspace.CloseSessionAsync(firstSession);
                    Assert.IsFalse(firstSession.HasCachedFrameBitmap);
                    Assert.IsFalse(firstSession.HasRemoteFrame);
                    Assert.IsTrue(firstConnection.IsDisposed);
                    Assert.AreSame(secondSession, workspace.SelectedRdpSession);
                    Assert.IsTrue(viewport.HasFrameBitmap);
                    return;
                }

                firstConnection.EmitDisconnected();
                await WaitUntilAsync(
                    () => firstSession.State == RdpSessionState.Disconnected,
                    "The inactive RDP session did not disconnect.");
                Assert.IsFalse(
                    firstSession.HasCachedFrameBitmap,
                    "A disconnected inactive RDP tab retained its frame cache.");
            }
            finally
            {
                window.Close();
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task StaleFrameRead_WaitsForTheNextCoalescedRedraw()
    {
        var host = await CreateRdpHostAsync("Stale frame lab", "198.51.100.31");
        var connection = new FakeRdpSessionConnection();
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(connection);
        var returnStale = true;
        var copyCount = 0;
        connection.CopyFrameHandler = (destination, stride, _) =>
        {
            copyCount++;
            var frame = connection.LatestFrame!.Value;
            if (returnStale)
            {
                return new RdpFrameReadResult(
                    RdpOperationStatus.StaleFrame,
                    frame);
            }

            var bytes = FrameBytes(frame.Width, frame.Height, frame.Stride);
            for (var row = 0; row < frame.Height; row++)
            {
                bytes.AsSpan(row * frame.Stride, frame.Width * 4)
                    .CopyTo(destination.Slice(row * stride, frame.Width * 4));
            }

            return new RdpFrameReadResult(RdpOperationStatus.Ok, frame);
        };

        await RunUiAsync(async () =>
        {
            var session = new RdpSessionTabViewModel(host, factory);
            var viewport = new RdpViewportView
            {
                DataContext = session,
            };
            var window = new Window
            {
                Width = 640,
                Height = 480,
                Content = viewport,
            };
            try
            {
                window.Show();
                await session.ConnectAsync();
                await WaitUntilAsync(
                    () => session.IsConnected,
                    "The RDP session did not connect.");

                var first = new RdpFrameInfo(2, 2, 8, 1, 1, null);
                connection.EmitFrame(first, FrameBytes(2, 2, 8));
                await WaitUntilAsync(
                    () => copyCount == 1,
                    "The viewport did not attempt the frame.");
                await Task.Delay(30);
                Dispatcher.UIThread.RunJobs();

                Assert.AreEqual(copyCount, 1);
                Assert.AreEqual(RdpSessionState.Connected, session.State);
                Assert.IsFalse(session.HasRemoteFrame);

                returnStale = false;
                var second = first with { Serial = 2 };
                connection.EmitFrame(second, FrameBytes(2, 2, 8));
                await WaitUntilAsync(
                    () => session.HasRemoteFrame,
                    "The next frame did not redraw the viewport.");
                Assert.AreEqual(copyCount, 2);
            }
            finally
            {
                window.Close();
                await session.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task DetachedViewport_DoesNotResubscribeOnDataContextChange()
    {
        var firstHost = await CreateRdpHostAsync(
            "Detached first",
            "198.51.100.32");
        var secondHost = await CreateRdpHostAsync(
            "Detached second",
            "198.51.100.33");
        var firstConnection = new FakeRdpSessionConnection();
        var secondConnection = new FakeRdpSessionConnection();
        var firstFactory = new UiRdpConnectionFactory();
        var secondFactory = new UiRdpConnectionFactory();
        firstFactory.EnqueueConnection(firstConnection);
        secondFactory.EnqueueConnection(secondConnection);

        await RunUiAsync(async () =>
        {
            var first = new RdpSessionTabViewModel(firstHost, firstFactory);
            var second = new RdpSessionTabViewModel(secondHost, secondFactory);
            var viewport = new RdpViewportView
            {
                DataContext = first,
            };
            var window = new Window
            {
                Width = 640,
                Height = 480,
                Content = viewport,
            };
            try
            {
                window.Show();
                await second.ConnectAsync();
                await WaitUntilAsync(
                    () => second.IsConnected,
                    "The second RDP session did not connect.");
                window.Close();

                viewport.DataContext = second;
                var copyCount = secondConnection.CopyCount;
                secondConnection.EmitFrame(
                    new RdpFrameInfo(2, 2, 8, 1, 1, null),
                    FrameBytes(2, 2, 8));
                await Task.Delay(30);
                Dispatcher.UIThread.RunJobs();

                Assert.AreEqual(copyCount, secondConnection.CopyCount);
            }
            finally
            {
                window.Close();
                await first.DisposeAsync();
                await second.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task StatusSurface_IsOpaqueAndReadableInBothThemes()
    {
        var host = await CreateRdpHostAsync("Status lab", "198.51.100.34");

        await RunUiAsync(async () =>
        {
            var session = new RdpSessionTabViewModel(
                host,
                new UiRdpConnectionFactory());
            var view = new RdpSessionView
            {
                DataContext = session,
            };
            var window = new Window
            {
                Width = 800,
                Height = 600,
                Content = view,
            };
            try
            {
                window.Show();
                foreach (var dark in new[] { false, true })
                {
                    Palette.Apply(dark);
                    Dispatcher.UIThread.RunJobs();

                    var surface = FindNamed<Border>(
                        view,
                        "RdpStatusSurface");
                    var title = FindNamed<TextBlock>(
                        view,
                        "RdpStatusTitle");
                    var description = FindNamed<TextBlock>(
                        view,
                        "RdpStatusDescription");
                    var background = ((SolidColorBrush)surface.Background!).Color;
                    var titleColor = ((SolidColorBrush)title.Foreground!).Color;
                    var descriptionColor =
                        ((SolidColorBrush)description.Foreground!).Color;

                    Assert.AreEqual((byte)255, background.A);
                    Assert.IsTrue(
                        ContrastRatio(background, titleColor) >= 4.5);
                    Assert.IsTrue(
                        ContrastRatio(background, descriptionColor) >= 4.5);
                }
            }
            finally
            {
                window.Close();
                await session.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task SuccessfulConnection_IsRecordedOnlyAfterConnectedStatus()
    {
        var now = new DateTimeOffset(
            2026,
            12,
            7,
            9,
            30,
            0,
            TimeSpan.Zero);
        var host = await CreateRdpHostAsync("History lab", "198.51.100.25");
        var connection = new FakeRdpSessionConnection
        {
            EmitConnectedOnStart = false,
        };
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(connection);

        await RunUiAsync(async () =>
        {
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                timeProvider: new FixedTimeProvider(now),
                rdpFactory: factory);
            try
            {
                await workspace.ConnectHostAsync(host);
                var before = await _service.GetAsync(host.Id);
                Assert.IsNull(before!.LastConnectedUtc);

                connection.EmitConnected();
                await WaitUntilAsync(
                    () => workspace.SelectedRdpSession?.IsConnected == true,
                    "The RDP tab did not apply the connected status.");
                await WaitUntilAsync(
                    async () =>
                        (await _service.GetAsync(host.Id))?.LastConnectedUtc == now,
                    "The connected RDP session was not recorded.");
            }
            finally
            {
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task CancellingConnectingSession_ReachesCancelledState()
    {
        var host = await CreateRdpHostAsync("Cancel lab", "198.51.100.26");
        var factory = new UiRdpConnectionFactory();
        factory.Enqueue(async (_, _, _, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return new FakeRdpSessionConnection();
        });

        await RunUiAsync(async () =>
        {
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                rdpFactory: factory);
            try
            {
                var connectTask = workspace.ConnectHostAsync(host);
                await WaitUntilAsync(
                    () => workspace.SelectedRdpSession?.State ==
                          RdpSessionState.Connecting,
                    "The RDP tab did not enter the connecting state.");
                var session = workspace.SelectedRdpSession!;

                session.CancelConnectionCommand.Execute(null);
                await connectTask;
                Assert.AreEqual(RdpSessionState.Cancelled, session.State);
                Assert.AreEqual(
                    Strings.Get("RdpCancelled"),
                    session.StatusTitle);
            }
            finally
            {
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task DisconnectedSession_ReconnectsWithANewConnection()
    {
        var host = await CreateRdpHostAsync("Reconnect lab", "198.51.100.27");
        var first = new FakeRdpSessionConnection();
        var second = new FakeRdpSessionConnection();
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(first);
        factory.EnqueueConnection(second);

        await RunUiAsync(async () =>
        {
            var session = new RdpSessionTabViewModel(host, factory);
            try
            {
                await session.ConnectAsync();
                await WaitUntilAsync(
                    () => session.IsConnected,
                    "The first RDP connection did not complete.");

                first.EmitDisconnected();
                await WaitUntilAsync(
                    () => session.State == RdpSessionState.Disconnected,
                    "The RDP session did not apply the disconnected status.");
                await WaitUntilAsync(
                    () => first.IsDisposed,
                    "Disconnect must release the connection while the tab remains open.");
                Assert.IsTrue(session.CanReconnect);
                Assert.AreEqual(
                    Strings.Get("RdpDisconnected"),
                    session.StatusTitle);

                await session.ReconnectCommand.ExecuteAsync(null);
                await WaitUntilAsync(
                    () => session.IsConnected,
                    "The RDP reconnect did not complete.");
                Assert.AreEqual(1, first.DisposeCount);
                Assert.AreEqual(1, second.StartCount);

                first.EmitDisconnected("STALE_DISCONNECT");
                first.EmitFault(
                    new InvalidOperationException("A stale native fault."));
                await Task.Delay(30);
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(RdpSessionState.Connected, session.State);
                Assert.AreEqual(
                    Strings.Get("RdpConnected"),
                    session.StatusTitle);
            }
            finally
            {
                await session.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task Disconnect_FreeFailureKeepsTabAndReconnectRetriesTheSameConnection()
    {
        var host = await CreateRdpHostAsync(
            "Reconnect cleanup lab",
            "198.51.100.43");
        var first = new FakeRdpSessionConnection();
        var second = new FakeRdpSessionConnection();
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(first);
        factory.EnqueueConnection(second);

        await RunUiAsync(async () =>
        {
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                rdpFactory: factory);
            try
            {
                await workspace.ConnectHostAsync(host);
                await WaitUntilAsync(
                    () => workspace.SelectedRdpSession?.IsConnected == true,
                    "The first RDP connection did not complete.");
                var session = workspace.SelectedRdpSession!;

                first.DisposeFailuresRemaining = 1;
                first.EmitDisconnected();
                await WaitUntilAsync(
                    () => session.Notice == Strings.Get("RdpCleanupError"),
                    "Disconnect did not report its cleanup failure.");

                Assert.AreEqual(1, workspace.Tabs.Count);
                Assert.AreSame(session, workspace.SelectedTab);
                Assert.AreSame(session, workspace.SelectedRdpSession);
                Assert.AreEqual(RdpSessionState.Disconnected, session.State);
                Assert.AreEqual(1, first.DisposeCount);
                Assert.IsFalse(first.IsDisposed);
                Assert.AreEqual(
                    Strings.Get("RdpCleanupError"),
                    session.Notice);
                Assert.AreEqual(1, factory.CreateCount);

                await session.ReconnectCommand.ExecuteAsync(null);
                await WaitUntilAsync(
                    () => session.IsConnected,
                    "The RDP reconnect did not complete after cleanup retry.");

                Assert.IsTrue(first.IsDisposed);
                Assert.AreEqual(1, second.StartCount);
                Assert.AreEqual(1, workspace.Tabs.Count);
            }
            finally
            {
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task Reconnect_AndSessionDispose_ReleaseConnectionOnce()
    {
        var host = await CreateRdpHostAsync(
            "Reconnect dispose race lab",
            "198.51.100.44");
        var connection = new FakeRdpSessionConnection();
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(connection);
        factory.EnqueueConnection(new FakeRdpSessionConnection());

        await RunUiAsync(async () =>
        {
            var session = new RdpSessionTabViewModel(host, factory);
            var release = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                await session.ConnectAsync();
                await WaitUntilAsync(
                    () => session.IsConnected,
                    "The RDP session did not connect.");

                connection.DisposeDelay = release.Task;
                connection.EmitDisconnected();
                await WaitUntilAsync(
                    () => session.State == RdpSessionState.Disconnected && connection.DisposeCount == 1,
                    "Disconnect did not begin releasing the connection.");

                var reconnectTask = session.ReconnectCommand.ExecuteAsync(null);
                var disposeTask = session.DisposeAsync().AsTask();
                await Task.Delay(50);
                var disposeCountBeforeRelease = connection.DisposeCount;
                release.TrySetResult();
                await reconnectTask;
                await disposeTask;

                Assert.AreEqual(
                    1,
                    disposeCountBeforeRelease,
                    "Session dispose entered the same connection release.");
                Assert.AreEqual(1, connection.MaxConcurrentDisposeCount);
                Assert.AreEqual(1, connection.DisposeCount);
                Assert.IsTrue(connection.IsDisposed);
            }
            finally
            {
                release.TrySetResult();
                await session.DisposeAsync();
            }
        });
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CertificateTrustStoreFailure_HasDistinctPresentationAndKeepsTabOpen(bool wrapped)
    {
        var host = await CreateRdpHostAsync("Certificate store failure lab", "198.51.100.27");
        var storeFailure = new HostConnectionException(
            HostConnectionError.HostKeyVerificationUnavailable,
            "trust-store-read-or-save-failed");
        Exception failure = wrapped
            ? new RdpBridgeException(RdpBridgeFailureKind.Callback,
                "certificate-callback-failed", innerException: storeFailure)
            : storeFailure;
        var presentation = RdpErrorPresenter.ForException(failure);
        Assert.AreEqual("RdpCertificateTrustFailed", presentation.TitleKey);
        Assert.AreEqual("RdpCertificateTrustFailedDescription", presentation.MessageKey);

        var factory = new UiRdpConnectionFactory();
        factory.EnqueueFailure(failure);
        await RunUiAsync(async () =>
        {
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                rdpFactory: factory);
            try
            {
                await workspace.ConnectHostAsync(host);
                await WaitUntilAsync(() => workspace.SelectedRdpSession?.State == RdpSessionState.Failed,
                    "The certificate trust store failure was not presented.");
                var session = workspace.SelectedRdpSession!;
                Assert.AreEqual(Strings.Get("RdpCertificateTrustFailed"), session.StatusTitle);
                Assert.AreEqual(Strings.Get("RdpCertificateTrustFailedDescription"), session.StatusDescription);
                Assert.AreNotEqual(Strings.Get("RdpBackendUnavailable"), session.StatusTitle);
                Assert.IsFalse(session.StatusDescription.Contains(storeFailure.Message, StringComparison.Ordinal));
                Assert.AreEqual(1, workspace.Tabs.Count);
                Assert.IsTrue(session.CanReconnect);
            }
            finally
            {
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task BackendFailure_HasDistinctPresentationAndKeepsTabOpen()
    {
        var host = await CreateRdpHostAsync("Backend lab", "198.51.100.28");
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueFailure(new RdpBridgeException(
            RdpBridgeFailureKind.LibraryLoad,
            "The native RDP library could not be loaded."));

        await RunUiAsync(async () =>
        {
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                rdpFactory: factory);
            try
            {
                await workspace.ConnectHostAsync(host);
                await WaitUntilAsync(
                    () => workspace.SelectedRdpSession?.State ==
                          RdpSessionState.Failed,
                    "The RDP backend failure was not presented.");
                var session = workspace.SelectedRdpSession!;

                Assert.AreEqual(1, workspace.Tabs.Count);
                Assert.AreEqual(
                    Strings.Get("RdpBackendUnavailable"),
                    session.StatusTitle);
                Assert.IsTrue(session.CanReconnect);
            }
            finally
            {
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task CloseSession_ReleasesRdpConnectionAndRemovesTab()
    {
        var host = await CreateRdpHostAsync("Close lab", "198.51.100.29");
        var connection = new FakeRdpSessionConnection();
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(connection);

        await RunUiAsync(async () =>
        {
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                rdpFactory: factory);
            try
            {
                await workspace.ConnectHostAsync(host);
                await WaitUntilAsync(
                    () => workspace.SelectedRdpSession?.IsConnected == true,
                    "The RDP session did not connect.");
                var session = workspace.SelectedRdpSession!;

                await workspace.CloseSessionAsync(session);
                Assert.AreEqual(0, workspace.Tabs.Count);
                Assert.AreEqual(0, workspace.Sessions.Count);
                Assert.IsNull(workspace.SelectedTab);
                Assert.AreEqual(1, connection.CancelCount);
                Assert.AreEqual(
                    RdpCancelReason.User,
                    connection.LastCancelReason);
                Assert.AreEqual(1, connection.DisposeCount);
                Assert.IsTrue(connection.IsDisposed);
            }
            finally
            {
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task CloseSession_CancelFailureStillReleasesConnection()
    {
        var host = await CreateRdpHostAsync("Close cancel lab", "198.51.100.35");
        var connection = new FakeRdpSessionConnection
        {
            CancelException = new InvalidOperationException(
                "The native RDP cancel request failed."),
        };
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(connection);

        await RunUiAsync(async () =>
        {
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                rdpFactory: factory);
            try
            {
                await workspace.ConnectHostAsync(host);
                await WaitUntilAsync(
                    () => workspace.SelectedRdpSession?.IsConnected == true,
                    "The RDP session did not connect.");
                var session = workspace.SelectedRdpSession!;

                await workspace.CloseSessionAsync(session);

                Assert.AreEqual(0, workspace.Tabs.Count);
                Assert.AreEqual(1, connection.CancelCount);
                Assert.AreEqual(1, connection.DisposeCount);
                Assert.IsTrue(connection.IsDisposed);
                Assert.IsFalse(workspace.HasCloseError);
            }
            finally
            {
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task CloseSession_FreeFailureKeepsTabAndRetriesTheSameConnection()
    {
        var host = await CreateRdpHostAsync("Close retry lab", "198.51.100.36");
        var connection = new FakeRdpSessionConnection
        {
            DisposeFailuresRemaining = 1,
        };
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(connection);

        await RunUiAsync(async () =>
        {
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                rdpFactory: factory);
            try
            {
                await workspace.ConnectHostAsync(host);
                await WaitUntilAsync(
                    () => workspace.SelectedRdpSession?.IsConnected == true,
                    "The RDP session did not connect.");
                var session = workspace.SelectedRdpSession!;

                await workspace.CloseSessionAsync(session);

                Assert.AreEqual(1, workspace.Tabs.Count);
                Assert.AreSame(session, workspace.SelectedTab);
                Assert.AreEqual(1, connection.DisposeCount);
                Assert.IsFalse(connection.IsDisposed);
                Assert.AreEqual(
                    Strings.Get("RdpCleanupError"),
                    workspace.CloseError);

                await workspace.CloseSessionAsync(session);

                Assert.AreEqual(0, workspace.Tabs.Count);
                Assert.IsNull(workspace.SelectedTab);
                Assert.AreEqual(2, connection.DisposeCount);
                Assert.IsTrue(connection.IsDisposed);
            }
            finally
            {
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task LateFactoryConnection_RemainsOwnedUntilReleaseSucceeds()
    {
        var host = await CreateRdpHostAsync("Late factory lab", "198.51.100.37");
        var connection = new FakeRdpSessionConnection
        {
            DisposeFailuresRemaining = 1,
        };
        var factory = new UiRdpConnectionFactory();
        var entered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Enqueue(async (_, _, _, _) =>
        {
            entered.TrySetResult();
            await release.Task;
            return connection;
        });

        await RunUiAsync(async () =>
        {
            var session = new RdpSessionTabViewModel(host, factory);
            var connectTask = session.ConnectAsync();
            await entered.Task;
            var firstDispose = session.DisposeAsync().AsTask();
            release.TrySetResult();

            await Assert.ThrowsExactlyAsync<AggregateException>(
                async () => await firstDispose);
            await connectTask;

            Assert.AreEqual(1, connection.DisposeCount);
            Assert.IsFalse(connection.IsDisposed);

            await session.DisposeAsync();

            Assert.AreEqual(2, connection.DisposeCount);
            Assert.IsTrue(connection.IsDisposed);
        });
    }

    [TestMethod]
    public async Task CancelledLateFactoryConnection_IsReleasedOnce()
    {
        var host = await CreateRdpHostAsync("Cancel late factory lab", "198.51.100.41");
        var connection = new FakeRdpSessionConnection();
        var factory = new UiRdpConnectionFactory();
        var entered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Enqueue(async (_, _, _, _) =>
        {
            entered.TrySetResult();
            await release.Task;
            return connection;
        });

        await RunUiAsync(async () =>
        {
            var session = new RdpSessionTabViewModel(host, factory);
            try
            {
                var connectTask = session.ConnectAsync();
                await entered.Task;
                session.CancelConnectionCommand.Execute(null);
                release.TrySetResult();

                await connectTask;

                Assert.AreEqual(RdpSessionState.Cancelled, session.State);
                Assert.AreEqual(1, connection.DisposeCount);
                Assert.IsTrue(connection.IsDisposed);
            }
            finally
            {
                await session.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task RdpTab_EnablesFullscreenAndCombinationKeys()
    {
        var host = await CreateRdpHostAsync("Actions lab", "198.51.100.30");
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(new FakeRdpSessionConnection());

        await RunUiAsync(async () =>
        {
            Palette.Apply(dark: false);
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                rdpFactory: factory);
            var window = new WorkspaceWindow(workspace)
            {
                Width = 1000,
                Height = 700,
            };
            try
            {
                window.Show();
                await workspace.ConnectHostAsync(host);
                await WaitUntilAsync(
                    () => workspace.SelectedRdpSession?.IsConnected == true,
                    "The RDP session did not connect.");
                await WaitUntilAsync(
                    () => FindNamed<StackPanel>(
                              window,
                              "RdpTitleTools")
                          .IsEffectivelyVisible,
                    "The RDP action group did not become visible.");

                var fullscreen = FindNamed<Arc.Button>(
                    window,
                    "RdpFullscreenButton");
                var keys = FindNamed<Arc.Button>(
                    window,
                    "RdpKeysButton");
                Assert.IsTrue(fullscreen.IsEffectivelyVisible);
                Assert.IsTrue(keys.IsEffectivelyVisible);
                Assert.IsTrue(fullscreen.IsEnabled);
                Assert.IsTrue(keys.IsEnabled);
                Assert.IsFalse(FindNamed<StackPanel>(
                    window,
                    "TitleTools").IsEffectivelyVisible);
            }
            finally
            {
                window.Close();
                await workspace.DisposeAsync();
            }
        });
    }

    private async Task<HostProfile> CreateRdpHostAsync(
        string name,
        string address)
    {
        return await _service.CreateAsync(new HostProfile
        {
            Name = name,
            Address = address,
            Port = 3389,
            Username = "administrator",
            Protocol = ConnectionProtocol.Rdp,
            Tags = [],
            Notes = string.Empty,
        });
    }

    private async Task<HostProfile> CreateSshHostAsync(
        string name,
        string address)
    {
        return await _service.CreateAsync(new HostProfile
        {
            Name = name,
            Address = address,
            Port = 22,
            Username = "operator",
            Protocol = ConnectionProtocol.Ssh,
            Tags = [],
            Notes = string.Empty,
        });
    }

    private static byte[] FrameBytes(
        int width,
        int height,
        int stride,
        byte blue = 0,
        byte green = 0,
        byte red = 255)
    {
        var bytes = new byte[stride * height];
        for (var row = 0; row < height; row++)
        {
            for (var column = 0; column < width; column++)
            {
                var offset = row * stride + column * 4;
                bytes[offset] = blue;
                bytes[offset + 1] = green;
                bytes[offset + 2] = red;
                bytes[offset + 3] = 255;
            }
        }

        return bytes;
    }

    private static SKBitmap CaptureRenderedWindow(Window window)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
            Dispatcher.UIThread.RunJobs();
            using var frame = window.GetLastRenderedFrame();
            if (frame is null)
            {
                continue;
            }

            using var stream = new MemoryStream();
            frame.Save(stream, PngBitmapEncoderOptions.Default);
            if (stream.Length == 0)
            {
                continue;
            }

            stream.Position = 0;
            var bitmap = SKBitmap.Decode(stream);
            if (bitmap is not null)
            {
                return bitmap;
            }
        }

        throw new AssertFailedException(
            "The rendered RDP viewport could not be decoded.");
    }

    private static void AssertCenterRgb(
        SKBitmap bitmap,
        byte red,
        byte green,
        byte blue,
        string label)
    {
        var color = bitmap.GetPixel(
            bitmap.Width / 2,
            bitmap.Height / 2);
        Assert.IsTrue(
            Math.Abs(color.Red - red) <= 2 &&
            Math.Abs(color.Green - green) <= 2 &&
            Math.Abs(color.Blue - blue) <= 2,
            $"{label} center RGB was {color.Red},{color.Green},{color.Blue}.");
    }

    private static RdpCertificateRequest CreateCertificateRequest(
        HostProfile host,
        string fingerprint = "AA:BB:CC",
        string? previousFingerprint = null,
        RdpCertificatePurpose purpose = RdpCertificatePurpose.Desktop)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var evidence = (RdpCertificateEvidence)Activator.CreateInstance(
            typeof(RdpCertificateEvidence),
            flags,
            binder: null,
            args:
            [
                false,
                false,
                fingerprint,
                "CN=rdp.test",
                "CN=test-issuer",
                "rdp.test",
                new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
                new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero),
            ],
            culture: CultureInfo.InvariantCulture)!;
        return (RdpCertificateRequest)Activator.CreateInstance(
            typeof(RdpCertificateRequest),
            flags,
            binder: null,
            args:
            [
                previousFingerprint is null ? RdpCertificateKind.Unknown : RdpCertificateKind.Changed,
                RdpCertificateFlags.Pem | (previousFingerprint is null ? RdpCertificateFlags.None : RdpCertificateFlags.Changed),
                purpose,
                host.Address,
                host.Port,
                evidence,
                previousFingerprint,
            ],
            culture: CultureInfo.InvariantCulture)!;
    }

    private static void AssertKeyboard(
        RdpInputEvent input,
        int scanCode,
        RdpKeyboardFlags flags)
    {
        Assert.AreEqual(RdpInputType.Keyboard, input.Type);
        Assert.AreEqual(scanCode, input.Code);
        Assert.AreEqual(flags, (RdpKeyboardFlags)input.Flags);
    }

    private static void AssertMouse(
        RdpInputEvent input,
        RdpMouseFlags flags,
        int x,
        int y)
    {
        Assert.AreEqual(RdpInputType.Mouse, input.Type);
        Assert.AreEqual(flags, (RdpMouseFlags)input.Flags);
        Assert.AreEqual(x, input.X);
        Assert.AreEqual(y, input.Y);
    }

    private static string DescribeInput(
        IEnumerable<RdpInputEvent> events)
    {
        return string.Join(
            " | ",
            events.Select(input =>
                $"{input.Type}:0x{input.Flags:X4}:{input.Code}:{input.X},{input.Y}"));
    }

    private static void RaiseKey(
        Control target,
        Key key,
        PhysicalKey physicalKey,
        bool release)
    {
        target.RaiseEvent(new KeyEventArgs
        {
            RoutedEvent = release
                ? InputElement.KeyUpEvent
                : InputElement.KeyDownEvent,
            Key = key,
            PhysicalKey = physicalKey,
            KeyModifiers = KeyModifiers.None,
        });
    }

    private static void AssertHorizontalBounds(
        Visual container,
        Control child,
        string name)
    {
        var origin = child.TranslatePoint(
            new Point(0, 0),
            container) ?? throw new AssertFailedException(
            $"The {name} is not in the certificate body.");
        Assert.IsTrue(
            origin.X >= -0.5 &&
            origin.X + child.Bounds.Width <=
            container.Bounds.Width + 0.5,
            $"The {name} extends beyond the certificate body horizontally.");
    }

    private static bool TryGetHittableButtonPoint(
        Window window,
        Button button,
        out Point point)
    {
        point = default;
        if (!button.IsEffectivelyVisible ||
            !button.IsEnabled ||
            !button.IsHitTestVisible ||
            button.Bounds.Width <= 0.5 ||
            button.Bounds.Height <= 0.5 ||
            button.TranslatePoint(
                new Point(
                    button.Bounds.Width / 2,
                    button.Bounds.Height / 2),
                window) is not { } center)
        {
            return false;
        }

        point = center;
        var hit = window.InputHitTest(point) as Visual;
        return hit is not null &&
               (ReferenceEquals(hit, button) ||
                hit.GetVisualAncestors().Any(ancestor =>
                    ReferenceEquals(ancestor, button)));
    }

    private static void CaptureVerificationScreenshot(
        Window window,
        string directoryName,
        string fileName)
    {
        Dispatcher.UIThread.RunJobs();
        using var frame = window.CaptureRenderedFrame();
        Assert.IsNotNull(
            frame,
            "The certificate dialog screenshot could not be rendered.");
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null &&
               !File.Exists(Path.Combine(
                   root.FullName,
                   "NestDeck.slnx")))
        {
            root = root.Parent;
        }

        var directory = Path.Combine(
            root?.FullName ?? throw new AssertFailedException(
                "The repository root was not found."),
            "artifacts",
            "verify",
            directoryName);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, fileName);
        frame.Save(path);
        Assert.IsTrue(
            new FileInfo(path).Length > 1_024,
            "The certificate dialog screenshot is empty.");
    }

    private static T FindNamed<T>(Visual root, string name)
        where T : Control
    {
        return root.GetVisualDescendants()
            .OfType<T>()
            .Single(control => control.Name == name);
    }

    private static async Task RunUiAsync(Func<Task> action)
    {
        await UiTestRunner.RunAsync(action);
    }

    private static async Task WaitUntilAsync(
        Func<bool> condition,
        string failureMessage)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            if (stopwatch.Elapsed > TimeSpan.FromSeconds(5))
            {
                Assert.Fail(failureMessage);
            }

            await Task.Delay(25);
        }
    }

    private static async Task WaitUntilAsync(
        Func<Task<bool>> condition,
        string failureMessage)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!await condition())
        {
            if (stopwatch.Elapsed > TimeSpan.FromSeconds(5))
            {
                Assert.Fail(failureMessage);
            }

            await Task.Delay(25);
        }
    }

    private static double ContrastRatio(Color first, Color second)
    {
        var firstLuminance = RelativeLuminance(first);
        var secondLuminance = RelativeLuminance(second);
        return (Math.Max(firstLuminance, secondLuminance) + 0.05) /
               (Math.Min(firstLuminance, secondLuminance) + 0.05);
    }

    private static double RelativeLuminance(Color color)
    {
        return 0.2126 * LinearChannel(color.R) +
               0.7152 * LinearChannel(color.G) +
               0.0722 * LinearChannel(color.B);
    }

    private static double LinearChannel(byte channel)
    {
        var value = channel / 255d;
        return value <= 0.04045
            ? value / 12.92
            : Math.Pow((value + 0.055) / 1.055, 2.4);
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
