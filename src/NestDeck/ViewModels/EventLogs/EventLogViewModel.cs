using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NestDeck.Core.Events;
using NestDeck.Core.Hosts;
using NestDeck.Services.Hosts;
using NestDeck.Models.EventLogs;
using NestDeck.Resources;

namespace NestDeck.ViewModels.EventLogs;

public sealed partial class EventLogViewModel : LocalizedObservableObject, IDisposable
{
    private readonly IEventLogService _eventLog;
    private readonly HostLibraryService _hostLibrary;
    private readonly TimeProvider _timeProvider;
    private CancellationTokenSource? _queryCancellation;
    private DateOnly _today;
    private bool _hasExplicitRange;
    private int _queryVersion;
    private int _disposed;

    public EventLogViewModel(
        IEventLogService eventLog,
        HostLibraryService hostLibrary,
        TimeProvider timeProvider)
    {
        _eventLog = eventLog ?? throw new ArgumentNullException(nameof(eventLog));
        _hostLibrary = hostLibrary ?? throw new ArgumentNullException(nameof(hostLibrary));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _today = LocalToday();
        SelectedRange = EventLogDateRange.ForDay(Today);
        _eventLog.WriteFailed += OnWriteFailed;
    }

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private bool _hasLoadError;

    [ObservableProperty]
    private bool _hasWriteFailure;

    [ObservableProperty]
    private IReadOnlyList<EventLogRow> _rows = Array.Empty<EventLogRow>();

