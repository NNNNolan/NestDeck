using System.Net;
using System.Text;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Controls.Platform;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Remote.AI;
using Remote.Core.Hosts;
using Remote.Core.Security;
using Remote.Mobile;
using Remote.Mobile.Platform;
using Remote.Mobile.Services;
using Remote.Mobile.ViewModels;
using Remote.Mobile.Views;
using Remote.Services;
using Remote.Services.Ai;

namespace Remote.Mobile.Tests;

[TestClass]
public sealed class MobileInsetsAndIslandTests
{
    [TestMethod]
    public void CalculateRootMarginLiftsBottomAboveAndroidEdgeToEdgeKeyboard()
    {
        var safeArea = new Thickness(0, 36, 0, 24);
        var occluded = new Rect(0, 476, 390, 300);

        var margin = MainView.CalculateRootMargin(
            safeArea,
            viewHeight: 800,
            InputPaneState.Open,
            occluded,
            transitionRect: default,
            isFullscreen: false);

        Assert.AreEqual(new Thickness(0, 36, 0, 324), margin);
    }

    [TestMethod]
    public void CalculateRootMarginUsesLiveAndroidOccludedRectBeforeInputPaneStateFlips()
    {
        var safeArea = new Thickness(0, 36, 0, 24);
        var occluded = new Rect(0, 476, 390, 300);

        var margin = MainView.CalculateRootMargin(
            safeArea,
            viewHeight: 800,
            InputPaneState.Closed,
            occluded,
            transitionRect: default,
            isFullscreen: false,
            isDialogOpen: false,
            liveOccludedWhenClosed: true);

        Assert.AreEqual(new Thickness(0, 36, 0, 324), margin);
    }

    [TestMethod]
    public void CalculateRootMarginIgnoresClosedIosOffscreenKeyboardFrame()
    {
        var safeArea = new Thickness(0, 47, 0, 34);
        var occluded = new Rect(0, 812, 390, 336);

        var margin = MainView.CalculateRootMargin(
            safeArea,
            viewHeight: 812,
            InputPaneState.Closed,
            occluded,
            transitionRect: default,
            isFullscreen: false,
            isDialogOpen: false,
            liveOccludedWhenClosed: false);

        Assert.AreEqual(new Thickness(0, 47, 0, 34), margin);
    }

    [TestMethod]
    public void CalculateRootMarginKeepsRdpFullscreenZeroAndLiftsBottomDialogs()
    {
        var safeArea = new Thickness(44, 0, 44, 21);
        var occluded = new Rect(0, 179, 844, 190);

        var fullscreenMargin = MainView.CalculateRootMargin(
            safeArea,
            viewHeight: 390,
            InputPaneState.Open,
            occluded,
            transitionRect: default,
            isFullscreen: true,
            isDialogOpen: false);
        var dialogMargin = MainView.CalculateRootMargin(
            safeArea,
            viewHeight: 390,
            InputPaneState.Open,
            occluded,
            transitionRect: default,
            isFullscreen: true,
            isDialogOpen: true);

        Assert.AreEqual(default, fullscreenMargin);
        Assert.AreEqual(new Thickness(0, 0, 0, 211), dialogMargin);
    }

    [TestMethod]
    public void CalculateNavigationInsetsAnchorsBottomBarFlushToSafeAreaAndHidesWhenKeyboardOpens()
    {
        var safeArea = new Thickness(0, 36, 0, 24);

        var phoneIdle = MainView.CalculateNavigationInsets(
            safeArea,
            viewHeight: 800,
            InputPaneState.Closed,
            occludedRect: default,
            transitionRect: default,
            isTablet: false);
        Assert.AreEqual(new Thickness(0, 36, 0, 0), phoneIdle.ShellMargin);
        Assert.AreEqual(default, phoneIdle.PageMargin);
        Assert.AreEqual(new Thickness(6, 4, 6, 32), phoneIdle.BottomBarPadding);
        Assert.IsTrue(phoneIdle.IsBottomBarVisible);

        var phoneTyping = MainView.CalculateNavigationInsets(
            safeArea,
            viewHeight: 800,
            InputPaneState.Open,
            occludedRect: new Rect(0, 476, 390, 300),
            transitionRect: default,
            isTablet: false);
        Assert.AreEqual(new Thickness(0, 36, 0, 324), phoneTyping.ShellMargin);
        Assert.IsFalse(phoneTyping.IsBottomBarVisible);

        var ipadSplitViewTyping = MainView.CalculateNavigationInsets(
            new Thickness(0, 24, 0, 20),
            viewHeight: 700,
            InputPaneState.Open,
            occludedRect: new Rect(0, 500, 640, 336),
            transitionRect: default,
            isTablet: true);
        Assert.AreEqual(new Thickness(0, 24, 0, 200), ipadSplitViewTyping.ShellMargin);
        Assert.IsFalse(ipadSplitViewTyping.IsBottomBarVisible);
    }

