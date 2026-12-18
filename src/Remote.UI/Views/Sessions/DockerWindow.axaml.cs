using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Remote.UI.Models.Sessions;
using Remote.UI.Resources;
using Remote.UI.Styles;
using Remote.UI.ViewModels.Sessions;
using Remote.Services.Sessions;
using TKCode.Arc;

namespace Remote.UI.Views.Sessions;

public partial class DockerWindow : ArcWindow
{
    internal static Geometry TitleIconGeometry { get; } = Geometry.Parse(
        "M21.81 10.25c-.06-.04-.56-.43-1.64-.43c-.28 0-.56.03-.84.08c-.21-1.4-1.38-2.11-1.43-2.14l-.29-.17l-.18.27c-.24.36-.43.77-.51 1.19c-.2.8-.08 1.56.33 2.21c-.49.28-1.29.35-1.46.35H2.62c-.34 0-.62.28-.62.63c0 1.15.18 2.3.58 3.38c.45 1.19 1.13 2.07 2 2.61c.98.6 2.59.94 4.42.94c.79 0 1.61-.07 2.42-.22c1.12-.2 2.2-.59 3.19-1.16A8.3 8.3 0 0 0 16.78 16c1.05-1.17 1.67-2.5 2.12-3.65h.19c1.14 0 1.85-.46 2.24-.85c.26-.24.45-.53.59-.87l.08-.24z M3.69 9.34h2.08v1.9H3.69z M6.12 9.34H8.2v1.9H6.12z M8.6 9.34h2.07v1.9H8.6z M11.04 9.34h2.07v1.9h-2.07z M13.5 9.34h2.07v1.9H13.5z M6.12 7.09H8.2V9H6.12z M8.6 7.09h2.07V9H8.6z M11.04 7.09h2.07V9h-2.07z M11.04 4.83h2.07v1.89h-2.07z");

    private readonly Dictionary<
        (string ContainerId, DockerChildKind Kind),
        ArcWindow> _children = [];
    private readonly Func<DockerContainerRow, Task<bool>>? _confirmDelete;
    private bool _deleteConfirmationOpen;
    private bool _isWindowOpen;
    private long _windowOpenRevision;

    public DockerWindow(SshDockerListViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ViewModel = viewModel;
        InitializeComponent();
        DockerTitleIcon.Data = TitleIconGeometry;
        DataContext = viewModel;
        Palette.AttachWindow(this);
        ConfigureTable();
        SizeChanged += (_, args) =>
        {
            Inspector.IsVisible = args.NewSize.Width >= 1000;
            Summary.IsVisible = args.NewSize.Height >= 460;
        };
        DockerTable.RowActivated += OnRowActivated;
        ViewModel.SessionInvalidated += OnSessionInvalidated;
        ViewModel.ContainersRefreshed += OnContainersRefreshed;
        Opened += OnOpened;
        Closing += OnClosing;
        Closed += OnClosed;
        Strings.CultureChanged += OnCultureChanged;
    }

    internal DockerWindow(
        SshDockerListViewModel viewModel,
        Func<DockerContainerRow, Task<bool>> confirmDelete)
        : this(viewModel)
    {
        ArgumentNullException.ThrowIfNull(confirmDelete);
        _confirmDelete = confirmDelete;
    }

    internal SshDockerListViewModel ViewModel { get; }

    internal IReadOnlyCollection<ArcWindow> ChildWindows =>
        _children.Values.ToArray();

    internal bool IsDeleteConfirmationOpen =>
        _deleteConfirmationOpen;

    internal async Task LoadAsync()
    {
        try
        {
            await ViewModel.OpenWindowAsync();
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception)
        {
            ViewModel.ShowFailure();
        }
    }

    protected override void OnKeyDown(KeyEventArgs args)
    {
        base.OnKeyDown(args);
        if (!args.Handled && args.Key == Key.Escape && !_deleteConfirmationOpen)
        {
            args.Handled = true;
            Close();
        }
    }

