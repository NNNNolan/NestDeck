using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Remote.UI.Models.Launcher;
using Remote.UI.Styles;
using Remote.UI.ViewModels.Launcher;
using TKCode.Arc;
using Arc = TKCode.Arc;

namespace Remote.UI.Views.Launcher;

public partial class QuickLauncherWindow : ArcWindow
{
    private const double PanelWidth = 600;
    private const double PanelMaxHeight = 430;
    private readonly QuickLauncherViewModel _viewModel;
    private bool _closingForCommit;
    private bool _closingForDismiss;

    public QuickLauncherWindow(QuickLauncherViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
        Palette.AttachWindow(this);
        viewModel.CommitRequested += OnCommitRequested;
        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        Opened += OnOpened;
        Deactivated += OnDeactivated;
        Closing += OnClosing;
        Closed += OnClosed;
    }

    public event Action<Guid>? HostCommitted;

    internal void FocusSearch() => HostSearch.Focus();

    internal void PlaceIn(PixelRect workingArea, double scaling)
    {
        var height = workingArea.Height / scaling;
        var top = Math.Max(
            8,
            Math.Min(height * .26, height - PanelMaxHeight - 12));
        Width = Math.Max(1, Math.Min(PanelWidth, workingArea.Width / scaling - 24));
        MaxHeight = Math.Max(1, Math.Min(PanelMaxHeight, height - top - 8));
        WindowStartupLocation = WindowStartupLocation.Manual;
        Position = new PixelPoint(
            workingArea.X + (int)Math.Round((workingArea.Width - Width * scaling) / 2),
            workingArea.Y + (int)Math.Round(top * scaling));
    }

    private async void OnOpened(object? sender, EventArgs e)
    {
        FocusSearch();
        await _viewModel.InitializeAsync();
        Dispatcher.UIThread.Post(BringSelectedIntoView, DispatcherPriority.Background);
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        var action = QuickLauncherKeyRouter.Route(
            e.Key,
            e.KeyModifiers,
            LauncherPreedit.HasPreeditText(HostSearch));
        if (action == QuickLauncherKeyAction.None)
        {
            return;
        }

        e.Handled = true;
        switch (action)
        {
            case QuickLauncherKeyAction.Previous:
                _viewModel.MoveSelection(-1);
                break;
            case QuickLauncherKeyAction.Next:
                _viewModel.MoveSelection(1);
                break;
            case QuickLauncherKeyAction.Commit:
                _viewModel.CommitSelected();
                break;
            case QuickLauncherKeyAction.Cancel:
                Dismiss();
                break;
        }
    }

    private void OnDeactivated(object? sender, EventArgs e)
    {
        if (!_closingForCommit && !_closingForDismiss)
        {
            Dismiss();
        }
    }

    private void Dismiss()
    {
        if (_closingForDismiss || _closingForCommit)
        {
            return;
        }

        _closingForDismiss = true;
        Close();
    }

    private void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        _closingForDismiss = true;
    }

    private void OnCommitRequested(Guid hostId)
    {
        if (_closingForCommit || _closingForDismiss)
        {
            return;
        }

        _closingForCommit = true;
        var committed = HostCommitted;
        Close();
        committed?.Invoke(hostId);
    }

    private void OnResultClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Arc.Button
            {
                DataContext: LauncherHostItemViewModel result
            })
        {
            return;
        }

        _viewModel.SelectResult(result);
        _viewModel.CommitSelected();
    }

    private void OnResultPointerMoved(object? sender, PointerEventArgs e)
    {
        if (sender is Arc.Button
            {
                DataContext: LauncherHostItemViewModel result
            })
        {
            _viewModel.SelectResult(result);
        }
    }

    private void OnResultSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (sender is not Arc.Button
            {
                Content: Grid content
            } button)
        {
            return;
        }

        content.Width = Math.Max(
            0,
            e.NewSize.Width -
            button.Padding.Left -
            button.Padding.Right -
            button.BorderThickness.Left -
            button.BorderThickness.Right);
    }

    private void OnViewModelPropertyChanged(
        object? sender,
        System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(QuickLauncherViewModel.SelectedResult))
        {
            Dispatcher.UIThread.Post(BringSelectedIntoView, DispatcherPriority.Background);
        }
    }

    private void BringSelectedIntoView()
    {
        var selected = _viewModel.SelectedResult;
        if (selected is null)
        {
            return;
        }

        var row = ResultsList
            .GetVisualDescendants()
            .OfType<Arc.Button>()
            .FirstOrDefault(button => ReferenceEquals(button.DataContext, selected));
        row?.BringIntoView();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _viewModel.CommitRequested -= OnCommitRequested;
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        Opened -= OnOpened;
        Deactivated -= OnDeactivated;
        Closing -= OnClosing;
        Closed -= OnClosed;
        HostCommitted = null;
    }
}