    [TestMethod]
    public async Task RdpDynamicIslandCoordinatesPanelsModeAndModifiers()
    {
        using var temp = new TemporaryPlatformScope();
        MobileHost.Configure(temp.Platform);
        var preferences = new MobilePreferencesService();
        var runtime = new MobileRdpSession(new HostProfile { Name = "WinBox" }, null!, temp.Platform);
        await using var viewModel = new RdpWorkspaceViewModel(runtime, temp.Platform, preferences);

        Assert.IsTrue(viewModel.IsIslandExpanded);
        Assert.AreEqual("触控", viewModel.ModeLabel);
        Assert.IsFalse(viewModel.IsMouseMode);

        viewModel.ToggleMode();
        Assert.IsTrue(viewModel.IsMouseMode);
        Assert.AreEqual("鼠标", viewModel.ModeLabel);

        viewModel.ToggleComboMenu();
        Assert.IsTrue(viewModel.IsComboMenuOpen);
        Assert.IsFalse(viewModel.IsZoomMenuOpen);
        Assert.IsFalse(viewModel.IsKeyRowOpen);
        Assert.IsFalse(viewModel.IsKeyboardOpen);

        viewModel.ToggleZoomMenu();
        Assert.IsFalse(viewModel.IsComboMenuOpen);
        Assert.IsTrue(viewModel.IsZoomMenuOpen);
        Assert.IsFalse(viewModel.IsKeyRowOpen);
        Assert.IsFalse(viewModel.IsKeyboardOpen);
        Assert.AreEqual("1.0x", viewModel.ZoomLabel);

        viewModel.SetZoomScale(2.5);
        Assert.AreEqual(2.5, viewModel.ZoomScale);
        Assert.IsTrue(viewModel.IsZoom25);
        Assert.AreEqual("2.5x", viewModel.ZoomLabel);

        viewModel.SetZoomScale(5.0);
        Assert.AreEqual(3.0, viewModel.ZoomScale);
        Assert.IsTrue(viewModel.IsZoom30);

        viewModel.ToggleKeyRow();
        Assert.IsFalse(viewModel.IsComboMenuOpen);
        Assert.IsFalse(viewModel.IsZoomMenuOpen);
        Assert.IsTrue(viewModel.IsKeyRowOpen);

        viewModel.ToggleKeyboard();
        Assert.IsFalse(viewModel.IsKeyRowOpen);
        Assert.IsTrue(viewModel.IsKeyboardOpen);

        viewModel.SendKey("CTRL");
        Assert.IsTrue(viewModel.IsCtrlArmed);
        Assert.IsTrue(viewModel.HasArmedModifier);
        viewModel.SendKey("ESC");
        Assert.IsFalse(viewModel.HasArmedModifier);

        viewModel.CollapseIsland();
        Assert.IsFalse(viewModel.IsIslandExpanded);
        Assert.IsFalse(viewModel.IsComboMenuOpen);
        Assert.IsFalse(viewModel.IsZoomMenuOpen);
        Assert.IsFalse(viewModel.IsKeyRowOpen);
        Assert.IsFalse(viewModel.IsKeyboardOpen);

        viewModel.OpenKeyboard();
        Assert.IsTrue(viewModel.IsIslandExpanded);
        Assert.IsTrue(viewModel.IsKeyboardOpen);
        Assert.IsFalse(viewModel.IsComboMenuOpen);
        Assert.IsFalse(viewModel.IsZoomMenuOpen);
        Assert.IsFalse(viewModel.IsKeyRowOpen);

        temp.Platform.Orientations.Clear();
        await viewModel.OnHiddenAsync();
        CollectionAssert.AreEqual(new[] { MobileOrientation.Portrait }, temp.Platform.Orientations);
    }

