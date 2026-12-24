using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Platform;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NestDeck.Mobile.Platform;
using NestDeck.Mobile.ViewModels;

namespace NestDeck.Mobile.Views;

public partial class MainView : UserControl
{
    internal readonly record struct NavigationInsets(
        Thickness ShellMargin,
        Thickness PageMargin,
        Thickness BottomBarPadding,
        Thickness TabletRailPadding,
        bool IsBottomBarVisible);

    private TopLevel? _topLevel;
    private MainViewModel? _viewModel;
    private Rect _transitionKeyboard;
    private Thickness _portraitSafeArea;
    private Thickness _landscapeSafeArea;
    private bool _isSystemBarVisible = true;

    public MainView()
    {
        InitializeComponent();
        Current = this;
        SizeChanged += OnSizeChanged;
        DataContextChanged += OnDataContextChanged;
        AddHandler(
            TextInputEvent,
            OnGlobalTextInputTunnel,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
        AddHandler(
            PointerReleasedEvent,
            OnGlobalPointerReleased,
            RoutingStrategies.Bubble,
            handledEventsToo: true);
    }

    public static MainView? Current { get; private set; }

    public static void FocusTextInput(Control? target)
    {
        if (target is null)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (!target.IsAttachedToVisualTree() ||
                !target.IsEffectivelyVisible ||
                !target.IsEffectivelyEnabled)
            {
                return;
            }

            var wasFocused = target.IsFocused;
            if (!wasFocused)
            {
                target.Focus(NavigationMethod.Pointer);
            }

            var topLevel = TopLevel.GetTopLevel(target);
            if (topLevel?.InputPane?.State != InputPaneState.Open &&
                InputMethod.GetIsInputMethodEnabled(target))
            {
                if (wasFocused)
                {
                    InputMethod.SetIsInputMethodEnabled(target, false);
                }

                InputMethod.SetIsInputMethodEnabled(target, true);
            }

            MobileHost.CurrentPlatform?.ShowSoftInput();
        }, DispatcherPriority.Input);
    }

    public static void HideSoftInput() =>
        MobileHost.CurrentPlatform?.HideSoftInput();

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _topLevel = TopLevel.GetTopLevel(this);
        if (_topLevel is not null)
        {
            _topLevel.BackRequested += OnBackRequested;
        }

        if (_topLevel?.InsetsManager is { } insets)
        {
            insets.DisplayEdgeToEdgePreference = true;
            insets.SafeAreaChanged += OnSafeAreaChanged;
        }

        if (_topLevel?.InputPane is { } pane)
        {
            pane.StateChanged += OnInputPaneChanged;
        }

        AttachViewModel(DataContext as MainViewModel);
        _viewModel?.UpdateWidth(Bounds.Width);
        ApplyInsets();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (ReferenceEquals(Current, this))
        {
            Current = null;
        }

        AttachViewModel(null);
        if (_topLevel is not null)
        {
            _topLevel.BackRequested -= OnBackRequested;
        }

        if (_topLevel?.InsetsManager is { } insets)
        {
            insets.SafeAreaChanged -= OnSafeAreaChanged;
            if (!_isSystemBarVisible)
            {
                insets.IsSystemBarVisible = true;
                _isSystemBarVisible = true;
            }
        }

        if (_topLevel?.InputPane is { } pane)
        {
            pane.StateChanged -= OnInputPaneChanged;
        }

        _transitionKeyboard = default;
        _portraitSafeArea = default;
        _landscapeSafeArea = default;
        _isSystemBarVisible = true;
        _topLevel = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        AttachViewModel(DataContext as MainViewModel);
        ApplyInsets();
    }

    private void AttachViewModel(MainViewModel? viewModel)
    {
        if (ReferenceEquals(_viewModel, viewModel))
        {
            return;
        }

        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        }

        _viewModel = viewModel;
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is
            nameof(MainViewModel.IsRdpFullscreen) or
            nameof(MainViewModel.IsDialogOpen) or
            nameof(MainViewModel.HasDialogInput) or
            nameof(MainViewModel.IsTablet))
        {
            ApplyInsets();
        }

        if (e.PropertyName == nameof(MainViewModel.IsDialogOpen))
        {
            if (_viewModel is { IsDialogOpen: true, HasDialogInput: true })
            {
                FocusTextInput(DialogPasswordField);
            }
            else if (_viewModel is { IsDialogOpen: false })
            {
                HideSoftInput();
            }
        }
    }

    private void OnBackRequested(object? sender, RoutedEventArgs e)
    {
        if (_viewModel?.CanNavigateBack == true)
        {
            e.Handled = true;
            HideSoftInput();
            _ = _viewModel.BackAsync();
        }
    }

    private void OnSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        _viewModel?.UpdateWidth(e.NewSize.Width);
        ApplyInsets();
    }

    private void OnSafeAreaChanged(object? sender, SafeAreaChangedArgs e)
    {
        ApplyInsets();
    }

    private void OnInputPaneChanged(object? sender, InputPaneStateEventArgs e)
    {
        _transitionKeyboard = e.NewState == InputPaneState.Open ? e.EndRect : default;
        ApplyInsets();
    }

    private void ApplyInsets()
    {
        if (Padding != default)
        {
            Padding = default;
        }

        if (_topLevel?.InsetsManager is not { } insets)
        {
            return;
        }

        var rdpFullscreen = _viewModel?.IsRdpFullscreen == true;
        var systemBarVisible = !rdpFullscreen;
        if (_isSystemBarVisible != systemBarVisible)
        {
            _isSystemBarVisible = systemBarVisible;
            insets.IsSystemBarVisible = systemBarVisible;
        }

        var pane = _topLevel.InputPane;
        var occluded = pane?.OccludedRect ?? default;
        if (pane?.State == InputPaneState.Open && occluded.Height > 0)
        {
            _transitionKeyboard = default;
        }
        else if (pane?.State == InputPaneState.Closed)
        {
            _transitionKeyboard = default;
        }

        var viewWidth = _topLevel.ClientSize.Width > 0
            ? _topLevel.ClientSize.Width
            : Bounds.Width;
        var viewHeight = _topLevel.ClientSize.Height > 0
            ? _topLevel.ClientSize.Height
            : Bounds.Height;
        var paneState = pane?.State ?? InputPaneState.Closed;
        var isKeyboardOpen = paneState == InputPaneState.Open ||
                             occluded.Height > 0 ||
                             _transitionKeyboard.Height > 0;
        ref var cachedSafeArea = ref (viewWidth > viewHeight
            ? ref _landscapeSafeArea
            : ref _portraitSafeArea);
        var padding = StabilizeSafeAreaPadding(
            insets.SafeAreaPadding,
            ref cachedSafeArea,
            systemBarVisible,
            isKeyboardOpen);
        var liveOccluded = OperatingSystem.IsAndroid();
        var isTablet = _viewModel?.IsTablet == true;

        var navInsets = CalculateNavigationInsets(
            padding,
            viewHeight,
            paneState,
            occluded,
            _transitionKeyboard,
            isTablet,
            liveOccluded);
        if (NavigationShell.Margin != navInsets.ShellMargin)
        {
            NavigationShell.Margin = navInsets.ShellMargin;
        }

        if (PageHost.Margin != navInsets.PageMargin)
        {
            PageHost.Margin = navInsets.PageMargin;
        }

        if (BottomNavBar.Padding != navInsets.BottomBarPadding)
        {
            BottomNavBar.Padding = navInsets.BottomBarPadding;
        }

        if (TabletRail.Padding != navInsets.TabletRailPadding)
        {
            TabletRail.Padding = navInsets.TabletRailPadding;
        }

        if (BottomNavBar.IsVisible != navInsets.IsBottomBarVisible)
        {
            BottomNavBar.IsVisible = navInsets.IsBottomBarVisible;
        }

        var workspaceMargin = CalculateRootMargin(
            padding,
            viewHeight,
            paneState,
            occluded,
            _transitionKeyboard,
            rdpFullscreen,
            isDialogOpen: false,
            liveOccluded);
        if (WorkspaceHost.Margin != workspaceMargin)
        {
            WorkspaceHost.Margin = workspaceMargin;
        }

        var keyboard = ResolveKeyboardInset(
            padding.Bottom,
            viewHeight,
            paneState,
            occluded,
            _transitionKeyboard,
            liveOccluded);
        var capsuleSlotVisible = keyboard <= 0;
        if (CapsuleSlot.IsVisible != capsuleSlotVisible)
        {
            CapsuleSlot.IsVisible = capsuleSlotVisible;
        }

        var dialogMargin = new Thickness(
            padding.Left,
            padding.Top,
            padding.Right,
            keyboard > 0 ? keyboard : 0);
        if (DialogSheet.Margin != dialogMargin)
        {
            DialogSheet.Margin = dialogMargin;
        }

        var dialogPadding = new Thickness(
            18,
            10,
            18,
            20 + (keyboard > 0 ? 0 : padding.Bottom));
        if (DialogSheet.Padding != dialogPadding)
        {
            DialogSheet.Padding = dialogPadding;
        }
    }

    internal static Thickness StabilizeSafeAreaPadding(
        Thickness current,
        ref Thickness cached,
        bool systemBarVisible,
        bool isKeyboardOpen = false)
    {
        if (!systemBarVisible)
        {
            return current;
        }

        if (current == default)
        {
            return cached;
        }

        var stabilized = new Thickness(
            current.Left,
            current.Top > 0 ? current.Top : cached.Top,
            current.Right,
            current.Bottom > 0 ? current.Bottom : cached.Bottom);
        if (!isKeyboardOpen)
        {
            cached = stabilized;
        }

        return stabilized;
    }

    private static void OnGlobalTextInputTunnel(object? sender, TextInputEventArgs e)
    {
        if (!string.IsNullOrEmpty(e.Text) && e.Text.Contains('\0', StringComparison.Ordinal))
        {
            var sanitized = MobileInputSanitizer.StripNulls(e.Text);
            e.Text = sanitized;
            if (sanitized.Length == 0)
            {
                e.Handled = true;
            }
        }
    }

    internal static NavigationInsets CalculateNavigationInsets(
        Thickness safeAreaPadding,
        double viewHeight,
        InputPaneState inputPaneState,
        Rect occludedRect,
        Rect transitionRect,
        bool isTablet,
        bool liveOccludedWhenClosed = false)
    {
        var keyboard = ResolveKeyboardInset(
            safeAreaPadding.Bottom,
            viewHeight,
            inputPaneState,
            occludedRect,
            transitionRect,
            liveOccludedWhenClosed);
        if (keyboard > 0)
        {
            return new NavigationInsets(
                ShellMargin: new Thickness(
                    safeAreaPadding.Left,
                    safeAreaPadding.Top,
                    safeAreaPadding.Right,
                    Math.Max(safeAreaPadding.Bottom, keyboard)),
                PageMargin: default,
                BottomBarPadding: new Thickness(6, 4, 6, 8),
                TabletRailPadding: default,
                IsBottomBarVisible: false);
        }

        return new NavigationInsets(
            ShellMargin: new Thickness(
                safeAreaPadding.Left,
                safeAreaPadding.Top,
                safeAreaPadding.Right,
                0),
            PageMargin: isTablet ? new Thickness(0, 0, 0, safeAreaPadding.Bottom) : default,
            BottomBarPadding: new Thickness(6, 4, 6, 8 + safeAreaPadding.Bottom),
            TabletRailPadding: new Thickness(0, 0, 0, safeAreaPadding.Bottom),
            IsBottomBarVisible: !isTablet);
    }

    internal static Thickness CalculateRootMargin(
        Thickness safeAreaPadding,
        double viewHeight,
        InputPaneState inputPaneState,
        Rect occludedRect,
        Rect transitionRect,
        bool isFullscreen,
        bool isDialogOpen = false,
        bool liveOccludedWhenClosed = false)
    {
        if (isFullscreen && !isDialogOpen)
        {
            return default;
        }

        var keyboard = ResolveKeyboardInset(
            safeAreaPadding.Bottom,
            viewHeight,
            inputPaneState,
            occludedRect,
            transitionRect,
            liveOccludedWhenClosed);
        if (isFullscreen)
        {
            return new Thickness(0, 0, 0, keyboard);
        }

        return new Thickness(
            safeAreaPadding.Left,
            safeAreaPadding.Top,
            safeAreaPadding.Right,
            Math.Max(safeAreaPadding.Bottom, keyboard));
    }

    internal static double ResolveKeyboardInset(
        double safeBottom,
        double viewHeight,
        InputPaneState inputPaneState,
        Rect occludedRect,
        Rect transitionRect,
        bool liveOccludedWhenClosed = false)
    {
        var useOccluded = occludedRect.Height > 0 &&
            (inputPaneState == InputPaneState.Open ||
             (liveOccludedWhenClosed && viewHeight > 0 && occludedRect.Top < viewHeight));
        var keyboard = useOccluded
            ? occludedRect
            : transitionRect;
        if (keyboard.Height <= 0)
        {
            return 0;
        }

        if (viewHeight > 0 &&
            keyboard.Top > 0 &&
            keyboard.Top < viewHeight &&
            keyboard.Bottom >= viewHeight - safeBottom - 2)
        {
            return viewHeight - keyboard.Top;
        }

        return keyboard.Height;
    }

    private void OnGlobalPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton is not (MouseButton.Left or MouseButton.None))
        {
            return;
        }

        if (FindTappedTextBox(e.Source as Visual) is not { } textBox ||
            !textBox.IsEffectivelyVisible ||
            !textBox.IsEffectivelyEnabled ||
            textBox.IsReadOnly)
        {
            return;
        }

        if (e.Pointer.Captured is Visual captured &&
            !IsSelfOrDescendantOf(captured, textBox))
        {
            return;
        }

        var point = e.GetPosition(textBox);
        if (!new Rect(textBox.Bounds.Size).Contains(point))
        {
            return;
        }

        FocusTextInput(textBox);
    }

    private static TextBox? FindTappedTextBox(Visual? source)
    {
        for (var current = source; current is not null; current = current.GetVisualParent())
        {
            if (current is Button)
            {
                return null;
            }

            if (current is TextBox textBox)
            {
                return textBox;
            }
        }

        return null;
    }

    private static bool IsSelfOrDescendantOf(Visual candidate, Visual ancestor)
    {
        for (Visual? current = candidate; current is not null; current = current.GetVisualParent())
        {
            if (ReferenceEquals(current, ancestor))
            {
                return true;
            }
        }

        return false;
    }

    private void OnHostsClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel viewModel)
        {
            viewModel.SelectTab(0);
        }
    }

    private void OnSessionsClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel viewModel)
        {
            viewModel.SelectTab(1);
        }
    }

    private void OnAiClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel viewModel)
        {
            viewModel.SelectTab(2);
        }
    }

    private void OnSettingsClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel viewModel)
        {
            viewModel.SelectTab(3);
        }
    }

    private async void OnCapsuleClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel viewModel)
        {
            await viewModel.OpenCapsuleAsync();
        }
    }

    private void OnDialogScrimPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is MainViewModel viewModel)
        {
            HideSoftInput();
            _ = viewModel.CancelDialogAsync();
        }
    }

    private async void OnDialogCancelClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel viewModel)
        {
            HideSoftInput();
            await viewModel.CancelDialogAsync();
        }
    }

    private async void OnDialogSubmitClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel viewModel)
        {
            await viewModel.SubmitDialogAsync();
        }
    }

    private async void OnDialogPasswordKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is MainViewModel viewModel)
        {
            e.Handled = true;
            await viewModel.SubmitDialogAsync();
        }
    }

    private async void OnTrustOnceClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel viewModel)
        {
            await viewModel.TrustHostKeyOnceAsync();
        }
    }
}