    private async void OnRefreshClick(object? sender, Avalonia.Interactivity.RoutedEventArgs args)
    {
        if (!_deleteConfirmationOpen && !ViewModel.IsActionRunning && !ViewModel.IsLoading)
        {
            await LoadAsync();
            await RefreshChildWindowsAsync();
        }
    }

    private void OnRowActivated(
        object? sender,
        TreeTableRowEventArgs e)
    {
        if (e.Item is not DockerContainerRow row)
        {
            return;
        }

        ViewModel.SelectedKeys = [row.Id];
        ViewModel.MarkAiContainerSelection();
        DockerTable.SelectedKeys = [row.Id];
    }

    private async void OnDetailsClick(
        object? sender,
        Avalonia.Interactivity.RoutedEventArgs e)
    {
        await OpenChildWindowAsync(DockerChildKind.Details);
    }

    private async void OnLogsClick(
        object? sender,
        Avalonia.Interactivity.RoutedEventArgs e)
    {
        await OpenChildWindowAsync(DockerChildKind.Logs);
    }

    private async void OnEnterClick(
        object? sender,
        Avalonia.Interactivity.RoutedEventArgs e)
    {
        await OpenChildWindowAsync(DockerChildKind.Terminal);
    }

    private async void OnStartClick(
        object? sender,
        Avalonia.Interactivity.RoutedEventArgs e)
    {
        await RunSelectedActionAsync(SshDockerContainerAction.Start);
    }

    private async void OnStopClick(
        object? sender,
        Avalonia.Interactivity.RoutedEventArgs e)
    {
        await RunSelectedActionAsync(SshDockerContainerAction.Stop);
    }

    private async void OnRestartClick(
        object? sender,
        Avalonia.Interactivity.RoutedEventArgs e)
    {
        await RunSelectedActionAsync(SshDockerContainerAction.Restart);
    }

    private async void OnDeleteClick(
        object? sender,
        Avalonia.Interactivity.RoutedEventArgs e)
    {
        await RunDeleteConfirmationAsync();
    }

    internal async Task RunDeleteConfirmationAsync()
    {
        if (_deleteConfirmationOpen ||
            !_isWindowOpen ||
            ViewModel.SelectedContainer is not { } container)
        {
            return;
        }

        var confirmation = new DeleteConfirmation(
            container,
            container.Id,
            ViewModel.Generation,
            _windowOpenRevision);
        _deleteConfirmationOpen = true;
        try
        {
            var approved = _confirmDelete is null
                ? await Dialog.ConfirmAsync(
                    this,
                    DeleteConfirmationTitle(container),
                    DeleteConfirmationImpact(container),
                    Strings.Get("DockerDelete"),
                    Strings.Get("Cancel"),
                    true)
                : await _confirmDelete(container);
            if (!approved ||
                !CanApplyConfirmedDelete(confirmation))
            {
                return;
            }

            await ViewModel.RunContainerActionAsync(
                confirmation.Container,
                SshDockerContainerAction.Delete);
        }
        finally
        {
            _deleteConfirmationOpen = false;
        }
    }

    private bool CanApplyConfirmedDelete(
        DeleteConfirmation confirmation)
    {
        if (!_isWindowOpen ||
            !IsVisible ||
            _windowOpenRevision != confirmation.WindowOpenRevision ||
            ViewModel.Generation != confirmation.Generation)
        {
            return false;
        }

        var current = ViewModel.Containers.FirstOrDefault(container =>
            string.Equals(
                container.Id,
                confirmation.ContainerId,
                StringComparison.Ordinal));
        return ReferenceEquals(current, confirmation.Container) &&
            ReferenceEquals(ViewModel.SelectedContainer, current) &&
            ViewModel.CanDelete;
    }

    private readonly record struct DeleteConfirmation(
        DockerContainerRow Container,
        string ContainerId,
        long Generation,
        long WindowOpenRevision);

    internal static string DeleteConfirmationTitle(
        DockerContainerRow container)
    {
        ArgumentNullException.ThrowIfNull(container);
        return Strings.Format("DockerDeleteTitle", container.Name);
    }