    [TestMethod]
    public async Task RdpSessionDisposeRestoresPortraitOrientation()
    {
        using var temp = new TemporaryPlatformScope();
        var runtime = new MobileRdpSession(new HostProfile { Name = "WinBox" }, null!, temp.Platform);

        await runtime.DisposeAsync();

        CollectionAssert.AreEqual(new[] { MobileOrientation.Portrait }, temp.Platform.Orientations);
    }

    [TestMethod]
    public void RdpZoomPanSlidesAndClampsWithinScaledBounds()
    {
        var pannedRightBottom = RdpWorkspaceView.PanZoomViewport(
            startPanX: 0,
            startPanY: 0,
            deltaX: -260,
            deltaY: -180,
            viewportWidth: 800,
            viewportHeight: 400,
            zoomScale: 2.0);
        Assert.AreEqual((-260d, -180d), pannedRightBottom);

        var clamped = RdpWorkspaceView.PanZoomViewport(
            startPanX: -260,
            startPanY: -180,
            deltaX: -700,
            deltaY: 500,
            viewportWidth: 800,
            viewportHeight: 400,
            zoomScale: 2.0);
        Assert.AreEqual((-800d, 0d), clamped);

        var followed = RdpWorkspaceView.FollowZoomCursor(
            panX: 0,
            panY: 0,
            normalizedX: 0.75,
            normalizedY: 0.85,
            viewportWidth: 800,
            viewportHeight: 400,
            zoomScale: 2.0);
        Assert.AreEqual((-480d, -320d), followed);
    }

    [TestMethod]
    public void StabilizeSafeAreaPaddingSuppressesTransientBottomZeroJitter()
    {
        Thickness portraitCache = default;
        var initial = MainView.StabilizeSafeAreaPadding(
            new Thickness(0, 36, 0, 21),
            ref portraitCache,
            systemBarVisible: true);
        Assert.AreEqual(new Thickness(0, 36, 0, 21), initial);

        var bottomGlitch = MainView.StabilizeSafeAreaPadding(
            new Thickness(0, 36, 0, 0),
            ref portraitCache,
            systemBarVisible: true);
        Assert.AreEqual(new Thickness(0, 36, 0, 21), bottomGlitch);

        var fullZeroGlitch = MainView.StabilizeSafeAreaPadding(
            default,
            ref portraitCache,
            systemBarVisible: true);
        Assert.AreEqual(new Thickness(0, 36, 0, 21), fullZeroGlitch);

        Thickness landscapeCache = default;
        _ = MainView.StabilizeSafeAreaPadding(
            new Thickness(44, 0, 0, 21),
            ref landscapeCache,
            systemBarVisible: true);
        var flippedCutout = MainView.StabilizeSafeAreaPadding(
            new Thickness(0, 0, 44, 0),
            ref landscapeCache,
            systemBarVisible: true);
        Assert.AreEqual(new Thickness(0, 0, 44, 21), flippedCutout);

        Thickness threeButtonLandscape = default;
        _ = MainView.StabilizeSafeAreaPadding(
            new Thickness(0, 32, 48, 0),
            ref threeButtonLandscape,
            systemBarVisible: true);
        _ = MainView.StabilizeSafeAreaPadding(
            new Thickness(0, 32, 48, 48),
            ref threeButtonLandscape,
            systemBarVisible: true,
            isKeyboardOpen: true);
        var afterKeyboardClosed = MainView.StabilizeSafeAreaPadding(
            new Thickness(0, 32, 48, 0),
            ref threeButtonLandscape,
            systemBarVisible: true);
        Assert.AreEqual(new Thickness(0, 32, 48, 0), afterKeyboardClosed);

        var fullscreen = MainView.StabilizeSafeAreaPadding(
            default,
            ref landscapeCache,
            systemBarVisible: false);
        Assert.AreEqual(default, fullscreen);
    }

