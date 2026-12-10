using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using Arc = TKCode.Arc;

namespace Remote.UI.Platform;

/// <summary>
/// A borderless, topmost host for the static Arc tray menu.
/// It has no owner so restoring the hidden workspace cannot surface it.
/// </summary>
internal sealed class TrayMenuWindow : Window
{
    private const string WindowIdentity = "RemoteTrayMenu";
    private readonly Arc.MenuSurface _menu;
    private PixelRect _anchor;
    private bool _closing;
    private bool _positioned;
    private bool _everActivated;
    private bool _revealScheduled;

    internal TrayMenuWindow(Arc.MenuSurface menu)
    {
        _menu = menu ?? throw new ArgumentNullException(nameof(menu));
        Title = WindowIdentity;
        Name = WindowIdentity;
        ShowInTaskbar = false;
        ShowActivated = true;
        Topmost = true;
        WindowDecorations =
            Avalonia.Controls.WindowDecorations.None;
        CanResize = false;
        CanMinimize = false;
        CanMaximize = false;
        SizeToContent =
            Avalonia.Controls.SizeToContent.WidthAndHeight;
        WindowStartupLocation =
            Avalonia.Controls.WindowStartupLocation.Manual;
        Background = Brushes.Transparent;
        TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        this.Bind(
            TopLevel.TransparencyBackgroundFallbackProperty,
            new DynamicResourceExtension("Raised"));
        Content = _menu;
        Opened += OnOpened;
        Activated += OnActivated;
        Deactivated += OnDeactivated;
        AddHandler(
            KeyDownEvent,
            OnKeyDown,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
        SizeChanged += OnSizeChanged;
        LayoutUpdated += OnLayoutUpdated;
    }

    internal PixelRect Anchor => _anchor;

    internal void ShowAt(PixelRect anchor)
    {
        _anchor = anchor;
        _positioned = false;
        _everActivated = false;
        if (IsVisible)
        {
            Hide();
        }

        Position = GetInitialPosition(anchor);
        Opacity = 0;
        Show();
        RevealWhenReady();
    }

    internal void CloseMenu()
    {
        _closing = true;
        if (IsVisible)
        {
            Hide();
        }

        Content = null;
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        _closing = true;
        Content = null;
        base.OnClosed(e);
    }

    private void OnOpened(object? sender, EventArgs e)
    {
        RevealWhenReady();
    }

    private void OnSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (IsVisible && !_positioned)
        {
            RevealWhenReady();
        }
    }

    private void OnLayoutUpdated(object? sender, EventArgs e)
    {
        if (IsVisible && !_positioned)
        {
            RevealWhenReady();
        }
    }

    private void OnDeactivated(object? sender, EventArgs e)
    {
        if (!_closing && _everActivated && IsVisible)
        {
            Hide();
        }
    }

    private void OnActivated(object? sender, EventArgs e)
    {
        _everActivated = true;
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
        {
            return;
        }

        e.Handled = true;
        Hide();
    }

    private bool TryPositionAndReveal()
    {
        var screen = Screens.ScreenFromPoint(
            new PixelPoint(_anchor.X, _anchor.Y)) ??
            Screens.Primary;
        var scale = screen?.Scaling ?? DesktopScaling;
        var work = screen?.WorkingArea ?? new PixelRect(
            0,
            0,
            Math.Max(1, _anchor.Right),
            Math.Max(1, _anchor.Bottom));
        var size = _menu.Bounds.Size;
        if (!double.IsFinite(size.Width) ||
            !double.IsFinite(size.Height) ||
            size.Width <= 0 ||
            size.Height <= 0)
        {
            return false;
        }

        var width = Math.Max(
            1,
            (int)Math.Ceiling(size.Width * scale));
        var height = Math.Max(
            1,
            (int)Math.Ceiling(size.Height * scale));
        var margin = Math.Max(
            1,
            (int)Math.Round(4 * scale));
        var minX = work.X + margin;
        var maxX = Math.Max(minX, work.Right - margin - width);
        var x = Math.Clamp(
            _anchor.Right - width,
            minX,
            maxX);
        var minY = work.Y + margin;
        var y = Math.Max(
            minY,
            _anchor.Y - margin - height);

        Position = new PixelPoint(x, y);
        _positioned = true;
        Opacity = 1;
        _menu.Focus();
        return true;
    }

    private void RevealWhenReady()
    {
        if (_positioned || _revealScheduled || !IsVisible)
        {
            return;
        }

        _revealScheduled = true;
        Dispatcher.UIThread.Post(
            () =>
            {
                _revealScheduled = false;
                if (_positioned || !IsVisible)
                {
                    return;
                }

                if (TryPositionAndReveal())
                {
                    return;
                }
            },
            DispatcherPriority.Loaded);
    }

    private PixelPoint GetInitialPosition(PixelRect anchor)
    {
        var screen = Screens.ScreenFromPoint(
            new PixelPoint(anchor.X, anchor.Y)) ??
            Screens.Primary;
        var work = screen?.WorkingArea ?? new PixelRect(
            0,
            0,
            Math.Max(1, anchor.Right),
            Math.Max(1, anchor.Bottom));
        var x = Math.Clamp(
            anchor.Right - 1,
            work.X,
            Math.Max(work.X, work.Right - 1));
        var y = Math.Clamp(
            anchor.Y - 1,
            work.Y,
            Math.Max(work.Y, work.Bottom - 1));
        return new PixelPoint(x, y);
    }
}
