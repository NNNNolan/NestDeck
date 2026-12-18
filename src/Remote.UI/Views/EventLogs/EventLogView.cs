using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.VisualTree;
using Remote.UI.ViewModels.Workspace;
using Remote.UI.Models.EventLogs;
using Remote.UI.Resources;
using Remote.UI.ViewModels.EventLogs;
using Arc = TKCode.Arc;
using TableToken = TKCode.Arc.DesignTokens.TableTokenKind;

namespace Remote.UI.Views.EventLogs;

public sealed partial class EventLogView : UserControl, IDisposable
{
    private readonly Arc.DateRangePicker _dates;
    private readonly Arc.SearchField _search;
    private readonly Arc.Table _table;
    private readonly Grid _errorPanel;
    private readonly Arc.Alert _errorAlert;
    private readonly Arc.Button _retry;
    private EventLogViewModel? _viewModel;
    private bool _syncing;
    private bool _disposed;

    public EventLogView()
    {
        InitializeComponent();
        SizeChanged += (_, args) => LogInspector.IsVisible = args.NewSize.Width >= 1024;
        _dates = new Arc.DateRangePicker
        {
            Name = "DateRange",
            Label = Strings.Get("EventLogDateRange"),
            IsLabelVisible = false,
            Culture = Strings.Culture,
            FirstDayOfWeek = DayOfWeek.Monday,
            Boundary = this,
            Placeholder = Strings.Get("EventLogAllDates"),
            NoDatesText = Strings.Get("EventLogAllDates"),
            PickEndText = Strings.Get("EventLogPickEnd"),
            ApplyText = Strings.Get("EventLogApply"),
            CancelText = Strings.Get("EventLogCancel"),
            DayCountFormat = Strings.Get("EventLogDayCountOne"),
            DaysCountFormat = Strings.Get("EventLogDayCountOther"),
            PreviousMonthLabel = Strings.Get("EventLogPreviousMonth"),
            NextMonthLabel = Strings.Get("EventLogNextMonth"),
            Presets =
            [
                new(
                    Strings.Get("EventLogPresetToday"),
                    today => new(today, today)),
                new(
                    Strings.Get("EventLogPresetYesterday"),
                    today => new(today.AddDays(-1), today.AddDays(-1))),
                new(
                    Strings.Get("EventLogPresetLast7Days"),
                    today => new(today.AddDays(-6), today)),
                new(
                    Strings.Get("EventLogPresetLast30Days"),
                    today => new(today.AddDays(-29), today)),
            ],
            VerticalAlignment = VerticalAlignment.Center,
        };
        _dates.PropertyChanged += OnDateRangeChanged;

        _search = new Arc.SearchField
        {
            Name = "Search",
            Label = Strings.Get("EventLogSearchLabel"),
            IsLabelVisible = false,
            Placeholder = Strings.Get("EventLogSearchPlaceholder"),
            ClearText = Strings.Get("ClearSearch"),
        };
        _search.TextChanged += OnSearchChanged;

        DateHost.Child = _dates;
        SearchHost.Child = _search;
        _search.Width = 208;
        _search.Size = Arc.ControlSize.Small;

        _table = new Arc.Table
        {
            Name = "EventTable",
            Caption = Strings.Get("EventLogTable"),
            IsSelectable = false,
            EmptyMessage = Strings.Get("EventLogEmpty"),
            LoadingMessage = Strings.Get("EventLogLoading"),
        };
        _table.Bind(
            TemplatedControl.BackgroundProperty,
            new DynamicResourceExtension("Workspace"));
        _table.Resources[TableToken.CompactBreakpoint] = 0d;
        _table.Resources[TableToken.HeaderHeight] = 32d;
        _table.Resources[TableToken.RowHeight] = 46d;
        _table.Resources[TableToken.CellInlinePadding] = 14d;
        AddColumn(
            Strings.Get("EventLogColumnTime"),
            row => row.Timestamp,
            new GridLength(184));
        AddColumn(
            Strings.Get("EventLogColumnEvent"),
            row => row.EventText,
            new GridLength(2, GridUnitType.Star));
        AddColumn(
            Strings.Get("EventLogColumnHost"),
            row => row.HostName,
            GridLength.Star);
        AddColumn(Strings.Get("LogCategory"), row => row.CategoryText, new GridLength(108));
        AddColumn(Strings.Get("LogResult"), row => row.ResultText, new GridLength(90));
        _table.CornerRadius = default;
        _table.FontSize = 11;
        _table.AddHandler(PointerPressedEvent, OnRowPressed, RoutingStrategies.Tunnel);

        _retry = new Arc.Button
        {
            Name = "RetryButton",
            Content = Strings.Get("EventLogRetry"),
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        _retry.Click += (_, _) => _ = RetryAsync();

        _errorAlert = new Arc.Alert
        {
            Tone = Arc.AlertTone.Danger,
            Title = Strings.Get("EventLogLoadErrorTitle"),
            Content = Strings.Get("EventLogLoadError"),
            IsOpen = true,
            IsDismissible = false,
        };
        var errorContent = new StackPanel
        {
            Width = 390,
            Spacing = 12,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                _errorAlert,
                _retry,
            },
        };
        _errorPanel = new Grid
        {
            Name = "LoadError",
            IsVisible = false,
            Children = { errorContent },
        };
        _errorPanel.Bind(
            Panel.BackgroundProperty,
            new DynamicResourceExtension("Canvas"));

        LogBody.Children.Add(_table);
        LogBody.Children.Add(_errorPanel);
        DataContextChanged += OnDataContextChanged;
    }