    [TestMethod]
    public void MobileInputSanitizerStripsEmbeddedAndTrailingNulls()
    {
        Assert.AreEqual("P@ssw0rd", MobileInputSanitizer.StripNulls("P@ss\0w0rd\0"));
        Assert.AreEqual(string.Empty, MobileInputSanitizer.StripNulls("\0\0"));
        CollectionAssert.AreEqual(
            "secret"u8.ToArray(),
            MobileInputSanitizer.StripNullBytes("sec\0ret\0"u8));
        Assert.AreEqual(0, MobileInputSanitizer.StripNullBytes([0, 0]).Length);
    }

    [TestMethod]
    public async Task SessionsRefreshPreservesItemIdentityAndSshOpensMainAiContext()
    {
        using var temp = new TemporaryPlatformScope();
        MobileHost.Configure(temp.Platform);
        var preferences = new MobilePreferencesService();
        var manager = new MobileSessionManager();
        var hostA = new HostProfile { Id = Guid.NewGuid(), Name = "NodeA", Protocol = ConnectionProtocol.Ssh };
        var hostB = new HostProfile { Id = Guid.NewGuid(), Name = "NodeB", Protocol = ConnectionProtocol.Ssh };
        var shell = new TestShell();
        await using var runtimeA = new MobileSshSession(hostA, shell);
        await using var runtimeB = new MobileSshSession(hostB, shell);
        _ = manager.Track(runtimeA);
        _ = manager.Track(runtimeB);

        var sessionsVm = new SessionsViewModel(manager);
        var firstItem = sessionsVm.Active[0];
        sessionsVm.Refresh();
        sessionsVm.RefreshLive();
        Assert.AreSame(firstItem, sessionsVm.Active[0]);

        var openedAi = false;
        await using var sshVm = new SshWorkspaceViewModel(runtimeA, preferences, temp.Platform)
        {
            OpenAiRequested = () => openedAi = true,
        };
        sshVm.RequestOpenAi();
        Assert.IsTrue(openedAi);
    }

    [TestMethod]
    public async Task AiContextCardReturnsToBoundSessionWithoutOverlappingComposer()
    {
        using var temp = new TemporaryPlatformScope();
        MobileHost.Configure(temp.Platform);
        var services = new ServiceCollection();
        services.AddSingleton<IMobilePlatform>(temp.Platform);
        services.AddRemoteServices(temp.Platform.DatabasePath, temp.Platform.CreateSecretStore());
        services.AddSingleton<MobilePreferencesService>();
        services.AddSingleton<MobileSessionManager>();
        services.AddSingleton<MobileRdpLauncher>();
        services.AddSingleton<MainViewModel>();
        await using var provider = services.BuildServiceProvider();

        var manager = provider.GetRequiredService<MobileSessionManager>();
        var preferences = provider.GetRequiredService<MobilePreferencesService>();
        var mainVm = provider.GetRequiredService<MainViewModel>();
        var hostA = new HostProfile { Id = Guid.NewGuid(), Name = "NodeA", Protocol = ConnectionProtocol.Ssh };
        var hostB = new HostProfile { Id = Guid.NewGuid(), Name = "NodeB", Protocol = ConnectionProtocol.Ssh };
        var shell = new TestShell();
        await using var runtimeA = new MobileSshSession(hostA, shell);
        await using var runtimeB = new MobileSshSession(hostB, shell);
        await using var workspaceA = new SshWorkspaceViewModel(runtimeA, preferences, temp.Platform);
        await using var workspaceB = new SshWorkspaceViewModel(runtimeB, preferences, temp.Platform);
        var recordA = manager.Track(runtimeA);
        recordA.Workspace = workspaceA;
        var recordB = manager.Track(runtimeB);
        recordB.Workspace = workspaceB;

        Assert.IsTrue(mainVm.HasCapsule);

        mainVm.Hosts.OpenQuickConnect("SSH");
        Assert.IsFalse(mainVm.HasCapsule);
        mainVm.Hosts.CloseQuickConnect();
        Assert.IsTrue(mainVm.HasCapsule);

        mainVm.Ai.SelectContextHost(hostB);
        mainVm.SelectTab(2);
        Assert.IsFalse(mainVm.HasCapsule);
        Assert.IsTrue(mainVm.Ai.IsContextBound);
        Assert.AreEqual("NodeB", mainVm.Ai.ContextName);

        await mainVm.Ai.ReturnToContextSessionAsync();
        Assert.IsTrue(mainVm.IsWorkspaceOpen);
        Assert.AreSame(workspaceB, mainVm.CurrentWorkspace);
    }

