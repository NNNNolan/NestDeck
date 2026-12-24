using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NestDeck.Core.Connections;
using NestDeck.Core.Hosts;
using NestDeck.Resources;
using NestDeck.Services.Sessions;
using NestDeck.Ssh;
using NestDeck.ViewModels.Hosts;

namespace NestDeck.ViewModels.Sessions;

public sealed partial class SshTunnelsViewModel : LocalizedObservableObject, IAsyncDisposable
{
    private readonly SshSessionRuntime _runtime;
    private readonly Action<string> _notify;
    private readonly Func<HostProfile, SshTunnel, CancellationToken, Task<HostProfile>>? _addTunnel;
    private long _rulesRevision;
    private long? _generation;
    private bool _disposed;

    public SshTunnelsViewModel(
        SshSessionRuntime runtime,
        Action<string> notify,
        Func<HostProfile, SshTunnel, CancellationToken, Task<HostProfile>>? addTunnel = null)
    {
        _runtime = runtime;
        _notify = notify;
        _addTunnel = addTunnel;
        _rulesRevision = runtime.HostSnapshot.Revision;
        foreach (var rule in runtime.HostSnapshot.SshOptions.Tunnels)
        {
            Items.Add(new SshTunnelItemViewModel(runtime, rule, notify));
        }
    }

    public ObservableCollection<SshTunnelItemViewModel> Items { get; } = [];
    public bool CanAdd => _generation.HasValue && _addTunnel is not null && _runtime.HostSnapshot.Revision > 0;
    public bool ShowEmpty => Items.Count == 0 && !IsAdding;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAdding))]
    [NotifyPropertyChangedFor(nameof(ShowEmpty))]
    private SshTunnelEditorViewModel? _draft;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    private string? _error;

    public bool IsAdding => Draft is not null;
    public bool HasError => Error is not null;

    internal async Task ReloadRulesAsync(HostProfile host)
    {
        var connected = _runtime.HostSnapshot;
        if (_disposed || host.Revision <= _rulesRevision || host.Id != connected.Id ||
            !HostIdentityComparer.AreSameEndpoint(connected, host))
        {
            return;
        }

        _rulesRevision = host.Revision;
        var rules = host.SshOptions.Tunnels;
        if (Items.Select(item => item.Rule).SequenceEqual(rules))
        {
            return;
        }

        // Only the tab that added a rule starts it now. Other tabs can start it manually.
        var next = new List<SshTunnelItemViewModel>(rules.Count);
        foreach (var rule in rules)
        {
            var existing = Items.FirstOrDefault(item => rule.UsesSameListener(item.Rule));
            if (existing is not null && existing.TryUpdateRule(rule))
            {
                next.Add(existing);
            }
            else
            {
                next.Add(new SshTunnelItemViewModel(_runtime, rule, _notify, _generation));
            }
        }

        var removed = Items.Except(next).ToArray();
        Items.Clear();
        foreach (var item in next)
        {
            Items.Add(item);
        }

        OnPropertyChanged(nameof(ShowEmpty));
        await Task.WhenAll(removed.Select(item => item.SetConnectionAsync(null)));
    }

    internal void SyncSession(SshSessionState state, long generation)
    {
        var active = state == SshSessionState.Connected ? generation : (long?)null;
        if (_disposed || active == _generation)
        {
            return;
        }

        _generation = active;
        OnPropertyChanged(nameof(CanAdd));
        SaveAndStartCommand.NotifyCanExecuteChanged();
        foreach (var item in Items)
        {
            _ = item.SetConnectionAsync(active);
        }
    }

    [RelayCommand]
    private void ToggleEditor()
    {
        Error = null;
        Draft = IsAdding ? null : new SshTunnelEditorViewModel();
    }

    [RelayCommand(CanExecute = nameof(CanAdd))]
    private async Task SaveAndStartAsync(CancellationToken cancellationToken)
    {
        if (Draft is null || _generation is not { } generation || _addTunnel is null)
        {
            return;
        }

        Error = null;
        SshTunnel rule;
        HostProfile saved;
        try
        {
            rule = Draft.Build();
            saved = await _addTunnel(_runtime.HostSnapshot, rule, cancellationToken);
        }
        catch (HostValidationException exception)
        {
            var issue = exception.Errors[0];
            Error = HostEditorViewModel.DescribeError(issue.Field, issue.Code).Text;
            return;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception)
        {
            Trace.TraceError("Could not save the SSH tunnel. {0}", exception);
            Error = Strings.Get(exception switch
            {
                HostNotFoundException => "HostDeleted",
                HostRevisionConflictException => "SshTunnelSaveConflict",
                _ => "SshTunnelSaveFailed"
            }, Strings.Culture);
            return;
        }

        Draft = null;
        await ReloadRulesAsync(saved);
        if (_generation == generation && Items.SingleOrDefault(item => item.Rule == rule) is { IsRunning: false } added)
        {
            await added.ToggleCommand.ExecuteAsync(null);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        _generation = null;
        SaveAndStartCommand.Cancel();
        if (SaveAndStartCommand.ExecutionTask is { IsCompleted: false } saving)
        {
            await saving;
        }

        await Task.WhenAll(Items.Select(item => item.SetConnectionAsync(null)));
    }
}