    private void OnRowPressed(object? sender, PointerPressedEventArgs args)
    {
        if (_viewModel is not null && args.GetCurrentPoint(_table).Properties.IsLeftButtonPressed &&
            TableHit.Find<EventLogRow>(args.Source, _table) is { } row)
        {
            _viewModel.SelectedRow = row;
        }
    }

    private void OnRelated(object? sender, RoutedEventArgs args)
    {
        if (sender is Control { DataContext: EventLogRow row } && _viewModel is not null)
        {
            _viewModel.FilterIndex = 0;
            _viewModel.SelectedRow = row;
        }
    }

    private async void OnClearFilter(object? sender, RoutedEventArgs args)
    {
        if (_viewModel is not null)
        {
            _viewModel.FilterIndex = 0;
            await UpdateSearchAsync(null);
            await UpdateRangeAsync(null);
        }
    }

    private async void OnOpenHost(object? sender, RoutedEventArgs args)
    {
        if (_viewModel?.SelectedRow?.Entry.HostId is { } hostId &&
            TopLevel.GetTopLevel(this)?.DataContext is WorkspaceViewModel workspace)
        {
            await workspace.OpenHostFromLauncherAsync(hostId);
        }
    }

    private async void OnCopy(object? sender, RoutedEventArgs args)
    {
        if (_viewModel?.SelectedRow is not { } row)
        {
            return;
        }
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard
                ?? throw new InvalidOperationException(Strings.Get("HostCopyUnavailable"));
            await clipboard.SetTextAsync(row.RawRecord);
            LogFeedback.Text = Strings.Get("DockerCopied");
        }
        catch (Exception exception)
        {
            LogFeedback.Text = $"{Strings.Get("DockerCopyFailed")} {exception.Message}";
        }
    }

    private async void OnExport(object? sender, RoutedEventArgs args)
    {
        if (TopLevel.GetTopLevel(this) is not { } window || _viewModel?.VisibleRows is not { Count: > 0 } rows)
        {
            return;
        }
        try
        {
            using var file = await window.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = Strings.Get("LogExport"),
                SuggestedFileName = $"Remote-{DateTime.Now:yyyyMMdd-HHmmss}.log"
            });
            if (file is null)
            {
                return;
            }
            await using var stream = await file.OpenWriteAsync();
            if (stream.CanSeek)
            {
                stream.SetLength(0);
            }
            await using var writer = new StreamWriter(stream);
            foreach (var row in rows)
            {
                await writer.WriteLineAsync(row.RawRecord);
                await writer.WriteLineAsync();
            }
            LogFeedback.Text = file.Name;
        }
        catch (Exception exception)
        {
            LogFeedback.Text = $"{Strings.Get("LogExportError")} {exception.Message}";
        }
    }

    public EventLogViewModel? ViewModel => _viewModel;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _dates.PropertyChanged -= OnDateRangeChanged;
        _search.TextChanged -= OnSearchChanged;
        Detach();
    }

    private void ApplyLocalization()
    {
        AutomationProperties.SetName(this, Strings.Get("EventLogTitle"));

        _dates.Label = Strings.Get("EventLogDateRange");
        _dates.Culture = Strings.Culture;
        _dates.Placeholder = Strings.Get("EventLogAllDates");
        _dates.NoDatesText = Strings.Get("EventLogAllDates");
        _dates.PickEndText = Strings.Get("EventLogPickEnd");
        _dates.ApplyText = Strings.Get("EventLogApply");
        _dates.CancelText = Strings.Get("EventLogCancel");
        _dates.DayCountFormat = Strings.Get("EventLogDayCountOne");
        _dates.DaysCountFormat = Strings.Get("EventLogDayCountOther");
        _dates.PreviousMonthLabel = Strings.Get("EventLogPreviousMonth");
        _dates.NextMonthLabel = Strings.Get("EventLogNextMonth");
        _dates.Presets =
        [
            new(
                Strings.Get("EventLogPresetToday"),
                today => new(today, today)),
            new(
                Strings.Get("EventLogPresetYesterday"),
                today => new(today.AddDays(-1), today.AddDays(-1))),
            new(
                Strings.Get("EventLogPresetLast7Days"),
                today => new(today.AddDays(-6), today)),
            new(
                Strings.Get("EventLogPresetLast30Days"),
                today => new(today.AddDays(-29), today)),
        ];

        _search.Label = Strings.Get("EventLogSearchLabel");
        _search.Placeholder = Strings.Get("EventLogSearchPlaceholder");
        _search.ClearText = Strings.Get("ClearSearch");

        _table.Caption = Strings.Get("EventLogTable");
        _table.EmptyMessage = Strings.Get("EventLogEmpty");
        _table.LoadingMessage = Strings.Get("EventLogLoading");
        var columnKeys = new[]
        {
            "EventLogColumnTime",
            "EventLogColumnEvent",
            "EventLogColumnHost",
            "LogCategory",
            "LogResult",
        };
        for (var index = 0;
             index < _table.Columns.Count && index < columnKeys.Length;
             index++)
        {
            _table.Columns[index].Header = Strings.Get(columnKeys[index]);
        }

        _retry.Content = Strings.Get("EventLogRetry");
        _errorAlert.Title = Strings.Get("EventLogLoadErrorTitle");
        _errorAlert.Content = Strings.Get("EventLogLoadError");
        RefreshRows();
    }

    private void RefreshRows()
    {
        if (_viewModel is not null)
        {
            _table.ItemsSource = _viewModel.VisibleRows.ToArray();
            UpdateSelection();
        }
    }

    private void UpdateSelection()
    {
        _table.SelectedItems = _viewModel?.SelectedRow is { } selected ? new[] { selected } : null;
        LogFeedback.Text = _viewModel?.RecordCount;
    }

    private void AddColumn(
        string header,
        Func<EventLogRow, object?> value,
        GridLength width)
    {
        var column = Arc.DataTableColumn.Create<EventLogRow>(header, value);
        column.Width = width;
        column.IsSortable = false;
        _table.Columns.Add(column);
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        var next = DataContext as EventLogViewModel;
        if (ReferenceEquals(next, _viewModel))
        {
            return;
        }

        Detach();
        _viewModel = next;
        Attach();
        ApplyLocalization();
    }

    private void Attach()
    {
        if (_viewModel is null)
        {
            return;
        }

        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _viewModel.RetryCommand.CanExecuteChanged += OnRetryCanExecuteChanged;
        _syncing = true;
        try
        {
            _dates.SelectedRange = _viewModel.SelectedRange is { } range
                ? new Arc.DateRange(
                    range.FirstDay,
                    range.LastDayInclusive)
                : null;
            _search.Text = _viewModel.SearchText;
        }
        finally
        {
            _syncing = false;
        }

        ApplyState();
    }

    private void Detach()
    {
        if (_viewModel is null)
        {
            return;
        }

        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel.RetryCommand.CanExecuteChanged -= OnRetryCanExecuteChanged;
        _table.ItemsSource = null;
        _viewModel = null;
    }

    private void OnViewModelPropertyChanged(
        object? sender,
        PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName))
        {
            ApplyLocalization();
            return;
        }

        switch (e.PropertyName)
        {
            case nameof(EventLogViewModel.VisibleRows):
                RefreshRows();
                break;
            case nameof(EventLogViewModel.SelectedRow):
                UpdateSelection();
                break;
            case nameof(EventLogViewModel.IsLoading):
                _table.IsLoading = _viewModel?.IsLoading == true;
                break;
            case nameof(EventLogViewModel.HasLoadError):
                _errorPanel.IsVisible = _viewModel?.HasLoadError == true;
                break;
            case nameof(EventLogViewModel.SelectedRange):
                SyncSelectedRange();
                break;
            case nameof(EventLogViewModel.SearchText):
                SyncSearchText();
                break;
        }
    }

    private void OnRetryCanExecuteChanged(object? sender, EventArgs e)
    {
        _retry.IsEnabled = _viewModel?.RetryCommand.CanExecute(null) == true;
    }

    private void ApplyState()
    {
        if (_viewModel is null)
        {
            _table.ItemsSource = null;
            _table.IsLoading = false;
            _errorPanel.IsVisible = false;
            return;
        }

        RefreshRows();
        _table.IsLoading = _viewModel.IsLoading;
        _errorPanel.IsVisible = _viewModel.HasLoadError;
        _retry.IsEnabled = _viewModel.RetryCommand.CanExecute(null);
    }

    private void OnDateRangeChanged(
        object? sender,
        AvaloniaPropertyChangedEventArgs e)
    {
        if (_syncing ||
            _viewModel is null ||
            e.Property != Arc.DateRangePicker.SelectedRangeProperty)
        {
            return;
        }

        var selected = _dates.SelectedRange is { } range
            ? new EventLogDateRange(range.Start, range.End)
            : (EventLogDateRange?)null;
        _ = UpdateRangeAsync(selected);
    }

    private async Task UpdateRangeAsync(EventLogDateRange? range)
    {
        if (_viewModel is null)
        {
            return;
        }

        try
        {
            await _viewModel.SetDateRangeAsync(range);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void SyncSelectedRange()
    {
        if (_syncing || _viewModel is null)
        {
            return;
        }

        var range = _viewModel.SelectedRange;
        if (range is null)
        {
            if (_dates.SelectedRange is null)
            {
                return;
            }

            _syncing = true;
            try
            {
                _dates.SelectedRange = null;
            }
            finally
            {
                _syncing = false;
            }

            return;
        }

        if (_dates.SelectedRange is { } current &&
            current.Start == range.Value.FirstDay &&
            current.End == range.Value.LastDayInclusive)
        {
            return;
        }

        _syncing = true;
        try
        {
            _dates.SelectedRange = new Arc.DateRange(
                range.Value.FirstDay,
                range.Value.LastDayInclusive);
        }
        finally
        {
            _syncing = false;
        }
    }

    private void SyncSearchText()
    {
        if (_syncing ||
            _viewModel is null ||
            string.Equals(_search.Text, _viewModel.SearchText, StringComparison.Ordinal))
        {
            return;
        }

        _syncing = true;
        try
        {
            _search.Text = _viewModel.SearchText;
        }
        finally
        {
            _syncing = false;
        }
    }

    private void OnSearchChanged(object? sender, TextChangedEventArgs e)
    {
        if (_syncing || _viewModel is null)
        {
            return;
        }

        _ = UpdateSearchAsync(_search.Text);
    }

    private async Task UpdateSearchAsync(string? searchText)
    {
        if (_viewModel is null)
        {
            return;
        }

        try
        {
            await _viewModel.SetSearchTextAsync(searchText);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task RetryAsync()
    {
        if (_viewModel is null)
        {
            return;
        }

        try
        {
            await _viewModel.RefreshAsync();
        }
        catch (OperationCanceledException)
        {
        }
    }
}