    [TestMethod]
    public void SettingsVersionMatchesMobileProjectFileVersion()
    {
        using var temp = new TemporaryPlatformScope();
        var preferences = new MobilePreferencesService();
        var settingsVm = new SettingsViewModel(preferences, temp.Platform);

        var csprojPath = Path.GetFullPath(
            Path.Combine(
                AppContext.BaseDirectory,
                "..",
                "..",
                "..",
                "..",
                "..",
                "src",
                "Remote.Mobile",
                "Remote.Mobile.csproj"));
        var expectedVersion = XDocument.Load(csprojPath)
            .Descendants("Version")
            .Select(static element => element.Value.Trim())
            .First(static value => !string.IsNullOrEmpty(value));

        Assert.AreEqual(expectedVersion, settingsVm.Version);
        Assert.AreEqual($"Remote {expectedVersion}", settingsVm.VersionText);
    }

    [TestMethod]
    public async Task MobileServiceGraphValidatesOnBuildAndResolvesMainViewModel()
    {
        using var temp = new TemporaryPlatformScope();
        MobileHost.Configure(temp.Platform);

        await using var provider = App.BuildServiceProvider(temp.Platform, validateOnBuild: true);
        var mainVm = provider.GetRequiredService<MainViewModel>();

        Assert.IsNotNull(mainVm);
        Assert.IsNotNull(mainVm.Ai);
    }