public sealed partial class SshTunnelItemViewModel : LocalizedObservableObject
{
    private readonly SshSessionRuntime _runtime;
    private readonly Action<string> _notify;
    private IAsyncDisposable? _listener;
    private Task _pending = Task.CompletedTask;
    private long? _generation;
    private bool _requested;

    internal SshTunnelItemViewModel(SshSessionRuntime runtime, SshTunnel rule, Action<string> notify, long? generation = null)
    {
        _runtime = runtime;
        _notify = notify;
        Rule = rule;
        _generation = generation;
        _requested = rule.AutoStart;
    }

    public SshTunnel Rule { get; private set; }
    public bool HasName => !string.IsNullOrWhiteSpace(Rule.Name);
    public string Title => HasName ? Rule.Name : Kind;
    public string Kind => Strings.Get(Rule.Kind switch
    {
        SshTunnelKind.Local => "SshTunnelLocal",
        SshTunnelKind.Remote => "SshTunnelRemote",
        SshTunnelKind.Dynamic => "SshTunnelDynamic",
        _ => throw new InvalidOperationException("Unknown SSH tunnel type.")
    }, Strings.Culture);

    public string Address => NetworkEndpoint.Create(Rule.BindAddress, Rule.BindPort).Authority;
    public string Route => Rule.Kind == SshTunnelKind.Dynamic
        ? $"socks5://{Address}"
        : $"{Address} → {NetworkEndpoint.Create(Rule.TargetHost, Rule.TargetPort).Authority}";

    [ObservableProperty] private bool _isBusy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Status))]
    [NotifyPropertyChangedFor(nameof(ActionLabel))]
    private bool _isRunning;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Status))]
    [NotifyPropertyChangedFor(nameof(HasError))]
    private string? _errorKey;

    public bool HasError => ErrorKey is not null;
    public string ActionLabel => Strings.Get(IsRunning ? "SshTunnelStop" : "SshTunnelStart", Strings.Culture);
    public string Status => Strings.Get(ErrorKey ?? (IsRunning ? "SshTunnelRunning" : "SshTunnelStopped"), Strings.Culture);

    internal bool TryUpdateRule(SshTunnel rule)
    {
        if (Rule with { Name = rule.Name, AutoStart = rule.AutoStart } != rule)
        {
            return false;
        }

        // Changing the next connection's startup policy must not interrupt a live forward.
        if (Rule.AutoStart != rule.AutoStart)
        {
            _requested = rule.AutoStart;
        }

        Rule = rule;
        OnPropertyChanged(nameof(Rule));
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(HasName));
        return true;
    }

    [RelayCommand]
    private Task ToggleAsync()
    {
        if (IsBusy || _generation is null)
        {
            return Task.CompletedTask;
        }

        _requested = !IsRunning;
        return SetConnectionAsync(_generation);
    }

    internal Task SetConnectionAsync(long? generation)
    {
        _generation = generation;
        // A reconnect may arrive while a remote listener is still being canceled.
        return _pending = ApplyAsync(_pending, generation);
    }

    private async Task ApplyAsync(Task previous, long? generation)
    {
        await previous;
        if (generation != _generation)
        {
            return;
        }

        IsBusy = true;
        ErrorKey = null;
        try
        {
            if (_listener is not null)
            {
                await _listener.DisposeAsync();
                _listener = null;
                IsRunning = false;
            }

            if (!_requested || generation is null || _generation != generation)
            {
                return;
            }

            IAsyncDisposable? listener = null;
            listener = await _runtime.OpenTunnelAsync(generation.Value, Rule, () => Dispatcher.UIThread.Post(() =>
            {
                if (listener is not null && ReferenceEquals(listener, _listener))
                {
                    _notify($"{Address}  {Strings.Get("SshTunnelTargetFailed", Strings.Culture)}");
                }
            }), CancellationToken.None);
            _listener = listener;
            IsRunning = true;
        }
        catch (OperationCanceledException)
        {
            ErrorKey = "SshTunnelLost";
        }
        catch (Exception error)
        {
            ErrorKey = error switch
            {
                SshTunnelListenException when Rule.Kind == SshTunnelKind.Remote => "SshTunnelRejected",
                SshTunnelListenException => "SshTunnelPortBusy",
                TimeoutException => "SshTunnelTimeout",
                ArgumentException => "SshTunnelInvalid",
                _ => "SshTunnelFailed"
            };
            if (_generation == generation)
            {
                _notify($"{Address}  {Status}");
            }
        }
        finally
        {
            IsBusy = false;
        }
    }
}
