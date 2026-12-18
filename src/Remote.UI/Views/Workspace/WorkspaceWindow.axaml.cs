using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Remote.UI.Models.Launcher;
using Remote.UI.Models.Settings;
using Remote.UI.Models.Sessions;
using Remote.UI.Platform;
using Remote.UI.Styles;
using Remote.UI.ViewModels.Sessions;
using Remote.UI.ViewModels.Settings;
using Remote.UI.ViewModels.Workspace;
using Remote.UI.Views.Ai;
using Remote.UI.Views.EventLogs;
using Remote.UI.Views.Hosts;
using Remote.UI.Views.Launcher;
using Remote.UI.Views.Settings;
using Remote.UI.Views.Sftp;
using Remote.UI.Views.Sessions;
using TKCode.Arc;
using TKCode.Arc.DesignTokens;
using Arc = TKCode.Arc;

namespace Remote.UI.Views.Workspace;

public partial class WorkspaceWindow : TKCode.Arc.ArcWindow
{
    private readonly WorkspaceViewModel _viewModel;
    private readonly IKeyboardGrab _keyboardGrab;
    private readonly ILauncherHotkeyService? _launcherHotkey;
    private readonly ICloseBehaviorStore? _closeBehaviorStore;
    private readonly List<(Window Window, Window Owner)> _hiddenTrayChildren = [];
    private RdpViewportView? _rdpViewport;
    private QuickLauncherWindow? _quickLauncher;
    private DockerWindow? _dockerWindow;
    private TrayIconService? _trayIconService;
    private bool _closeAuthorized;
    private bool _closeInProgress;
    private bool _closePromptOpen;
    private bool _exitRequested;
    private bool _disposeFailed;
    private bool _aiSettingsDialogEditing;
    private AiSettingsViewModel? _aiSettingsDialogSource;
    private readonly DispatcherTimer _rdpFullscreenToolbarHideTimer = new()
    {
        Interval = TimeSpan.FromMilliseconds(650),
    };
    private RdpSessionTabViewModel? _rdpFullscreenSession;
    private WindowState _rdpFullscreenRestoreState = WindowState.Normal;
    private bool _focusRdpViewportAfterRestore;
    private bool _rdpFullscreenRestoreActivated;
    private bool _keyboardGrabEngaged;
    private bool _keyboardCaptureFailureReported;
    private bool _keyboardReleaseFailureReported;
    private string? _keyboardGrabAttachError;
    private bool _focusRdpViewportAfterKeysMenu;
    private RdpShortcut _pendingShortcut;
    private RdpSessionTabViewModel? _pendingSecureAttentionSession;
    private long _pendingSecureAttentionGeneration;

    public WorkspaceWindow(WorkspaceViewModel viewModel)
        : this(
            viewModel,
            KeyboardGrab.CreateDefault(),
            launcherHotkey: null,
            closeBehaviorStore: null)
    {
    }

    public WorkspaceWindow(
        WorkspaceViewModel viewModel,
        ILauncherHotkeyService launcherHotkey)
        : this(
            viewModel,
            KeyboardGrab.CreateDefault(),
            launcherHotkey,
            closeBehaviorStore: null)
    {
    }

    public WorkspaceWindow(
        WorkspaceViewModel viewModel,
        ILauncherHotkeyService launcherHotkey,
        ICloseBehaviorStore closeBehaviorStore)
        : this(
            viewModel,
            KeyboardGrab.CreateDefault(),
            launcherHotkey,
            closeBehaviorStore)
    {
    }

    internal WorkspaceWindow(
        WorkspaceViewModel viewModel,
        IKeyboardGrab keyboardGrab)
        : this(
            viewModel,
            keyboardGrab,
            launcherHotkey: null,
            closeBehaviorStore: null)
    {
    }

