using Remote.UI.Styles;
using System.ComponentModel;
using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Remote.UI.Models.EventLogs;
using Remote.UI.Resources;
using Remote.UI.ViewModels.EventLogs;
using Arc = TKCode.Arc;
using TableToken = TKCode.Arc.DesignTokens.TableTokenKind;

namespace Remote.UI.Views.EventLogs;

public sealed class EventLogView : UserControl, IDisposable
{
    private readonly Grid _header;
    private readonly TextBlock _title;
    private readonly Arc.DateRangePicker _dates;
    private readonly Arc.SearchField _search;
    private readonly Grid _body;
    private readonly Arc.Table _table;
    private readonly Grid _errorPanel;
    private readonly Arc.Alert _errorAlert;
    private readonly Arc.Button _retry;
    private EventLogViewModel? _viewModel;
    private bool _syncing;
    private bool _disposed;

    public EventLogView()
    {
        _title = new TextBlock
        {
            Text = Strings.Get("EventLogTitle"),
            [!TextBlock.FontSizeProperty] = Palette.UiFontSize(25),
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _title.Name = "LogsTitle";
        _title.Bind(
            TextBlock.ForegroundProperty,
            new DynamicResourceExtension("Ink"));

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

        _header = new Grid
        {
            Name = "LogsHeader",
            ColumnDefinitions =
            {
                new ColumnDefinition(GridLength.Star),
                new ColumnDefinition(GridLength.Auto),
                new ColumnDefinition(GridLength.Star) { MaxWidth = 336 },
            },
            ColumnSpacing = 12,
        };
        Grid.SetColumn(_dates, 1);
        Grid.SetColumn(_search, 2);
        _header.Children.Add(_title);
        _header.Children.Add(_dates);
        _header.Children.Add(_search);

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
            new DynamicResourceExtension("Panel"));
        _table.Resources[TableToken.CompactBreakpoint] = 0d;
        _table.Resources[TableToken.HeaderHeight] = 32d;
        _table.Resources[TableToken.RowHeight] = 34d;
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
        AddColumn(
            Strings.Get("EventLogColumnProtocol"),
            row => row.ProtocolText,
            new GridLength(88));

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

        _body = new Grid { Children = { _table, _errorPanel } };

        var root = new Grid
        {
            Margin = new Thickness(20, 16, 20, 14),
            RowDefinitions = new RowDefinitions("Auto,*"),
            RowSpacing = 12,
            Children = { _header, _body },
        };
        Grid.SetRow(_body, 1);
        AutomationProperties.SetName(this, Strings.Get("EventLogTitle"));
        Content = root;
        DataContextChanged += OnDataContextChanged;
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
        _title.Text = Strings.Get("EventLogTitle");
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
            "EventLogColumnProtocol",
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
            _table.ItemsSource = _viewModel.Rows.ToArray();
        }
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
            case nameof(EventLogViewModel.Rows):
                _table.ItemsSource = _viewModel?.Rows;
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

        _table.ItemsSource = _viewModel.Rows;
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