    [ObservableProperty]
    private int _filterIndex;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RecordCount))]
    private IReadOnlyList<EventLogRow> _visibleRows = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RelatedRows))]
    private EventLogRow? _selectedRow;

    public string RecordCount => Strings.Format("LogCount", VisibleRows.Count);

    public IReadOnlyList<EventLogRow> RelatedRows => SelectedRow?.Entry.HostId is { } hostId
        ? Rows.Where(row => row.Entry.HostId == hostId && row.Id != SelectedRow.Id).Take(2).ToArray()
        : [];

    partial void OnFilterIndexChanged(int value) => ApplyFilter();

    partial void OnRowsChanged(IReadOnlyList<EventLogRow> value) => ApplyFilter();

    private void ApplyFilter()
    {
        VisibleRows = FilterIndex == 0 ? Rows : Rows.Where(row => row.FilterIndex == FilterIndex).ToArray();
        SelectedRow = VisibleRows.FirstOrDefault(row => row.Id == SelectedRow?.Id) ?? VisibleRows.FirstOrDefault();
        OnPropertyChanged(nameof(RelatedRows));
    }

    public DateOnly Today
    {
        get => _today;
        private set
        {
            SetProperty(ref _today, value);
        }
    }

    private EventLogDateRange? _selectedRange;
    private string _searchText = string.Empty;

    public EventLogDateRange? SelectedRange
    {
        get => _selectedRange;
        private set
        {
            if (_selectedRange == value)
            {
                return;
            }

            _selectedRange = value;
            OnPropertyChanged();
        }
    }

    public string SearchText
    {
        get => _searchText;
        private set
        {
            if (string.Equals(_searchText, value, StringComparison.Ordinal))
            {
                return;
            }

            _searchText = value;
            OnPropertyChanged();
        }
    }

    public Task ActivateAsync(CancellationToken cancellationToken = default)
    {
        AdvanceDefaultRangeIfNeeded();
        return RefreshAsync(cancellationToken);
    }

    public Task SetDateRangeAsync(
        EventLogDateRange? range,
        CancellationToken cancellationToken = default)
    {
        if (SelectedRange == range)
        {
            return Task.CompletedTask;
        }

        SelectedRange = range;
        _hasExplicitRange = true;
        return RefreshAsync(cancellationToken);
    }

    public Task SetSearchTextAsync(
        string? searchText,
        CancellationToken cancellationToken = default)
    {
        var normalized = searchText?.Trim() ?? string.Empty;
        if (string.Equals(SearchText, normalized, StringComparison.Ordinal))
        {
            return Task.CompletedTask;
        }

        SearchText = normalized;
        return RefreshAsync(cancellationToken);
    }

    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken);
        var previous = Interlocked.Exchange(
            ref _queryCancellation,
            linked);
        previous?.Cancel();
        var version = Interlocked.Increment(ref _queryVersion);
        IsLoading = true;
        HasLoadError = false;

        try
        {
            var range = SelectedRange;
            var searchText = SearchText;
            var timeZone = _timeProvider.LocalTimeZone;
            var rows = await Task.Run(
                    () => LoadRowsAsync(
                        range,
                        searchText,
                        timeZone,
                        linked.Token),
                    linked.Token)
                .ConfigureAwait(true);
            if (!IsCurrent(version, linked.Token))
            {
                return;
            }

            Rows = rows;
            HasLoadError = false;
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
        }
        catch (EventLogException)
        {
            if (IsCurrent(version, linked.Token))
            {
                Rows = Array.Empty<EventLogRow>();
                HasLoadError = true;
            }
        }
        catch (Exception)
        {
            if (IsCurrent(version, linked.Token))
            {
                Rows = Array.Empty<EventLogRow>();
                HasLoadError = true;
            }
        }
        finally
        {
            var current = Interlocked.CompareExchange(
                ref _queryCancellation,
                null,
                linked);
            if (ReferenceEquals(current, linked) &&
                version == Volatile.Read(ref _queryVersion))
            {
                IsLoading = false;
            }

            linked.Dispose();
        }
    }

    public void CancelPending()
    {
        Interlocked.Increment(ref _queryVersion);
        var current = Interlocked.Exchange(ref _queryCancellation, null);
        current?.Cancel();
        IsLoading = false;
    }

    [RelayCommand]
    private Task RetryAsync()
    {
        return RefreshAsync();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _eventLog.WriteFailed -= OnWriteFailed;
        CancelPending();
    }

    private bool IsCurrent(int version, CancellationToken cancellationToken)
    {
        return !cancellationToken.IsCancellationRequested &&
               Volatile.Read(ref _disposed) == 0 &&
               version == Volatile.Read(ref _queryVersion);
    }

    private async Task<IReadOnlyList<EventLogRow>> LoadRowsAsync(
        EventLogDateRange? range,
        string searchText,
        TimeZoneInfo timeZone,
        CancellationToken cancellationToken)
    {
        var hosts = await _hostLibrary
            .ListAsync(cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var hostNames = hosts.ToDictionary(host => host.Id, host => host.Name);
        var hostIds = ResolveHostFilter(searchText, hosts);
        var query = range is { } dates
            ? EventLogQuery.ForLocalDates(
                dates.FirstDay,
                dates.LastDayInclusive,
                timeZone)
            : new EventLogQuery
            {
                FromUtc = DateTimeOffset.MinValue,
                ToUtcExclusive = DateTimeOffset.MaxValue,
            };
        if (hostIds is not null)
        {
            query = query with { HostIds = hostIds };
        }

        var entries = await _eventLog
            .QueryAsync(query, cancellationToken)
            .ConfigureAwait(false);
        var rows = new List<EventLogRow>(entries.Count);
        foreach (var entry in entries)
        {
            if (entry.OccurredUtc < query.FromUtc ||
                entry.OccurredUtc >= query.ToUtcExclusive)
            {
                continue;
            }

            var resolvedHostName = entry.HostId is { } resolvedHostId &&
                                   hostNames.TryGetValue(
                                       resolvedHostId,
                                       out var name)
                ? name
                : null;
            var localTime = TimeZoneInfo.ConvertTime(entry.OccurredUtc, timeZone);
            var row = new EventLogRow(
                entry,
                localTime.ToString(
                    "yyyy-MM-dd HH:mm:ss",
                    CultureInfo.InvariantCulture),
                resolvedHostName);
            if (EventLogText.Matches(row.SearchText, searchText))
            {
                rows.Add(row);
            }
        }

        return rows;
    }

    private void AdvanceDefaultRangeIfNeeded()
    {
        if (_hasExplicitRange)
        {
            return;
        }

        var today = LocalToday();
        if (Today == today)
        {
            return;
        }

        Today = today;
        SelectedRange = EventLogDateRange.ForDay(today);
    }

    private DateOnly LocalToday()
    {
        return DateOnly.FromDateTime(_timeProvider.GetLocalNow().DateTime);
    }

    private static IReadOnlyCollection<Guid>? ResolveHostFilter(
        string query,
        IReadOnlyList<HostProfile> hosts)
    {
        var terms = EventLogText.Terms(query);
        var hostTerms = terms
            .Where(term => !EventLogText.MatchesEventVocabulary(term))
            .ToArray();
        if (hostTerms.Length == 0)
        {
            return null;
        }

        return hosts
            .Where(host => hostTerms.All(term =>
                host.Name.Contains(term, StringComparison.OrdinalIgnoreCase)))
            .Select(host => host.Id)
            .ToArray();
    }

    private void OnWriteFailed(
        object? sender,
        EventLogWriteFailedEventArgs e)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            ShowWriteFailure();
            return;
        }

        Dispatcher.UIThread.Post(ShowWriteFailure, DispatcherPriority.Background);
    }

    private void ShowWriteFailure()
    {
        if (Volatile.Read(ref _disposed) == 0)
        {
            HasWriteFailure = true;
        }
    }
}
