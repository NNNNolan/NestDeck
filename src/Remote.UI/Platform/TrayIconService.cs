using System.Diagnostics;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using Remote.UI.Resources;
using Remote.UI.Views.Workspace;
using Arc = TKCode.Arc;

namespace Remote.UI.Platform;

public sealed class TrayIconService : IDisposable
{
    internal const string IconAssetUri =
        "avares://Remote.UI/Assets/Remote.ico";
    internal const uint ShellCallbackMessage = 0x8001;
    internal const uint ShellNotifyIconId = 1;

    private readonly WorkspaceWindow _window;
    private readonly Func<bool>? _trayAvailability;
    private readonly RelayCommand _showCommand;
    private readonly RelayCommand _exitCommand;
    private readonly TaskCompletionSource _initialized =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ShellTrayIcon? _shellTrayIcon;
    private TrayMenuWindow? _menuWindow;
    private Arc.MenuSurface? _menu;
    private Arc.MenuEntry? _showItem;
    private Arc.MenuEntry? _exitItem;
    private WindowIcon? _windowIcon;
    private nint _workspaceHwnd;
    private Exception? _failure;
    private WindowState _restoreState = WindowState.Normal;
    private PixelPoint? _trayPosition;
    private int _started;
    private int _disposed;
    private int _closed;
    private int _failureShowStarted;
    private bool _trayAvailable;
    private bool _hiddenToTray;

    public TrayIconService(WorkspaceWindow window)
        : this(window, trayAvailability: null)
    {
    }

