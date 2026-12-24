using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NestDeck.Transfers;

namespace NestDeck.ViewModels.Transfers;

public sealed partial class TransferListViewModel : LocalizedObservableObject, IDisposable
{
    private readonly ITransferQueue? _queue;
    private readonly Dictionary<Guid, TransferItemViewModel> _items = [];
    private int _disposed;

    public TransferListViewModel(ITransferQueue? queue = null)
    {
        _queue = queue;
        ClearFinishedCommand = new RelayCommand(
            ClearFinished,
            () => CanClearFinished);
        if (_queue is not null)
        {
            _queue.TaskChanged += OnTaskChanged;
            Refresh(raiseAdded: false);
        }
    }

    public event EventHandler? TaskAdded;

    public ObservableCollection<TransferItemViewModel> Tasks { get; } = [];

    public bool HasTasks => Tasks.Count > 0;

    public bool HasNoTasks => !HasTasks;

    public bool CanClearFinished =>
        _queue is not null &&
        Tasks.Any(item => item.CanClear);

    public IRelayCommand ClearFinishedCommand { get; }

    internal bool SupportsPause => _queue is IPausableTransferQueue;

    internal void Pause(Guid id) => (_queue as IPausableTransferQueue)?.Pause(id);

    internal void Resume(Guid id) => (_queue as IPausableTransferQueue)?.Resume(id);

    internal void Restart(Guid id) => (_queue as IPausableTransferQueue)?.Restart(id);

    internal void Verify(Guid id) => (_queue as IRecoverableTransferQueue)?.Verify(id);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_queue is not null)
        {
            _queue.TaskChanged -= OnTaskChanged;
        }

        _items.Clear();
    }

    internal void Cancel(Guid transferId)
    {
        if (_queue is not null)
        {
            _queue.Cancel(transferId);
            Refresh(raiseAdded: false);
        }
    }

    internal void ResolveConflict(
        Guid transferId,
        TransferConflictPolicy policy)
    {
        if (_queue is not null)
        {
            _queue.ResolveConflict(transferId, policy);
            Refresh(raiseAdded: false);
        }
    }

    internal void Remove(Guid transferId)
    {
        if (_queue is not null)
        {
            _queue.Remove(transferId);
            Refresh(raiseAdded: false);
        }
    }

    private void ClearFinished()
    {
        if (_queue is null)
        {
            return;
        }

        _queue.ClearFinished();
        Refresh(raiseAdded: false);
    }

    private void OnTaskChanged(
        object? sender,
        TransferTaskChangedEventArgs e)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            Refresh(raiseAdded: e.Change == TransferChangeKind.Added);
            return;
        }

        Dispatcher.UIThread.Post(
            () => Refresh(raiseAdded: true),
            DispatcherPriority.Background);
    }

    private void Refresh(bool raiseAdded)
    {
        if (Volatile.Read(ref _disposed) != 0 || _queue is null)
        {
            return;
        }

        var snapshots = _queue.GetTasks();
        var desired = snapshots
            .Reverse()
            .OrderBy(static snapshot => snapshot.IsFinished)
            .ToArray();
        var desiredIds = desired.Select(snapshot => snapshot.Id).ToHashSet();
        var added = false;

        for (var index = 0; index < desired.Length; index++)
        {
            var snapshot = desired[index];
            if (!_items.TryGetValue(snapshot.Id, out var item))
            {
                item = new TransferItemViewModel(this, snapshot);
                _items.Add(snapshot.Id, item);
                Tasks.Insert(Math.Min(index, Tasks.Count), item);
                added = true;
                continue;
            }

            item.Update(snapshot);
            var currentIndex = Tasks.IndexOf(item);
            if (currentIndex != index)
            {
                Tasks.Move(currentIndex, index);
            }
        }

        foreach (var stale in _items
                     .Where(pair => !desiredIds.Contains(pair.Key))
                     .Select(pair => pair.Value)
                     .ToArray())
        {
            _items.Remove(stale.Id);
            Tasks.Remove(stale);
        }

        OnPropertyChanged(nameof(HasTasks));
        OnPropertyChanged(nameof(HasNoTasks));
        OnPropertyChanged(nameof(CanClearFinished));
        ClearFinishedCommand.NotifyCanExecuteChanged();

        if (added && raiseAdded)
        {
            TaskAdded?.Invoke(this, EventArgs.Empty);
        }
    }
}