    internal static string DeleteConfirmationImpact(
        DockerContainerRow container)
    {
        ArgumentNullException.ThrowIfNull(container);
        return Strings.Format("DockerDeleteImpact", container.Name);
    }

    private async Task RunSelectedActionAsync(
        SshDockerContainerAction action)
    {
        if (ViewModel.SelectedContainer is not { } container)
        {
            return;
        }

        if (action is SshDockerContainerAction.Stop or SshDockerContainerAction.Restart &&
            _children.TryGetValue((container.Id, DockerChildKind.Terminal), out var terminal))
        {
            terminal.Close();
        }

        await ViewModel.RunContainerActionAsync(container, action);
    }

    private async Task OpenChildWindowAsync(DockerChildKind kind)
    {
        var canOpen = kind switch
        {
            DockerChildKind.Details => ViewModel.CanOpenDockerDetails,
            DockerChildKind.Logs => ViewModel.CanOpenDockerLogs,
            DockerChildKind.Terminal => ViewModel.CanOpenDockerTerminal,
            _ => false,
        };
        if (!canOpen ||
            ViewModel.SelectedContainer is not { } container)
        {
            return;
        }

        var key = (container.Id, kind);
        if (_children.TryGetValue(key, out var open))
        {
            Activate(open);
            return;
        }

        ArcWindow child;
        Func<Task> load;
        switch (kind)
        {
            case DockerChildKind.Details:
                var details = new DockerDetailsWindow(
                    ViewModel.CreateDockerDetailsViewModel(container));
                child = details;
                load = details.LoadAsync;
                break;
            case DockerChildKind.Logs:
                var logs = new DockerLogsWindow(
                    ViewModel.CreateDockerLogsViewModel(container));
                child = logs;
                load = logs.LoadAsync;
                break;
            case DockerChildKind.Terminal:
                var terminal = new DockerShellWindow(ViewModel, container);
                child = terminal;
                load = terminal.LoadAsync;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind));
        }

        _children.Add(key, child);
        child.Closed += OnChildClosed;
        child.Show(this);
        child.Activate();
        await load();
    }

    private static void Activate(ArcWindow window)
    {
        if (window.WindowState == WindowState.Minimized)
        {
            window.WindowState = WindowState.Normal;
        }

        window.Activate();
    }

    private void OnSessionInvalidated(
        object? sender,
        EventArgs e)
    {
        CloseChildWindows();
    }

    private async void OnContainersRefreshed(
        object? sender,
        EventArgs e)
    {
        try
        {
            await RefreshChildWindowsAsync();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task RefreshChildWindowsAsync()
    {
        foreach (var pair in _children.ToArray())
        {
            var container = ViewModel.Containers.FirstOrDefault(
                candidate => string.Equals(
                    candidate.Id,
                    pair.Key.ContainerId,
                    StringComparison.Ordinal));
            if (container is null)
            {
                pair.Value.Close();
                continue;
            }

            switch (pair.Value)
            {
                case DockerDetailsWindow details:
                    details.ViewModel.UpdateContainer(container);
                    await details.ViewModel.RefreshAsync();
                    break;
                case DockerLogsWindow logs:
                    logs.ViewModel.UpdateContainer(container);
                    await logs.ViewModel.RefreshAsync();
                    break;
                case DockerShellWindow terminal when !container.IsRunning:
                    terminal.Close();
                    break;
            }
        }
    }

    private void OnChildClosed(
        object? sender,
        EventArgs e)
    {
        if (sender is not ArcWindow child)
        {
            return;
        }

        child.Closed -= OnChildClosed;
        var keys = _children
            .Where(pair => ReferenceEquals(pair.Value, child))
            .Select(pair => pair.Key)
            .ToArray();
        foreach (var key in keys)
        {
            _children.Remove(key);
        }
    }

    private void CloseChildWindows()
    {
        foreach (var child in _children.Values.ToArray())
        {
            child.Close();
        }

        _children.Clear();
    }

    private void OnClosing(
        object? sender,
        WindowClosingEventArgs e)
    {
        _isWindowOpen = false;
        _windowOpenRevision++;
        ViewModel.CloseWindow();
        CloseChildWindows();
    }

    private void OnOpened(
        object? sender,
        EventArgs e)
    {
        _isWindowOpen = true;
        _windowOpenRevision++;
    }

    private void OnClosed(
        object? sender,
        EventArgs e)
    {
        Opened -= OnOpened;
        ViewModel.SessionInvalidated -= OnSessionInvalidated;
        ViewModel.ContainersRefreshed -= OnContainersRefreshed;
        Strings.CultureChanged -= OnCultureChanged;
        ViewModel.CloseWindow();
        CloseChildWindows();
    }

    private void OnCultureChanged(object? sender, EventArgs e)
    {
        var keys = new[]
        {
            "DockerNameColumn",
            "DockerStateColumn",
            "DockerImageColumn",
            "DockerPortsColumn",
            "DockerCpu",
            "DockerMemory",
        };
        for (var index = 0;
             index < DockerTable.Columns.Count && index < keys.Length;
             index++)
        {
            DockerTable.Columns[index].Header =
                Strings.Get(keys[index]);
        }
    }

    private void ConfigureTable()
    {
        DockerTable.KeySelector = row =>
            ((DockerContainerRow)row).Id;
        DockerTable.RowLabelSelector = row =>
            ((DockerContainerRow)row).Name;
        DockerTable.Columns.Add(Column(
            Strings.Get("DockerNameColumn"),
            "name",
            new GridLength(1.25, GridUnitType.Star),
            row => row.Name));
        var state = Column(
            Strings.Get("DockerStateColumn"),
            "state",
            new GridLength(95),
            row => row.StateText);
        state.CellTemplate = new FuncDataTemplate<DockerContainerRow>(
            static (row, _) => row is null ? null : StateBadge(row));
        DockerTable.Columns.Add(state);
        DockerTable.Columns.Add(Column(
            Strings.Get("DockerImageColumn"),
            "image",
            new GridLength(1.55, GridUnitType.Star),
            row => row.Image));
        DockerTable.Columns.Add(Column(
            Strings.Get("DockerPortsColumn"),
            "ports",
            new GridLength(1.1, GridUnitType.Star),
            row => row.PortsText));
        AddUsageColumn("DockerCpu", nameof(DockerContainerRow.CpuText), 75);
        AddUsageColumn("DockerMemory", nameof(DockerContainerRow.MemoryText), 90);
    }

    private void AddUsageColumn(string label, string property, double width)
    {
        var column = Column(Strings.Get(label), property, new GridLength(width), row =>
            property == nameof(DockerContainerRow.CpuText) ? row.CpuText : row.MemoryText);
        column.CellTemplate = new FuncDataTemplate<DockerContainerRow>((row, _) =>
        {
            var text = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
            text.Bind(TextBlock.TextProperty, new Binding(property) { Source = row });
            return text;
        });
        DockerTable.Columns.Add(column);
    }

    private static TreeTableColumn Column(
        string header,
        string key,
        GridLength width,
        Func<DockerContainerRow, object?> value)
    {
        return new TreeTableColumn
        {
            Header = header,
            Key = key,
            Width = width,
            IsSortable = false,
            ValueSelector = row => value((DockerContainerRow)row),
        };
    }

    private static Control StateBadge(DockerContainerRow row)
    {
        var label = row.StateText;
        var badge = new Badge
        {
            Content = label,
            Tone = row.StateTone,
            Size = BadgeSize.Small,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
        };
        badge.Bind(
            ContentControl.ContentProperty,
            new Binding(nameof(DockerContainerRow.StateText))
            {
                Source = row
            });
        badge.Bind(
            AutomationProperties.NameProperty,
            new Binding(nameof(DockerContainerRow.StateText))
            {
                Source = row
            });
        return badge;
    }

    private enum DockerChildKind
    {
        Details,
        Logs,
        Terminal,
    }
}
