using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Remote.Core.Hosts;
using Remote.Services.Hosts;
using Remote.UI.Models.Launcher;
using Remote.UI.Resources;

namespace Remote.UI.ViewModels.Launcher;

public sealed partial class QuickLauncherViewModel : LocalizedObservableObject
{
    private readonly HostLibraryService _service;
    private IReadOnlyList<HostProfile> _allHosts = Array.Empty<HostProfile>();
    private int _loadVersion;

    public QuickLauncherViewModel(HostLibraryService service)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
    }

    public event Action<Guid>? CommitRequested;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasResults))]
    [NotifyPropertyChangedFor(nameof(HasMultipleResults))]
    [NotifyPropertyChangedFor(nameof(ShowEmptyState))]
    [NotifyPropertyChangedFor(nameof(IsHeadingVisible))]
    [NotifyPropertyChangedFor(nameof(Heading))]
    [NotifyPropertyChangedFor(nameof(EmptyTitle))]
    private IReadOnlyList<LauncherHostItemViewModel> _results =
        Array.Empty<LauncherHostItemViewModel>();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Heading))]
    private string _query = string.Empty;

    [ObservableProperty]
    private LauncherHostItemViewModel? _selectedResult;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEmptyState))]
    [NotifyPropertyChangedFor(nameof(EmptyTitle))]
    private bool _isLoaded;

    private LocalizedMessage? _errorMessage;
    private LocalizedMessage? _notice;

    public string? ErrorMessage => _errorMessage?.Text;

    public string? Notice => _notice?.Text;

    public bool HasResults => Results.Count > 0;

    public bool HasMultipleResults => Results.Count > 1;

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);

    public bool HasNotice => !string.IsNullOrWhiteSpace(Notice);

    public bool ShowEmptyState =>
        IsLoaded && !HasError && !HasResults;

    public bool IsHeadingVisible => HasResults;

    public string Heading
    {
        get
        {
            if (Query.Trim().Length > 0)
            {
                return Strings.Get("QuickLauncherResultsHeading");
            }

            return _allHosts.Any(host => host.LastConnectedUtc.HasValue)
                ? Strings.Get("QuickLauncherRecentHeading")
                : Strings.Get("QuickLauncherAllHostsHeading");
        }
    }

    public string EmptyTitle => _allHosts.Count == 0
        ? Strings.Get("QuickLauncherNoHosts")
        : Strings.Get("QuickLauncherNoMatches");

    public async Task InitializeAsync()
    {
        var version = Interlocked.Increment(ref _loadVersion);
        try
        {
            var hosts = await Task.Run(() => _service.ListAsync()).ConfigureAwait(false);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (version != Volatile.Read(ref _loadVersion))
                {
                    return;
                }

                _allHosts = hosts;
                SetErrorMessage(null);
                SetNotice(null);
                IsLoaded = true;
                Rebuild();
            });
        }
        catch (Exception)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (version != Volatile.Read(ref _loadVersion))
                {
                    return;
                }

                _allHosts = Array.Empty<HostProfile>();
                Results = Array.Empty<LauncherHostItemViewModel>();
                SelectedResult = null;
                SetErrorMessage(
                    new LocalizedMessage("QuickLauncherLoadError"));
                SetNotice(null);
                IsLoaded = true;
            });
        }
    }

    public void SelectResult(LauncherHostItemViewModel result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (Results.Contains(result))
        {
            SelectedResult = result;
        }
    }

    public void MoveSelection(int offset)
    {
        if (offset == 0 || Results.Count == 0)
        {
            return;
        }

        var current = -1;
        if (SelectedResult is not null)
        {
            for (var index = 0; index < Results.Count; index++)
            {
                if (ReferenceEquals(Results[index], SelectedResult))
                {
                    current = index;
                    break;
                }
            }
        }

        var next = (current + offset + Results.Count) % Results.Count;
        SelectedResult = Results[next];
    }

    public void CommitSelected()
    {
        if (SelectedResult is null)
        {
            return;
        }

        if (!SelectedResult.CanOpen)
        {
            SetNotice(new LocalizedMessage("RdpUnavailable"));
            return;
        }

        CommitRequested?.Invoke(SelectedResult.HostId);
    }

    partial void OnQueryChanged(string value)
    {
        SetNotice(null);
        Rebuild();
    }

    partial void OnSelectedResultChanged(
        LauncherHostItemViewModel? oldValue,
        LauncherHostItemViewModel? newValue)
    {
        if (oldValue is not null)
        {
            oldValue.IsSelected = false;
        }

        if (newValue is not null)
        {
            newValue.IsSelected = true;
        }

        SetNotice(null);
    }

    protected override void RefreshLocalizedProperties()
    {
        OnPropertyChanged(nameof(Heading));
        OnPropertyChanged(nameof(EmptyTitle));
        OnPropertyChanged(nameof(ErrorMessage));
        OnPropertyChanged(nameof(HasError));
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(Notice));
        OnPropertyChanged(nameof(HasNotice));
    }

    private void SetErrorMessage(LocalizedMessage? message)
    {
        _errorMessage = message;
        OnPropertyChanged(nameof(ErrorMessage));
        OnPropertyChanged(nameof(HasError));
        OnPropertyChanged(nameof(ShowEmptyState));
    }

    private void SetNotice(LocalizedMessage? message)
    {
        _notice = message;
        OnPropertyChanged(nameof(Notice));
        OnPropertyChanged(nameof(HasNotice));
    }

    private void Rebuild()
    {
        var selected = LauncherHostSearch
            .Select(_allHosts, Query)
            .Select(host => new LauncherHostItemViewModel(host))
            .ToArray();
        Results = selected;
        SelectedResult = selected.FirstOrDefault();
    }
}