    internal TrayIconService(
        WorkspaceWindow window,
        Func<bool>? trayAvailability)
    {
        _window = window ?? throw new ArgumentNullException(nameof(window));
        _window.AttachTrayIconService(this);
        _trayAvailability = trayAvailability;
        _showCommand = new RelayCommand(ShowMainWindow);
        _exitCommand = new RelayCommand(ExitApplication);
    }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(
            Volatile.Read(ref _disposed) != 0,
            this);
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            return;
        }

        _restoreState = _window.WindowState == WindowState.Maximized
            ? WindowState.Maximized
            : WindowState.Normal;
        _window.PropertyChanged += OnWindowPropertyChanged;
        _window.Opened += OnWindowOpened;
        _window.Closing += OnWindowClosing;
        _window.Closed += OnWindowClosed;
        try
        {
            _windowIcon = _window.Icon ?? LoadWindowIcon();
            _window.Icon = _windowIcon;
            if (IsTrayPlatformAvailable())
            {
                RegisterTrayIcon();
            }
            else if (OperatingSystem.IsWindows())
            {
                RecordFailure(new InvalidOperationException(
                    "The Windows system tray is unavailable."));
            }
        }
        catch (Exception exception)
        {
            HandleFailure(exception);
        }
        finally
        {
            _initialized.TrySetResult();
        }

        if (_window.IsVisible)
        {
            OnWindowOpened(_window, EventArgs.Empty);
        }
    }

    internal static WindowIcon LoadWindowIcon()
    {
        using var stream = AssetLoader.Open(new Uri(IconAssetUri));
        return new WindowIcon(stream);
    }

    internal static Arc.MenuSurface CreateMenu(
        ICommand showCommand,
        ICommand exitCommand,
        out Arc.MenuEntry showItem,
        out Arc.MenuEntry exitItem)
    {
        ArgumentNullException.ThrowIfNull(showCommand);
        ArgumentNullException.ThrowIfNull(exitCommand);

        var menu = new Arc.MenuSurface
        {
            // Context synthesizes ArcIcons.Ellipsis for icon-less rows.
            Variant = Arc.MenuSurfaceVariant.Dropdown,
            MinWidth = 0
        };
        showItem = new Arc.MenuEntry
        {
            Header = Strings.Get("TrayShowMain"),
            Command = showCommand
        };
        exitItem = new Arc.MenuEntry
        {
            Header = Strings.Get("TrayExit"),
            Command = exitCommand
        };
        menu.Items.Add(showItem);
        menu.Items.Add(exitItem);
        return menu;
    }

    internal Arc.MenuSurface? Menu => _menu;

    private bool IsTrayPlatformAvailable()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        return _trayAvailability?.Invoke() ?? true;
    }

    private void RegisterTrayIcon()
    {
        _workspaceHwnd = GetWorkspaceHandle();
        _menu = CreateMenu(
            _showCommand,
            _exitCommand,
            out _showItem,
            out _exitItem);
        Strings.CultureChanged += OnCultureChanged;

        if (_trayAvailability is not null)
        {
            _trayAvailable = true;
            return;
        }

        if (_workspaceHwnd == 0)
        {
            throw new InvalidOperationException(
                "The workspace window handle is unavailable for the system tray.");
        }

        var icon = new ShellTrayIcon(
            _window,
            _workspaceHwnd,
            ShellNotifyIconId,
            ShellCallbackMessage,
            Strings.Get("AppTitle"),
            ShowMainWindow,
            OpenMenu);
        icon.AvailabilityChanged += OnShellAvailabilityChanged;
        _shellTrayIcon = icon;
        icon.Show();
        _trayAvailable = true;
    }

    private nint GetWorkspaceHandle()
    {
        return _window.TryGetPlatformHandle() is
        {
            HandleDescriptor: "HWND",
            Handle: var handle
        } &&
            handle != 0
            ? handle
            : 0;
    }

    private void OnShellAvailabilityChanged(
        bool available,
        Exception? error)
    {
        _trayAvailable = available;
        if (!available)
        {
            RecordFailure(error ?? new InvalidOperationException(
                "The system tray icon is no longer registered."));
            if (_hiddenToTray)
            {
                Dispatcher.UIThread.Post(
                    () =>
                    {
                        if (!IsClosing &&
                            _hiddenToTray &&
                            !_trayAvailable)
                        {
                            RestoreMainWindow();
                        }
                    });
            }
        }
    }

    private void OnWindowOpened(object? sender, EventArgs e)
    {
        _window.Opened -= OnWindowOpened;
        if (Volatile.Read(ref _failure) is not null)
        {
            _ = ShowFailureAsync();
        }
    }

    private void HandleFailure(Exception exception)
    {
        _trayAvailable = false;
        RecordFailure(exception);
        try
        {
            RemoveTrayIcon();
        }
        catch (Exception cleanupException)
        {
            RecordFailure(cleanupException);
        }
    }

    private void RecordFailure(Exception exception)
    {
        if (Interlocked.CompareExchange(
                ref _failure,
                exception,
                null) is null)
        {
            Trace.TraceError(
                "Tray operation failed. {0}",
                exception);
        }
    }

    private async Task ShowFailureAsync()
    {
        if (!CanShowFailure() ||
            Interlocked.Exchange(ref _failureShowStarted, 1) != 0)
        {
            return;
        }

        try
        {
            await Arc.Dialog.ShowAsync(
                _window,
                Strings.Get("TrayUnavailableTitle"),
                null,
                Strings.Get("TrayUnavailableDescription"),
                new Arc.DialogAction(
                    Strings.Get("Close"),
                    true,
                    Arc.ButtonVariant.Primary));
        }
        catch (Exception exception)
        {
            RecordFailure(exception);
        }
    }

    private bool CanShowFailure()
    {
        return Volatile.Read(ref _disposed) == 0 &&
            Volatile.Read(ref _closed) == 0 &&
            _window.IsVisible;
    }

    private bool IsClosing =>
        Volatile.Read(ref _disposed) != 0 ||
        Volatile.Read(ref _closed) != 0;

    private void OnCultureChanged(object? sender, EventArgs e)
    {
        if (IsClosing)
        {
            return;
        }

        if (_showItem is not null)
        {
            _showItem.Header = Strings.Get("TrayShowMain");
        }

        if (_exitItem is not null)
        {
            _exitItem.Header = Strings.Get("TrayExit");
        }

        if (_shellTrayIcon is not null)
        {
            try
            {
                _shellTrayIcon.SetToolTip(Strings.Get("AppTitle"));
            }
            catch (Exception exception)
            {
                RecordFailure(exception);
            }
        }
    }

    private void OpenMenu()
    {
        if (IsClosing || _menu is null)
        {
            return;
        }

        try
        {
            var anchor = GetMenuAnchor();
            if (_menuWindow is null)
            {
                var window = new TrayMenuWindow(_menu);
                window.Closed += OnMenuWindowClosed;
                _menuWindow = window;
            }

            _menuWindow.ShowAt(anchor);
        }
        catch (Exception exception)
        {
            RecordFailure(exception);
        }
    }

    private PixelRect GetMenuAnchor()
    {
        if (_workspaceHwnd != 0 &&
            ShellTrayIcon.TryGetIconRect(
                _workspaceHwnd,
                ShellNotifyIconId,
                out var iconRect))
        {
            return iconRect;
        }

        if (ShellTrayIcon.TryGetCursorRect(out var cursorRect))
        {
            return cursorRect;
        }

        var workingArea =
            _window.Screens.Primary?.WorkingArea ??
            new PixelRect(0, 0, 1, 1);
        return new PixelRect(
            workingArea.Right - 1,
            workingArea.Bottom - 1,
            1,
            1);
    }

    private void OnMenuWindowClosed(object? sender, EventArgs e)
    {
        if (sender is not TrayMenuWindow window)
        {
            return;
        }

        window.Closed -= OnMenuWindowClosed;
        if (ReferenceEquals(_menuWindow, window))
        {
            _menuWindow = null;
        }
    }

    private void CloseMenu()
    {
        var window = _menuWindow;
        _menuWindow = null;
        if (window is null)
        {
            return;
        }

        window.Closed -= OnMenuWindowClosed;
        window.CloseMenu();
    }

    private void OnWindowPropertyChanged(
        object? sender,
        AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != Window.WindowStateProperty)
        {
            return;
        }

        if (_window.WindowState is
            WindowState.Normal or WindowState.Maximized)
        {
            _restoreState = _window.WindowState;
        }
    }

    internal bool CanHideMainWindow =>
        !IsClosing &&
        _trayAvailable &&
        _windowIcon is not null &&
        CanHideToTray();

    internal bool TryHideMainWindow()
    {
        if (!CanHideMainWindow)
        {
            return false;
        }

        HideToTray();
        return !_window.IsVisible;
    }

    internal void HideOnStartup()
    {
        if (!TryHideMainWindow())
        {
            RestoreMainWindow();
        }
    }

    private void HideToTray()
    {
        if (!_window.IsVisible ||
            !CanHideToTray())
        {
            return;
        }

        if (_window.WindowState is
            WindowState.Normal or WindowState.Maximized)
        {
            _restoreState = _window.WindowState;
            _trayPosition = _window.WindowState == WindowState.Maximized
                ? _window.Screens.ScreenFromWindow(_window)?.WorkingArea.Position
                : _window.Position;
        }

        CloseMenu();
        _hiddenToTray = true;
        _window.HideTrayWindows();
    }

    private bool CanHideToTray()
    {
        if (!_trayAvailable ||
            _windowIcon is null)
        {
            return false;
        }

        if (_trayAvailability is not null)
        {
            return true;
        }

        if (_shellTrayIcon is not { IsRegistered: true })
        {
            return false;
        }

        var handle = _window.TryGetPlatformHandle();
        return handle is
        {
            HandleDescriptor: "HWND",
            Handle: var current
        } &&
            current != 0 &&
            current == _workspaceHwnd;
    }

    internal bool RestoreMainWindow()
    {
        if (IsClosing)
        {
            return false;
        }

        CloseMenu();
        var restoreHiddenWindow = _hiddenToTray;
        var restoreState = _restoreState;
        var position = restoreHiddenWindow ? _trayPosition : null;
        _trayPosition = null;
        _hiddenToTray = false;
        _window.Opacity = 1;
        _window.ShowActivated = true;
        _window.ShowInTaskbar = true;
        if (restoreHiddenWindow || _window.WindowState == WindowState.Minimized)
        {
            _window.WindowState = WindowState.Normal;
            _window.PlaceMainWindow(position);
            _window.WindowState = restoreState;
        }

        if (!_window.IsVisible)
        {
            _window.Show();
        }

        if (restoreHiddenWindow)
        {
            _window.RestoreTrayWindows();
        }

        _window.Activate();
        return true;
    }

    private void ShowMainWindow()
    {
        RestoreMainWindow();
    }

    private void ExitApplication()
    {
        if (IsClosing)
        {
            return;
        }

        CloseMenu();
        _window.CloseForApplicationExit();
    }

    private void OnWindowClosing(
        object? sender,
        WindowClosingEventArgs e)
    {
        if (!e.Cancel)
        {
            Dispose();
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        Volatile.Write(ref _closed, 1);
        Dispose();
    }

    public void Dispose()
    {
        if (!_window.Dispatcher.CheckAccess())
        {
            _window.Dispatcher.Invoke(DisposeCore);
            return;
        }

        DisposeCore();
    }

    private void DisposeCore()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _window.Opened -= OnWindowOpened;
        _window.Closing -= OnWindowClosing;
        _window.Closed -= OnWindowClosed;
        _window.PropertyChanged -= OnWindowPropertyChanged;
        _hiddenToTray = false;
        _initialized.TrySetResult();
        RemoveTrayIcon();
        GC.SuppressFinalize(this);
    }

    private void RemoveTrayIcon()
    {
        _trayAvailable = false;
        Strings.CultureChanged -= OnCultureChanged;
        CloseMenu();

        var icon = _shellTrayIcon;
        _shellTrayIcon = null;
        if (icon is not null)
        {
            icon.AvailabilityChanged -= OnShellAvailabilityChanged;
            icon.Dispose();
        }

        _menu = null;
        _showItem = null;
        _exitItem = null;
        _windowIcon = null;
        _workspaceHwnd = 0;
    }

    internal Task Initialized => _initialized.Task;

    internal Exception? Failure => Volatile.Read(ref _failure);

    internal bool HasTrayIcon =>
        _shellTrayIcon?.IsRegistered == true ||
        (_trayAvailability is not null && _trayAvailable);

    internal bool IsTrayIconVisible => HasTrayIcon;
}