    [TestMethod]
    public async Task AiModelConfigFetchesModelsFromBaseUrlAndApiTokenForDropdown()
    {
        using var temp = new TemporaryPlatformScope();
        MobileHost.Configure(temp.Platform);
        Uri? requestedUri = null;
        string? authorizationHeader = null;
        using var handler = new StubHttpMessageHandler(request =>
        {
            requestedUri = request.RequestUri;
            authorizationHeader = request.Headers.Authorization?.ToString();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"data":[{"id":"gpt-4.1"},{"id":"gpt-4o-mini"}]}""",
                    Encoding.UTF8,
                    "application/json"),
            };
        });

        var services = new ServiceCollection();
        services.AddSingleton<IMobilePlatform>(temp.Platform);
        services.AddRemoteServices(temp.Platform.DatabasePath, temp.Platform.CreateSecretStore());
        services.AddSingleton(_ => new AiModelCatalogClient(handler));
        services.AddSingleton<MobilePreferencesService>();
        services.AddSingleton<MobileSessionManager>();
        services.AddSingleton<MobileRdpLauncher>();
        services.AddSingleton<MainViewModel>();
        await using var provider = services.BuildServiceProvider();

        var aiVm = provider.GetRequiredService<MainViewModel>().Ai;
        var settingsService = provider.GetRequiredService<AiSettingsService>();
        await aiVm.LoadAsync();

        aiVm.OpenConfig();
        aiVm.ConfigBaseAddress = "https://api.example.com";
        aiVm.ConfigApiKey = "sk-mobile-test-token";
        aiVm.ConfigModel = "manual-not-in-list";

        await aiVm.SaveConfigAsync();
        Assert.IsTrue(aiVm.IsConfigOpen);
        Assert.AreEqual("请先获取并选择模型", aiVm.ConfigError);

        await aiVm.FetchModelsAsync();
        Assert.AreEqual(new Uri("https://api.example.com/v1/models"), requestedUri);
        Assert.AreEqual("Bearer sk-mobile-test-token", authorizationHeader);
        CollectionAssert.AreEqual(
            new[] { "gpt-4.1", "gpt-4o-mini" },
            aiVm.AvailableModels.ToArray());
        Assert.IsNull(aiVm.ConfigModel);

        await aiVm.SaveConfigAsync();
        Assert.IsTrue(aiVm.IsConfigOpen);
        Assert.AreEqual("请选择模型", aiVm.ConfigError);

        aiVm.ConfigModel = "gpt-4o-mini";
        await aiVm.SaveConfigAsync();
        Assert.IsFalse(aiVm.IsConfigOpen);

        var saved = await settingsService.LoadAsync();
        Assert.AreEqual("https://api.example.com/v1", saved.BaseAddress);
        Assert.AreEqual("gpt-4o-mini", saved.Model);

        aiVm.OpenConfig();
        Assert.AreEqual("gpt-4o-mini", aiVm.ConfigModelPlaceholder);
        authorizationHeader = null;
        await aiVm.FetchModelsAsync();
        Assert.AreEqual("Bearer sk-mobile-test-token", authorizationHeader);
        Assert.AreEqual("gpt-4o-mini", aiVm.ConfigModel);

        aiVm.ConfigBaseAddress = "https://api.other.example.com";
        Assert.AreEqual(0, aiVm.AvailableModels.Count);
        Assert.AreEqual("请先获取模型", aiVm.ConfigModelPlaceholder);
    }

    private sealed class TemporaryPlatformScope : IDisposable
    {
        private readonly string _directory = Path.Combine(
            Path.GetTempPath(),
            "remote-mobile-tests-" + Guid.NewGuid().ToString("N"));

        public TemporaryPlatformScope()
        {
            Directory.CreateDirectory(_directory);
            Platform = new StubMobilePlatform(_directory);
        }

        public StubMobilePlatform Platform { get; }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_directory))
                {
                    Directory.Delete(_directory, recursive: true);
                }
            }
            catch (IOException)
            {
            }
        }
    }

    private sealed class StubMobilePlatform(string directory) : IMobilePlatform
    {
        public List<MobileOrientation> Orientations { get; } = [];

        public int ShowSoftInputCount { get; private set; }

        public int HideSoftInputCount { get; private set; }

        public string AppDataDirectory => directory;

        public string DatabasePath => Path.Combine(directory, "remote.db");

        public ISecretStore CreateSecretStore() => new StubSecretStore();

        public MobileViewport GetDisplayPixels() => new(2400, 1080);

        public ValueTask SetOrientationAsync(
            MobileOrientation orientation,
            CancellationToken cancellationToken = default)
        {
            Orientations.Add(orientation);
            return ValueTask.CompletedTask;
        }

        public ValueTask SetKeepAwakeAsync(
            bool enabled,
            CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask<string?> GetClipboardTextAsync(
            CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>(null);

        public ValueTask SetClipboardTextAsync(
            string text,
            CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public void ShowSoftInput() => ShowSoftInputCount++;

        public void HideSoftInput() => HideSoftInputCount++;

        public void PerformHaptic()
        {
        }
    }

    private sealed class StubSecretStore : ISecretStore
    {
        private readonly Dictionary<SecretReference, byte[]> _secrets = [];

        public ValueTask<SecretMaterial?> ResolveAsync(
            SecretReference reference,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult(
                _secrets.TryGetValue(reference, out var bytes)
                    ? SecretMaterial.FromUtf8Bytes(bytes)
                    : null);

        public ValueTask<bool> ExistsAsync(
            SecretReference reference,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult(_secrets.ContainsKey(reference));

        public ValueTask SaveAsync(
            SecretReference reference,
            SecretMaterial value,
            CancellationToken cancellationToken)
        {
            _secrets[reference] = value.CopyBytes();
            return ValueTask.CompletedTask;
        }

        public ValueTask DeleteAsync(
            SecretReference reference,
            CancellationToken cancellationToken)
        {
            _secrets.Remove(reference);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