    internal WorkspaceWindow(
        WorkspaceViewModel viewModel,
        IKeyboardGrab keyboardGrab,
        ILauncherHotkeyService? launcherHotkey,
        ICloseBehaviorStore? closeBehaviorStore = null)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ArgumentNullException.ThrowIfNull(keyboardGrab);
        InitializeComponent();
        Icon = TrayIconService.LoadWindowIcon();
        _viewModel = viewModel;
        _keyboardGrab = keyboardGrab;
        _launcherHotkey = launcherHotkey;
        _closeBehaviorStore = closeBehaviorStore;
        DataContext = viewModel;
        LoadVisiblePages();
        ClosingBehavior = WindowClosingBehavior.OwnerWindowOnly;
        Palette.AttachWindow(this, workspace: true);
        _rdpViewport = RdpSessionHost.ViewportControl;
        _keyboardGrab.Interceptor = OnKeyboardCaptureKey;
        _keyboardGrab.Faulted += OnKeyboardGrabFaulted;
        _rdpViewport.KeyboardCaptureContextChanged +=
            OnRdpKeyboardCaptureContextChanged;
        _viewModel.QuickLauncherRequested += OnQuickLauncherRequested;
        SessionTabs.SetValue(ListBox.SelectionModeProperty, SelectionMode.Single);
        SessionTabs.Resources[ArcDesignTokens.Key(ArcDesignTokenKind.SurfaceMuted)] = Avalonia.Media.Brushes.Transparent;
        SessionTabs.Resources[ArcDesignTokens.Key(ArcDesignTokenKind.ControlSizeSM)] = 26d;
        SessionTabs.Resources[TabsTokens.Key(TabsTokenKind.CardBaselineThickness)] = 0d;
        WorkspaceTitleBar.Resources[TitleBarTokens.Key(TitleBarTokenKind.TitleFontSize)] = 13d;
        SessionTabs.TabCloseRequested += OnTabCloseRequested;
        AddHandler(KeyDownEvent, OnWorkspaceKeyDown, RoutingStrategies.Tunnel);
        SizeChanged += OnTitleBarActionsSizeChanged;
        TitleBarActions.SizeChanged += OnTitleBarActionsSizeChanged;
        HostSidebarToggle.PropertyChanged += OnSidebarToggleChanged;
        SessionTransfersButton.Click += (_, _) =>
            ToggleTransfers(SessionTransfersButton);
        SftpTransfersButton.Click += (_, _) =>
            ToggleTransfers(SftpTransfersButton);
        TransfersPopover.Opened += OnTransfersPopoverOpened;
        _viewModel.TransferTaskAdded += OnTransferTaskAdded;
        _viewModel.AiSettingsRequested += OnWorkspaceAiSettingsRequested;
        _viewModel.PropertyChanged += OnWorkspacePropertyChanged;
        PropertyChanged += OnWindowPropertyChanged;
        Opened += OnWindowOpened;
        Activated += OnWindowActivated;
        Deactivated += OnWindowDeactivated;
        _rdpFullscreenToolbarHideTimer.Tick += OnRdpFullscreenToolbarHideTick;
        RdpFullscreenRevealZone.PointerEntered += OnRdpFullscreenRevealPointerEntered;
        RdpFullscreenRevealZone.PointerExited += OnRdpFullscreenRevealPointerExited;
        RdpFullscreenToolbar.PointerEntered += OnRdpFullscreenToolbarPointerEntered;
        RdpFullscreenToolbar.PointerExited += OnRdpFullscreenToolbarPointerExited;
        RdpFullscreenToolbar.GotFocus += OnRdpFullscreenToolbarGotFocus;
        RdpFullscreenToolbar.LostFocus += OnRdpFullscreenToolbarLostFocus;
        RdpFullscreenMenu.Opened += OnRdpFullscreenMenuOpened;
        RdpFullscreenMenu.Closed += OnRdpFullscreenMenuClosed;
        RdpKeysMenu.Opened += OnRdpKeysMenuOpened;
        RdpKeysMenu.Closed += OnRdpKeysMenuClosed;
        Closing += OnClosing;
        Closed += OnClosed;
        SizeTitleTabs();
    }

    internal QuickLauncherWindow? LauncherWindow => _quickLauncher;

    internal RdpViewportView? RdpViewport => _rdpViewport;

    internal DockerWindow? ActiveDockerWindow => _dockerWindow;

    internal Func<Task<bool>>? ApplicationServicesDisposer { get; set; }

    internal void AttachTrayIconService(
        TrayIconService trayIconService)
    {
        _trayIconService = trayIconService
            ?? throw new ArgumentNullException(nameof(trayIconService));
    }

    internal async Task OpenDockerWindowAsync()
    {
        if (_closeAuthorized || _closeInProgress || _disposeFailed)
        {
            return;
        }

        var session = _viewModel.SelectedSession;
        if (session is null || !session.CanOpenDocker)
        {
            CloseDockerWindow();
            return;
        }

        if (_dockerWindow is { } open)
        {
            if (!ReferenceEquals(open.ViewModel, session.Docker))
            {
                CloseDockerWindow();
            }
            else
            {
                if (open.WindowState == WindowState.Minimized)
                {
                    open.WindowState = WindowState.Normal;
                }

                open.Activate();
                return;
            }
        }

        var docker = new DockerWindow(session.Docker)
        {
            Width = Math.Min(1160, ClientSize.Width - 64),
            Height = Math.Min(720, ClientSize.Height - 84),
        };
        _dockerWindow = docker;
        UpdateToolScrim();
        docker.Closed += OnDockerWindowClosed;
        docker.Show(this);
        docker.Activate();
        await docker.LoadAsync();
    }

    private async void OnThemeClick(object? sender, RoutedEventArgs args)
    {
        if (_viewModel.Appearance is not { IsSaving: false } appearance)
        {
            return;
        }

        appearance.ToggleTheme();
        if (!_viewModel.IsSettingsVisible)
        {
            await appearance.SaveCommand.ExecuteAsync(null);
            if (appearance.HasError)
            {
                _viewModel.CloseError = appearance.ErrorMessage;
            }
        }
    }

    private void OnToolScrimPressed(object? sender, PointerPressedEventArgs args)
    {
        if (_quickLauncher is not null)
        {
            CloseQuickLauncher();
        }
        else
        {
            if (_dockerWindow is { IsDeleteConfirmationOpen: false } docker)
            {
                docker.Close();
            }
        }
    }

    private void UpdateToolScrim() => ToolScrim.IsVisible = _quickLauncher is not null || _dockerWindow is not null;

    private async void OnDockerClick(
        object? sender,
        RoutedEventArgs e)
    {
        await OpenDockerWindowAsync();
    }

    private void OnDockerWindowClosed(object? sender, EventArgs e)
    {
        if (sender is not DockerWindow docker)
        {
            return;
        }

        docker.Closed -= OnDockerWindowClosed;
        if (ReferenceEquals(_dockerWindow, docker))
        {
            _dockerWindow = null;
            UpdateToolScrim();
        }
    }

    private void CloseDockerWindow()
    {
        var docker = _dockerWindow;
        if (docker is null)
        {
            return;
        }

        _dockerWindow = null;
        UpdateToolScrim();
        docker.Closed -= OnDockerWindowClosed;
        docker.Close();
    }

    private void OnSidebarToggleChanged(object? sender, AvaloniaPropertyChangedEventArgs change)
    {
        if (change.Property == MarginProperty || change.Property == IsVisibleProperty)
        {
            SizeTitleTabs();
        }
    }

    private void OnTitleBarActionsSizeChanged(
        object? sender,
        SizeChangedEventArgs e)
    {
        SizeTitleTabs();
    }

    private void SizeTitleTabs()
    {
        TitleBarActions.Measure(Size.Infinity);
        HostSidebarToggle.Measure(Size.Infinity);
        var windowWidth = Bounds.Width > 0 ? Bounds.Width : Width;
        AssistantDock.Width = windowWidth <= 1280 ? 276 : 304;
        SessionTabs.MaxWidth = Math.Max(
            100,
            windowWidth - 216 - HostSidebarToggle.DesiredSize.Width - TitleBarActions.DesiredSize.Width);
    }

    private void OnWindowOpened(object? sender, EventArgs e)
    {
        LoadVisiblePages();
        var handle = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (!_keyboardGrab.TryAttach(handle, out var error))
        {
            _keyboardGrabAttachError = error;
        }
        else
        {
            _keyboardGrabAttachError = null;
        }

        RefreshRdpKeyboardCapture();
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        SuspendRdpKeyboardCapture();
    }

    private void OnKeyboardGrabFaulted(
        object? sender,
        KeyboardGrabFailureEventArgs e)
    {
        Dispatcher.UIThread.Post(
            () =>
            {
                if (_closeAuthorized || _closeInProgress)
                {
                    return;
                }

                SuspendRdpKeyboardCapture();
                if (_keyboardCaptureFailureReported)
                {
                    return;
                }

                ReportKeyboardCaptureFailure(
                    "RdpKeyboardCaptureFailed",
                    e.Message);
                _keyboardCaptureFailureReported = true;
            },
            DispatcherPriority.Input);
    }

    private void OnRdpKeyboardCaptureContextChanged(
        object? sender,
        EventArgs e)
    {
        RefreshRdpKeyboardCapture();
    }

    private void RefreshRdpKeyboardCapture()
    {
        var session = _viewModel.SelectedRdpSession;
        var viewport = _rdpViewport;
        var shouldCapture =
            _keyboardGrab.IsSupported &&
            session is not null &&
            viewport is not null &&
            session.IsKeyboardCaptureEnabled &&
            session.CanToggleKeyboardCapture &&
            _viewModel.IsRdpSessionVisible &&
            viewport.IsFocused &&
            IsActive &&
            WindowState != WindowState.Minimized &&
            !(AssistantDock.IsVisible && AssistantDock.IsHitTestVisible) &&
            !RdpKeysMenu.IsOpen &&
            !RdpFullscreenMenu.IsOpen;
        if (!shouldCapture)
        {
            SuspendRdpKeyboardCapture();
            return;
        }

        if (_keyboardGrabAttachError is not null)
        {
            viewport.SetKeyboardCaptureActive(false);
            if (!_keyboardCaptureFailureReported)
            {
                ReportKeyboardCaptureFailure(
                    "RdpKeyboardCaptureFailed",
                    _keyboardGrabAttachError);
                _keyboardCaptureFailureReported = true;
            }

            return;
        }

        viewport.SetKeyboardCaptureActive(true);
        if (!_keyboardGrab.TrySetEngaged(true, out var error))
        {
            viewport.SetKeyboardCaptureActive(false);
            _keyboardGrabEngaged = false;
            if (!_keyboardCaptureFailureReported)
            {
                ReportKeyboardCaptureFailure(
                    "RdpKeyboardCaptureFailed",
                    error);
                _keyboardCaptureFailureReported = true;
            }

            return;
        }

        _keyboardGrabEngaged = true;
        _keyboardCaptureFailureReported = false;
        _keyboardReleaseFailureReported = false;
    }

    private void SuspendRdpKeyboardCapture()
    {
        var viewport = _rdpViewport;
        if (!_keyboardGrabEngaged &&
            !_keyboardGrab.IsInstalled &&
            viewport?.IsKeyboardCaptureActive != true)
        {
            return;
        }

        viewport?.ReleaseKeyboardCaptureInput();
        viewport?.SetKeyboardCaptureActive(false);
        _keyboardGrabEngaged = false;
        if (_keyboardGrab.IsInstalled &&
            !_keyboardGrab.TrySetEngaged(false, out var error))
        {
            if (!_keyboardReleaseFailureReported)
            {
                ReportKeyboardCaptureFailure(
                    "RdpKeyboardCaptureReleaseFailed",
                    error);
                _keyboardReleaseFailureReported = true;
            }

            return;
        }

        _keyboardReleaseFailureReported = false;
        _keyboardCaptureFailureReported = false;
    }

    private bool OnKeyboardCaptureKey(
        uint virtualKey,
        ushort scanCode,
        bool extended,
        bool isUp)
    {
        if (!_keyboardGrabEngaged ||
            !IsActive ||
            _rdpViewport is not { IsFocused: true } viewport)
        {
            return false;
        }

        if (!isUp &&
            viewport.IsLauncherShortcutPressed(
                virtualKey,
                ActiveLauncherShortcut))
        {
            SuspendRdpKeyboardCapture();
            Dispatcher.UIThread.Post(
                () =>
                {
                    if (IsActive)
                    {
                        ShowQuickLauncher();
                    }
                },
                DispatcherPriority.Input);
            return true;
        }

        return viewport.HandleCapturedKey(
            virtualKey,
            scanCode,
            extended,
            isUp);
    }

    private void OnRdpKeysMenuOpened(object? sender, EventArgs e)
    {
        ClearPendingRdpMenuActions();
        CancelRdpClipboardPaste();
        SuspendRdpKeyboardCapture();
        _viewModel.SelectedRdpSession?.RefreshRdpClipboardActionState();
    }

    private void OnRdpKeysMenuClosed(object? sender, EventArgs e)
    {
        RestoreRdpViewportAfterKeysMenu();
    }

    private void OnRdpCaptureShortcutsClick(
        object? sender,
        RoutedEventArgs e)
    {
        _focusRdpViewportAfterKeysMenu = true;
        _pendingSecureAttentionSession = null;
        _pendingSecureAttentionGeneration = 0;
        ClearPendingRdpPaste();
        ClearPendingRdpClipboardAction();
        CloseRdpKeyMenus();
        RestoreRdpViewportAfterMenuIfClosed();
    }

    private void OnRdpShortcutClick(
        object? sender,
        RoutedEventArgs e)
    {
        var session = _viewModel.SelectedRdpSession;
        var generation = session?.CaptureInputGeneration() ?? 0;
        if (session is null || generation == 0)
        {
            return;
        }

        _pendingShortcut = sender is Control { Tag: string shortcut }
            ? Enum.Parse<RdpShortcut>(shortcut)
            : RdpShortcut.ControlAltDelete;
        _pendingSecureAttentionSession = session;
        _pendingSecureAttentionGeneration = generation;
        ClearPendingRdpPaste();
        ClearPendingRdpClipboardAction();
        _focusRdpViewportAfterKeysMenu = true;
        CloseRdpKeyMenus();
        RestoreRdpViewportAfterMenuIfClosed();
    }

    private void CloseRdpKeyMenus()
    {
        RdpKeysMenu.Close();
        RdpFullscreenMenu.Close();
    }

    private void RestoreRdpViewportAfterMenuIfClosed()
    {
        if (!RdpKeysMenu.IsOpen &&
            !RdpFullscreenMenu.IsOpen)
        {
            RestoreRdpViewportAfterKeysMenu();
        }
    }

    private void RestoreRdpViewportAfterKeysMenu()
    {
        if (!_focusRdpViewportAfterKeysMenu)
        {
            return;
        }

        _focusRdpViewportAfterKeysMenu = false;
        var shortcut = _pendingShortcut;
        var session = _pendingSecureAttentionSession;
        var generation = _pendingSecureAttentionGeneration;
        var pasteSession = TakePendingRdpPaste(
            out var pasteGeneration);
        var clipboardActionSession = TakePendingRdpClipboardAction(
            out var clipboardActionGeneration,
            out var clipboardAction);
        _pendingSecureAttentionSession = null;
        _pendingSecureAttentionGeneration = 0;
        Dispatcher.UIThread.Post(
            () =>
            {
                if (!IsActive)
                {
                    return;
                }

                FocusRdpViewport();
                RefreshRdpKeyboardCapture();
                if (clipboardActionSession is not null)
                {
                    if (ReferenceEquals(
                            _viewModel.SelectedRdpSession,
                            clipboardActionSession) &&
                        clipboardActionGeneration != 0 &&
                        clipboardActionSession.CaptureInputGeneration() ==
                            clipboardActionGeneration)
                    {
                        _ = RunRdpClipboardActionAsync(
                            clipboardActionSession,
                            clipboardActionGeneration,
                            clipboardAction);
                    }

                    return;
                }

                if (pasteSession is not null)
                {
                    if (ReferenceEquals(
                            _viewModel.SelectedRdpSession,
                            pasteSession) &&
                        pasteGeneration != 0 &&
                        pasteSession.CaptureInputGeneration() ==
                            pasteGeneration)
                    {
                        _ = _rdpViewport?.StartClipboardPasteAsync(
                            pasteSession);
                    }

                    return;
                }

                if (session is null ||
                    generation == 0 ||
                    !ReferenceEquals(
                        _viewModel.SelectedRdpSession,
                        session) ||
                    session.CaptureInputGeneration() != generation)
                {
                    return;
                }

                if (!session.TrySendShortcut(generation, shortcut))
                {
                    session.Notice = Remote.UI.Resources.Strings.Get(
                        shortcut == RdpShortcut.ControlAltDelete ? "RdpSecureAttentionFailed" : "RdpShortcutFailed");
                }
            },
            DispatcherPriority.Loaded);
    }

    private void ReportKeyboardCaptureFailure(
        string resourceKey,
        string? error)
    {
        var session = _viewModel.SelectedRdpSession;
        if (session is null)
        {
            return;
        }

        session.Notice = string.IsNullOrWhiteSpace(error)
            ? Remote.UI.Resources.Strings.Get(resourceKey)
            : Remote.UI.Resources.Strings.Format(resourceKey, error);
    }

    private void OnRdpFullscreenClick(
        object? sender,
        RoutedEventArgs e)
    {
        if (_rdpFullscreenSession is not null ||
            _closeAuthorized ||
            _closeInProgress ||
            _disposeFailed)
        {
            return;
        }

        var session = _viewModel.SelectedRdpSession;
        if (session is null || !session.IsConnected)
        {
            return;
        }

        SuspendRdpKeyboardCapture();
        _rdpFullscreenSession = session;
        _rdpFullscreenRestoreState =
            WindowState == WindowState.Maximized
                ? WindowState.Maximized
                : WindowState.Normal;
        RdpFullscreenHost.Text = session.TabTitle;
        RdpFullscreenEndpoint.Text = session.Endpoint;

        WorkspaceTitleBar.IsVisible = false;
        RdpSessionHost.SetFullscreen(true);
        WorkspaceRoot.ColumnDefinitions[0].MaxWidth = 0;
        WorkspaceRoot.ColumnDefinitions[2].Width = new GridLength(0);
        WorkspaceContent.RowDefinitions[0].Height = new GridLength(0);
        AssistantDock.IsHitTestVisible = false;
        RdpFullscreenOverlay.IsVisible = true;
        WindowState = WindowState.FullScreen;
        ShowRdpFullscreenToolbar();
        ScheduleRdpFullscreenToolbarHide();
        Dispatcher.UIThread.Post(FocusRdpViewport, DispatcherPriority.Loaded);
    }

    private void ExitRdpFullscreen()
    {
        SuspendRdpKeyboardCapture();
        _focusRdpViewportAfterRestore = false;
        _rdpFullscreenRestoreActivated = false;
        if (_rdpFullscreenSession is null)
        {
            return;
        }

        _rdpFullscreenSession = null;
        _rdpFullscreenToolbarHideTimer.Stop();
        RdpFullscreenMenu.Close();
        HideRdpFullscreenToolbar(force: true);
        RdpFullscreenOverlay.IsVisible = false;
        WorkspaceTitleBar.IsVisible = true;
        RdpSessionHost.SetFullscreen(false);
        WorkspaceRoot.ColumnDefinitions[0].MaxWidth = double.PositiveInfinity;
        WorkspaceRoot.ColumnDefinitions[2].Width = GridLength.Auto;
        WorkspaceContent.RowDefinitions[0].Height = GridLength.Auto;
        AssistantDock.IsHitTestVisible = true;
        if (WindowState != WindowState.Minimized)
        {
            WindowState = _rdpFullscreenRestoreState;
        }

        _rdpFullscreenRestoreState = WindowState.Normal;
        SizeTitleTabs();
        Dispatcher.UIThread.Post(FocusRdpViewport, DispatcherPriority.Loaded);
    }

    private void OnRdpFullscreenExitClick(
        object? sender,
        RoutedEventArgs e)
    {
        ExitRdpFullscreen();
    }

    private void OnRdpFullscreenMinimizeClick(
        object? sender,
        RoutedEventArgs e)
    {
        if (_rdpFullscreenSession is null)
        {
            return;
        }

        SuspendRdpKeyboardCapture();
        _focusRdpViewportAfterRestore = true;
        _rdpFullscreenRestoreActivated = false;
        HideRdpFullscreenToolbar(force: true);
        WindowState = WindowState.Minimized;
    }

    private async void OnRdpFullscreenCloseClick(
        object? sender,
        RoutedEventArgs e)
    {
        var session = _rdpFullscreenSession;
        if (session is null)
        {
            return;
        }

        ExitRdpFullscreen();
        await CloseSessionObservedAsync(session);
    }

    private void OnRdpFullscreenRevealPointerEntered(
        object? sender,
        PointerEventArgs e)
    {
        ShowRdpFullscreenToolbar();
    }

    private void OnRdpFullscreenRevealPointerExited(
        object? sender,
        PointerEventArgs e)
    {
        ScheduleRdpFullscreenToolbarHide();
    }

    private void OnRdpFullscreenToolbarPointerEntered(
        object? sender,
        PointerEventArgs e)
    {
        ShowRdpFullscreenToolbar();
    }

    private void OnRdpFullscreenToolbarPointerExited(
        object? sender,
        PointerEventArgs e)
    {
        ScheduleRdpFullscreenToolbarHide();
    }

    private void OnRdpFullscreenToolbarGotFocus(
        object? sender,
        FocusChangedEventArgs e)
    {
        ShowRdpFullscreenToolbar();
    }

    private void OnRdpFullscreenToolbarLostFocus(
        object? sender,
        RoutedEventArgs e)
    {
        ScheduleRdpFullscreenToolbarHide();
    }

    private void OnRdpFullscreenMenuOpened(object? sender, EventArgs e)
    {
        ClearPendingRdpMenuActions();
        CancelRdpClipboardPaste();
        SuspendRdpKeyboardCapture();
        _viewModel.SelectedRdpSession?.RefreshRdpClipboardActionState();
        ShowRdpFullscreenToolbar();
    }

    private void OnRdpFullscreenMenuClosed(object? sender, EventArgs e)
    {
        RestoreRdpViewportAfterKeysMenu();
        ScheduleRdpFullscreenToolbarHide();
    }

    private void OnRdpFullscreenToolbarHideTick(object? sender, EventArgs e)
    {
        HideRdpFullscreenToolbar();
    }

    private void ShowRdpFullscreenToolbar()
    {
        if (_rdpFullscreenSession is null)
        {
            return;
        }

        _rdpFullscreenToolbarHideTimer.Stop();
        RdpFullscreenToolbar.Opacity = 1;
        RdpFullscreenToolbar.IsHitTestVisible = true;
    }

    private void ScheduleRdpFullscreenToolbarHide()
    {
        if (_rdpFullscreenSession is null ||
            RdpFullscreenToolbar.IsPointerOver ||
            RdpFullscreenToolbar.IsKeyboardFocusWithin ||
            RdpFullscreenMenu.IsOpen)
        {
            return;
        }

        _rdpFullscreenToolbarHideTimer.Start();
    }

    private void HideRdpFullscreenToolbar(bool force = false)
    {
        _rdpFullscreenToolbarHideTimer.Stop();
        if (!force &&
            (RdpFullscreenToolbar.IsPointerOver ||
             RdpFullscreenToolbar.IsKeyboardFocusWithin ||
             RdpFullscreenMenu.IsOpen))
        {
            return;
        }

        RdpFullscreenToolbar.Opacity = 0;
        RdpFullscreenToolbar.IsHitTestVisible = false;
    }

    private void FocusRdpViewport()
    {
        this.GetVisualDescendants()
            .OfType<RdpViewportView>()
            .FirstOrDefault(view => view.IsEffectivelyVisible)
            ?.Focus();
    }

    private void OnWindowActivated(object? sender, EventArgs e)
    {
        if (_focusRdpViewportAfterRestore)
        {
            _rdpFullscreenRestoreActivated = true;
            ScheduleRdpViewportFocusAfterRestore();
        }

        RefreshRdpKeyboardCapture();
    }

    private void ScheduleRdpViewportFocusAfterRestore()
    {
        var session = _rdpFullscreenSession;
        if (!_focusRdpViewportAfterRestore ||
            !_rdpFullscreenRestoreActivated)
        {
            return;
        }

        if (session is null ||
            !ReferenceEquals(session, _viewModel.SelectedRdpSession) ||
            !_viewModel.IsRdpSessionVisible ||
            (AssistantDock.IsVisible && AssistantDock.IsHitTestVisible))
        {
            _focusRdpViewportAfterRestore = false;
            _rdpFullscreenRestoreActivated = false;
            return;
        }

        if (!IsActive || WindowState != WindowState.FullScreen)
        {
            return;
        }

        _focusRdpViewportAfterRestore = false;
        _rdpFullscreenRestoreActivated = false;
        Dispatcher.UIThread.Post(
            () =>
            {
                if (IsActive &&
                    WindowState == WindowState.FullScreen &&
                    ReferenceEquals(_rdpFullscreenSession, session) &&
                    ReferenceEquals(_viewModel.SelectedRdpSession, session) &&
                    _viewModel.IsRdpSessionVisible &&
                    !(AssistantDock.IsVisible && AssistantDock.IsHitTestVisible))
                {
                    FocusRdpViewport();
                }
            },
            DispatcherPriority.Loaded);
    }

    private void OnNavButtonGotFocus(
        object? sender,
        FocusChangedEventArgs e)
    {
        if (sender is Control control)
        {
            ToolTip.SetIsOpen(control, true);
        }
    }

    private void OnNavButtonLostFocus(
        object? sender,
        RoutedEventArgs e)
    {
        if (sender is Control control)
        {
            ToolTip.SetIsOpen(control, false);
        }
    }

    private void ToggleTransfers(Control anchor)
    {
        if (!_viewModel.CanOpenTransfers)
        {
            return;
        }

        if (TransfersPopover.IsOpen)
        {
            TransfersPopover.Close();
            return;
        }

        TransfersPopover.ShowAt(anchor);
    }

    private void OnTransfersPopoverOpened(object? sender, EventArgs e)
    {
        if (TransfersPopover.Surface is { } surface)
        {
            surface.MaxWidth = 332;
            surface.MinWidth = 320;
        }
    }

    private void OnTransferTaskAdded(object? sender, EventArgs e)
    {
        var anchor = _viewModel.IsSftpVisible
            ? SftpTransfersButton
            : SessionTransfersButton;
        if (anchor.IsVisible &&
            _viewModel.CanOpenTransfers &&
            !TransfersPopover.IsOpen)
        {
            TransfersPopover.ShowAt(anchor);
        }
    }

    private void LoadVisiblePages()
    {
        if (!IsVisible || WindowState == WindowState.Minimized)
        {
            return;
        }

        if (_viewModel.IsToolsVisible)
        {
            ToolsHost.Child ??= new WorkspaceToolsView();
        }
        else
        {
            ToolsHost.Child = null;
        }

        if (_viewModel.IsSftpVisible)
        {
            SftpHost.Child ??= new SftpBrowserView { DataContext = _viewModel.SftpBrowser };
        }

        if (_viewModel.IsLogsVisible)
        {
            LogsHost.Child ??= new EventLogView { DataContext = _viewModel.EventLog };
        }

        if (_viewModel.IsSettingsVisible)
        {
            SettingsHost.Child ??= new SettingsView { Name = "SettingsPage", DataContext = _viewModel.Appearance };
        }

        if (_viewModel.IsAssistantOpen && AssistantDock.Child is null)
        {
            var panel = new AiAssistantView { Name = "AssistantPanel", DataContext = _viewModel.Assistant };
            AssistantDock.Child = panel;
        }

        if (_viewModel.IsTerminalSessionVisible)
        {
            TerminalSessionHost.Child ??= new TerminalSessionView();
        }
        else
        {
            TerminalSessionHost.Child = null;
        }

        if (_viewModel.IsVncSessionVisible)
        {
            VncSessionHost.Child ??= new VncSessionView();
        }
        else
        {
            VncSessionHost.Child = null;
        }
    }

    private HostLibraryView? HostLibraryView =>
        WorkspaceContent.GetVisualDescendants()
            .OfType<HostLibraryView>()
            .FirstOrDefault();

    private void ReleaseHiddenPageViews()
    {
        HostLibraryView?.ReleaseVisualCaches();
        foreach (var session in _viewModel.Tabs.OfType<RdpSessionTabViewModel>())
        {
            session.ReleaseCachedFrameBitmap();
        }

        TerminalSessionHost.Child = null;
        VncSessionHost.Child = null;

        if (SftpHost.Child is SftpBrowserView browser)
        {
            browser.DetachForMemoryPressure();
            SftpHost.Child = null;
        }

        if (SettingsHost.Child is not null)
        {
            SettingsHost.Child = null;
        }

        if (LogsHost.Child is EventLogView logs)
        {
            logs.Dispose();
            LogsHost.Child = null;
        }

        AssistantDock.Child = null;
    }

    private void OnWorkspacePropertyChanged(
        object? sender,
        PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(WorkspaceViewModel.IsToolsVisible) or
            nameof(WorkspaceViewModel.IsSftpVisible) or
            nameof(WorkspaceViewModel.IsTerminalSessionVisible) or
            nameof(WorkspaceViewModel.IsVncSessionVisible) or
            nameof(WorkspaceViewModel.IsLogsVisible) or
            nameof(WorkspaceViewModel.IsSettingsVisible) or
            nameof(WorkspaceViewModel.IsAssistantOpen))
        {
            LoadVisiblePages();
        }

        if (_rdpFullscreenSession is not null &&
            (e.PropertyName == nameof(WorkspaceViewModel.SelectedTab) ||
             e.PropertyName == nameof(WorkspaceViewModel.IsRdpSessionVisible)) &&
            !ReferenceEquals(_rdpFullscreenSession, _viewModel.SelectedRdpSession))
        {
            ExitRdpFullscreen();
        }

        if (e.PropertyName is
                nameof(WorkspaceViewModel.SelectedTab) or
                nameof(WorkspaceViewModel.SelectedSession) or
                nameof(WorkspaceViewModel.IsRdpSessionVisible) or
                nameof(WorkspaceViewModel.IsAssistantOpen))
        {
            ClearPendingRdpMenuActions();
            SuspendRdpKeyboardCapture();
        }

        if (e.PropertyName == nameof(WorkspaceViewModel.SelectedTab) &&
            _viewModel.SelectedRdpSession is { } session)
        {
            Dispatcher.UIThread.Post(
                () =>
                {
                    if (ReferenceEquals(_viewModel.SelectedRdpSession, session) &&
                        _viewModel.IsRdpSessionVisible &&
                        !_viewModel.IsAssistantOpen &&
                        !session.Interaction.HasOpenDialog)
                    {
                        FocusRdpViewport();
                        // RDP tabs share the viewport and may keep its focus when switching.
                        RefreshRdpKeyboardCapture();
                    }
                },
                DispatcherPriority.Loaded);
        }

        if (_dockerWindow is not null &&
            (e.PropertyName == nameof(WorkspaceViewModel.SelectedSession) ||
             (e.PropertyName == nameof(WorkspaceViewModel.IsSessionVisible) &&
              !_viewModel.IsSessionVisible)))
        {
            CloseDockerWindow();
        }

        if (e.PropertyName == nameof(WorkspaceViewModel.AreTitleActionsVisible) &&
            !_viewModel.AreTitleActionsVisible &&
            TransfersPopover.IsOpen)
        {
            TransfersPopover.Close();
        }

        if (e.PropertyName == nameof(WorkspaceViewModel.IsAssistantOpen) &&
            _viewModel.IsAssistantOpen &&
            IsVisible && WindowState != WindowState.Minimized)
        {
            Dispatcher.UIThread.Post(
                () => (AssistantDock.Child as AiAssistantView)?.FocusComposer(),
                DispatcherPriority.Loaded);
        }
    }

    private void OnWindowPropertyChanged(
        object? sender,
        AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != WindowStateProperty)
        {
            return;
        }

        if (WindowState == WindowState.Minimized)
        {
            SuspendRdpKeyboardCapture();
            ReleaseHiddenPageViews();
            return;
        }

        HostLibraryView?.RestoreVisualCaches();
        LoadVisiblePages();

        if (_rdpFullscreenSession is null ||
            WindowState is not (WindowState.Normal or WindowState.Maximized))
        {
            return;
        }

        Dispatcher.UIThread.Post(
            () =>
            {
                if (_rdpFullscreenSession is not null &&
                    WindowState is WindowState.Normal or WindowState.Maximized)
                {
                    WindowState = WindowState.FullScreen;
                    ScheduleRdpViewportFocusAfterRestore();
                }
            },
            DispatcherPriority.Input);
    }

    private void OnWorkspaceAiSettingsRequested(object? sender, EventArgs e)
    {
        ShowAiSettings();
    }

    private void ShowAiSettings()
    {
        if (_viewModel.Appearance is null)
        {
            return;
        }

        var content = (SettingsView)(AiSettingsHost.Child ??= new SettingsView
        {
            Name = "AiSettingsDialogContent",
            DataContext = _viewModel.Appearance
        });
        if (AiSettingsDialog.IsOpen)
        {
            content.ShowAiTabInDialog();
            return;
        }

        _viewModel.Appearance.BeginEdit();
        _aiSettingsDialogEditing = true;
        SubscribeAiSettingsDialog(_viewModel.Appearance.Ai);
        AiSettingsDialog.IsOpen = true;
        content.ShowAiTabInDialog();
    }

    private void SubscribeAiSettingsDialog(AiSettingsViewModel? settings)
    {
        UnsubscribeAiSettingsDialog();
        if (settings is null)
        {
            return;
        }

        _aiSettingsDialogSource = settings;
        settings.SaveSucceeded += OnAiSettingsSaveSucceeded;
    }

    private void UnsubscribeAiSettingsDialog()
    {
        if (_aiSettingsDialogSource is { } settings)
        {
            settings.SaveSucceeded -= OnAiSettingsSaveSucceeded;
            _aiSettingsDialogSource = null;
        }
    }

    private void OnAiSettingsSaveSucceeded(
        object? sender,
        EventArgs e)
    {
        AiSettingsDialog.IsOpen = false;
    }

    private void OnAiSettingsDialogClosed(
        object? sender,
        OverlayClosedEventArgs e)
    {
        UnsubscribeAiSettingsDialog();
        if (_aiSettingsDialogEditing)
        {
            _aiSettingsDialogEditing = false;
            _viewModel.Appearance?.LeavePreview();
        }

        if (_viewModel.IsAssistantOpen)
        {
            ((AiAssistantView)AssistantDock.Child!).FocusComposer();
        }
    }

    private void OnTabCloseRequested(object? sender, TabCloseRequestedEventArgs e)
    {
        e.Handled = true;
        if (e.Item is SessionTabViewModel session)
        {
            _ = CloseSessionObservedAsync(session);
        }
    }

    private async Task CloseSessionObservedAsync(SessionTabViewModel session)
    {
        try
        {
            await _viewModel.CloseSessionAsync(session);
        }
        catch (Exception exception)
        {
            _viewModel.ReportCloseError(
                Remote.UI.Resources.Strings.Format(
                    "SessionCloseError",
                    exception.Message));
        }
    }

    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_closeAuthorized)
        {
            return;
        }

        if (_disposeFailed)
        {
            _closeAuthorized = true;
            return;
        }

        e.Cancel = true;
        if (_closeInProgress)
        {
            return;
        }

        if (_exitRequested ||
            e.CloseReason != WindowCloseReason.WindowClosing)
        {
            await ExitWorkspaceAsync();
            return;
        }

        if (_closePromptOpen)
        {
            return;
        }

        if (_closeBehaviorStore is null ||
            _trayIconService?.CanHideMainWindow != true)
        {
            await ExitWorkspaceAsync();
            return;
        }

        bool? remembered;
        try
        {
            remembered = _closeBehaviorStore.Load();
        }
        catch (Exception exception)
            when (IsClosePreferenceFailure(exception))
        {
            _viewModel.ReportCloseError(
                Remote.UI.Resources.Strings.Format(
                    "ClosePreferenceReadError",
                    exception.Message));
            return;
        }

        if (remembered is true)
        {
            if (_trayIconService?.TryHideMainWindow() != true)
            {
                ReportTrayUnavailable();
            }

            return;
        }

        if (remembered is false)
        {
            await ExitWorkspaceAsync();
            return;
        }

        _closePromptOpen = true;
        try
        {
            var remember = new Arc.Checkbox
            {
                Content =
                    Remote.UI.Resources.Strings.Get(
                        "CloseConfirmRemember")
            };
            var result = await Arc.Dialog.ShowAsync(
                this,
                Remote.UI.Resources.Strings.Get(
                    "CloseConfirmTitle"),
                remember,
                Remote.UI.Resources.Strings.Get(
                    "CloseConfirmDescription"),
                new Arc.DialogAction(
                    Remote.UI.Resources.Strings.Get(
                        "CloseConfirmExit"),
                    false,
                    Arc.ButtonVariant.Secondary),
                new Arc.DialogAction(
                    Remote.UI.Resources.Strings.Get(
                        "CloseConfirmHide"),
                    true,
                    Arc.ButtonVariant.Primary));
            if (_exitRequested ||
                _closeAuthorized ||
                _closeInProgress ||
                _disposeFailed ||
                result is not bool hideToTray)
            {
                return;
            }

            if (hideToTray &&
                _trayIconService?.CanHideMainWindow != true)
            {
                ReportTrayUnavailable();
                return;
            }

            if (remember.IsChecked == true)
            {
                if (_exitRequested ||
                    _closeAuthorized ||
                    _closeInProgress ||
                    _disposeFailed)
                {
                    return;
                }

                try
                {
                    _closeBehaviorStore.Save(hideToTray);
                }
                catch (Exception exception)
                    when (IsClosePreferenceFailure(exception))
                {
                    _viewModel.ReportCloseError(
                        Remote.UI.Resources.Strings.Format(
                            "ClosePreferenceWriteError",
                            exception.Message));
                    return;
                }
            }

            if (hideToTray)
            {
                if (_trayIconService?.TryHideMainWindow() != true)
                {
                    ReportTrayUnavailable();
                }

                return;
            }

            await ExitWorkspaceAsync();
        }
        finally
        {
            _closePromptOpen = false;
        }
    }

    internal void CloseForApplicationExit()
    {
        if (_closeAuthorized || _closeInProgress)
        {
            return;
        }

        _exitRequested = true;
        Close();
    }

    private async Task ExitWorkspaceAsync()
    {
        if (_closeInProgress)
        {
            return;
        }

        _closeInProgress = true;
        ExitRdpFullscreen();
        CloseOwnedWindows();
        CloseQuickLauncher();
        CloseDockerWindow();
        try
        {
            await _viewModel.DisposeAsync();
            if (ApplicationServicesDisposer is { } dispose &&
                !await dispose())
            {
                throw new InvalidOperationException(
                    "Application services could not be released.");
            }

            _closeAuthorized = true;
            Close();
        }
        catch (Exception exception)
        {
            _disposeFailed = true;
            _viewModel.ReportCloseError(
                Remote.UI.Resources.Strings.Format(
                    "WorkspaceCloseError",
                    exception.Message));
        }
        finally
        {
            _closeInProgress = false;
        }
    }

    private void ReportTrayUnavailable()
    {
        _viewModel.ReportCloseError(
            Remote.UI.Resources.Strings.Get(
                "TrayUnavailableDescription"));
    }

    private static bool IsClosePreferenceFailure(
        Exception exception)
    {
        return exception is IOException or
            UnauthorizedAccessException or
            System.Security.SecurityException or
            System.Text.Json.JsonException or
            InvalidDataException or
            NotSupportedException;
    }

    internal void HideTrayWindows()
    {
        if (!IsVisible)
        {
            return;
        }

        SuspendRdpKeyboardCapture();
        CloseQuickLauncher();
        ReleaseHiddenPageViews();
        _hiddenTrayChildren.Clear();
        RememberVisibleOwnedWindows(this);
        Hide();
    }

    internal void RestoreTrayWindows()
    {
        HostLibraryView?.RestoreVisualCaches();
        LoadVisiblePages();

        if (_hiddenTrayChildren.Count == 0)
        {
            return;
        }

        var hidden = _hiddenTrayChildren.ToArray();
        _hiddenTrayChildren.Clear();
        foreach (var (child, owner) in hidden)
        {
            child.Closed -= OnHiddenTrayChildClosed;
            if (child.IsVisible)
            {
                continue;
            }

            try
            {
                child.Show(owner);
            }
            catch (Exception exception)
                when (exception is InvalidOperationException or
                      ObjectDisposedException)
            {
                _viewModel.ReportCloseError(
                    Remote.UI.Resources.Strings.Format(
                        "TrayChildRestoreError",
                        exception.Message));
            }
        }
    }

    private void CloseHiddenTrayWindows()
    {
        if (_hiddenTrayChildren.Count == 0)
        {
            return;
        }

        var hidden = _hiddenTrayChildren.ToArray();
        _hiddenTrayChildren.Clear();
        for (var index = hidden.Length - 1;
             index >= 0;
             index--)
        {
            var child = hidden[index].Window;
            child.Closed -= OnHiddenTrayChildClosed;
            try
            {
                child.Close();
            }
            catch (Exception exception)
                when (exception is InvalidOperationException or
                      ObjectDisposedException)
            {
                _viewModel.ReportCloseError(
                    Remote.UI.Resources.Strings.Format(
                        "TrayChildCloseError",
                        exception.Message));
            }
        }
    }

    private void CloseOwnedWindows()
    {
        CloseHiddenTrayWindows();
        CloseOwnedWindows(this);
    }

    private void CloseOwnedWindows(Window owner)
    {
        var children = owner.OwnedWindows.ToArray();
        for (var index = children.Length - 1;
             index >= 0;
             index--)
        {
            var child = children[index];
            CloseOwnedWindows(child);
            try
            {
                child.Close();
            }
            catch (Exception exception)
                when (exception is InvalidOperationException or
                      ObjectDisposedException)
            {
                _viewModel.ReportCloseError(
                    Remote.UI.Resources.Strings.Format(
                        "TrayChildCloseError",
                        exception.Message));
            }
        }
    }

    private void RememberVisibleOwnedWindows(Window owner)
    {
        foreach (var child in owner.OwnedWindows.ToArray())
        {
            if (!child.IsVisible)
            {
                continue;
            }

            _hiddenTrayChildren.Add((child, owner));
            child.Closed += OnHiddenTrayChildClosed;
            RememberVisibleOwnedWindows(child);
        }
    }

    private void OnHiddenTrayChildClosed(
        object? sender,
        EventArgs e)
    {
        if (sender is Window child)
        {
            child.Closed -= OnHiddenTrayChildClosed;
            _hiddenTrayChildren.RemoveAll(
                entry => ReferenceEquals(entry.Window, child));
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        ClearPendingRdpMenuActions();
        CloseOwnedWindows();
        SuspendRdpKeyboardCapture();
        _keyboardGrab.Interceptor = null;
        _keyboardGrab.Faulted -= OnKeyboardGrabFaulted;
        if (!_keyboardGrab.TryDispose(out var keyboardError))
        {
            _viewModel.ReportCloseError(
                Remote.UI.Resources.Strings.Format(
                    "RdpKeyboardCaptureReleaseFailed",
                    keyboardError ??
                    _keyboardGrab.LastError ??
                    string.Empty));
        }

        _viewModel.QuickLauncherRequested -= OnQuickLauncherRequested;
        _viewModel.TransferTaskAdded -= OnTransferTaskAdded;
        _viewModel.AiSettingsRequested -= OnWorkspaceAiSettingsRequested;
        UnsubscribeAiSettingsDialog();
        _viewModel.PropertyChanged -= OnWorkspacePropertyChanged;
        PropertyChanged -= OnWindowPropertyChanged;
        Opened -= OnWindowOpened;
        Activated -= OnWindowActivated;
        Deactivated -= OnWindowDeactivated;
        if (_rdpViewport is not null)
        {
            _rdpViewport.KeyboardCaptureContextChanged -=
                OnRdpKeyboardCaptureContextChanged;
        }

        _rdpFullscreenToolbarHideTimer.Stop();
        _rdpFullscreenToolbarHideTimer.Tick -= OnRdpFullscreenToolbarHideTick;
        RdpFullscreenRevealZone.PointerEntered -= OnRdpFullscreenRevealPointerEntered;
        RdpFullscreenRevealZone.PointerExited -= OnRdpFullscreenRevealPointerExited;
        RdpFullscreenToolbar.PointerEntered -= OnRdpFullscreenToolbarPointerEntered;
        RdpFullscreenToolbar.PointerExited -= OnRdpFullscreenToolbarPointerExited;
        RdpFullscreenToolbar.GotFocus -= OnRdpFullscreenToolbarGotFocus;
        RdpFullscreenToolbar.LostFocus -= OnRdpFullscreenToolbarLostFocus;
        RdpFullscreenMenu.Opened -= OnRdpFullscreenMenuOpened;
        RdpFullscreenMenu.Closed -= OnRdpFullscreenMenuClosed;
        RdpKeysMenu.Opened -= OnRdpKeysMenuOpened;
        RdpKeysMenu.Closed -= OnRdpKeysMenuClosed;
        TransfersPopover.Opened -= OnTransfersPopoverOpened;
        Closed -= OnClosed;
        CloseQuickLauncher();
        CloseDockerWindow();
    }

    private void OnWorkspaceKeyDown(object? sender, KeyEventArgs e)
    {
        var focused = (sender as Window)?.FocusManager?.GetFocusedElement() as Visual;
        var isComposing = LauncherPreedit.HasPreeditText(focused);
        if (!isComposing && e.Key == Key.K && e.KeyModifiers == KeyModifiers.Control &&
            _viewModel.Appearance?.IsCapturingShortcut != true)
        {
            e.Handled = true;
            if (_quickLauncher is null)
            {
                ShowQuickLauncher();
            }
            else
            {
                CloseQuickLauncher();
            }
            return;
        }

        var matches = _launcherHotkey is { } launcherHotkey
            ? launcherHotkey.MatchesForegroundShortcut(
                e.Key,
                e.KeyModifiers,
                isComposing)
            : QuickLauncherShortcut.Matches(
                e.Key,
                e.KeyModifiers,
                isComposing);
        if (!matches)
        {
            return;
        }

        e.Handled = true;
        ShowQuickLauncher();
    }

    private LauncherShortcut? ActiveLauncherShortcut
    {
        get
        {
            if (_launcherHotkey is not { } launcherHotkey)
            {
                return LauncherShortcut.PlatformDefault;
            }

            return launcherHotkey.ActiveShortcut;
        }
    }

    private void OnQuickLauncherRequested(object? sender, EventArgs e)
    {
        ShowQuickLauncher();
    }

    internal void ShowQuickLauncher()
    {
        if (_closeAuthorized || _closeInProgress || _disposeFailed)
        {
            return;
        }

        _viewModel.QuickLauncher.Query = string.Empty;
        if (_quickLauncher is { } existing)
        {
            PlaceLauncher(existing);
            existing.Activate();
            existing.FocusSearch();
            return;
        }

        var launcher = new QuickLauncherWindow(_viewModel.QuickLauncher);
        _quickLauncher = launcher;
        UpdateToolScrim();
        launcher.AddHandler(KeyDownEvent, OnWorkspaceKeyDown, RoutingStrategies.Tunnel);
        launcher.HostCommitted += OnQuickLauncherHostCommitted;
        launcher.Closed += OnQuickLauncherClosed;
        PlaceLauncher(launcher);
        launcher.Show();
        launcher.Activate();
    }

    private void PlaceLauncher(QuickLauncherWindow launcher)
    {
        if (GetPointerScreen() is { } screen)
        {
            launcher.PlaceIn(screen.WorkingArea, DesktopScale(screen));
        }
    }

    private Screen? GetPointerScreen()
    {
        if (Screens.All.Count > 1 && DesktopPointer.GetPosition() is { } cursor &&
            Screens.ScreenFromPoint(cursor) is { } target)
        {
            return target;
        }

        return Screens.ScreenFromWindow(this) ?? Screens.Primary;
    }

    private static double DesktopScale(Screen screen) => OperatingSystem.IsMacOS() ? 1 : screen.Scaling;

    internal void PlaceMainWindow(PixelPoint? lastPosition = null)
    {
        if (_viewModel.Appearance?.SavedPreferences.RememberWindowPosition == true)
        {
            if (lastPosition is not { } saved)
            {
                return;
            }

            var titleBar = new PixelRect(saved, new PixelSize(Math.Max(1, (int)Width), 32));
            if (Screens.All.Any(screen => screen.WorkingArea.Intersect(titleBar).Width >= 64))
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Position = saved;
                return;
            }
        }

        if (GetPointerScreen() is not { } target)
        {
            return;
        }

        var area = target.WorkingArea;
        var scale = DesktopScale(target);
        var size = ClientSize.Width > 0 && ClientSize.Height > 0 ? ClientSize : new Size(Width, Height);
        if (size.Width * scale > area.Width)
        {
            Width = Math.Max(MinWidth, area.Width / scale);
        }
        if (size.Height * scale > area.Height)
        {
            Height = Math.Max(MinHeight, area.Height / scale);
        }

        WindowStartupLocation = WindowStartupLocation.Manual;
        Position = CenterOnScreen(area, PixelSize.FromSize(size, scale));
    }

    internal static PixelPoint CenterOnScreen(PixelRect area, PixelSize size) =>
        new(area.X + Math.Max(0, area.Width - size.Width) / 2,
            area.Y + Math.Max(0, area.Height - size.Height) / 2);

    private async void OnQuickLauncherHostCommitted(Guid hostId)
    {
        RestoreWorkspace();
        try
        {
            await _viewModel.OpenHostFromLauncherAsync(hostId);
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception exception)
        {
            _viewModel.HostLibrary.ReportOperationError(exception);
        }
    }

    private void RestoreWorkspace()
    {
        if (_trayIconService?.RestoreMainWindow() == true)
        {
            return;
        }

        if (!IsVisible)
        {
            PlaceMainWindow();
            Show();
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
    }

    private void OnQuickLauncherClosed(object? sender, EventArgs e)
    {
        if (sender is not QuickLauncherWindow launcher)
        {
            return;
        }

        launcher.RemoveHandler(KeyDownEvent, OnWorkspaceKeyDown);
        launcher.HostCommitted -= OnQuickLauncherHostCommitted;
        launcher.Closed -= OnQuickLauncherClosed;
        if (ReferenceEquals(_quickLauncher, launcher))
        {
            _quickLauncher = null;
            UpdateToolScrim();
        }
    }

    private void CloseQuickLauncher()
    {
        var launcher = _quickLauncher;
        if (launcher is null)
        {
            return;
        }

        _quickLauncher = null;
        UpdateToolScrim();
        launcher.Close();
    }
}
