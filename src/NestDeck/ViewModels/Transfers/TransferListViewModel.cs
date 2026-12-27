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
    private readonly Action _flushChanges;
    private readonly object _pendingGate = new();
    private TransferTaskChangedEventArgs? _pendingChange;
    private bool _refreshRequired;
    private int _disposed;

    public TransferListViewModel(ITransferQueue? queue = null)
    {
        _queue = queue;
        _flushChanges = FlushChanges;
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

    internal void Cancel(Guid transferId) => _queue?.Cancel(transferId);

    internal void ResolveConflict(
        Guid transferId,
        TransferConflictPolicy policy) => _queue?.ResolveConflict(transferId, policy);

    internal void Remove(Guid transferId) => _queue?.Remove(transferId);

    private void ClearFinished() => _queue?.ClearFinished();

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
            ApplyChange(e);
            return;
        }

        lock (_pendingGate)
        {
            if (_pendingChange is { } previous)
            {
                // Only pure progress may overwrite progress. State changes must read the current task.
                if (previous.Id != e.Id || previous.Change != TransferChangeKind.Updated ||
                    e.Change != TransferChangeKind.Updated)
                {
                    _refreshRequired = true;
                }
                else if (previous.IsProgress)
                {
                    _pendingChange = e;
                }
                return;
            }

            _pendingChange = e;
        }
        Dispatcher.UIThread.Post(_flushChanges, DispatcherPriority.Background);
    }

    private void FlushChanges()
    {
        TransferTaskChangedEventArgs change;
        bool refresh;
        lock (_pendingGate)
        {
            change = _pendingChange!.Value;
            refresh = _refreshRequired;
            _pendingChange = null;
            _refreshRequired = false;
        }

        if (refresh)
        {
            Refresh(raiseAdded: true);
            return;
        }

        ApplyChange(change);
    }

    private void ApplyChange(TransferTaskChangedEventArgs change)
    {
        if (_queue is null || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _items.TryGetValue(change.Id, out var item);
        if (change.ProgressBytes is { } bytes)
        {
            item?.ApplyProgress(bytes);
            return;
        }

        if (change.Change != TransferChangeKind.Updated)
        {
            // Batch additions and removals are visible together on the first event.
            var adding = change.Change == TransferChangeKind.Added;
            if (adding ? item is null : item is not null)
            {
                Refresh(raiseAdded: adding);
            }
            return;
        }

        // Directory state can affect the resume commands of all its children.
        if (item is null || change.Task.EntryKind == TransferEntryKind.Directory ||
            _queue.GetTask(change.Id) is not { } current)
        {
            Refresh(raiseAdded: true);
            return;
        }

        var move = item.IsFinished != current.IsFinished;
        var couldClear = item.CanClear;
        item.Update(current);
        if (move)
        {
            var target = 0;
            foreach (var other in Tasks)
            {
                if (other.IsFinished == item.IsFinished ? other.QueueIndex > item.QueueIndex : item.IsFinished)
                {
                    target++;
                }
            }

            if (Tasks[target] != item)
            {
                Tasks.Move(Tasks.IndexOf(item), target);
            }
        }

        if (couldClear != item.CanClear)
        {
            OnPropertyChanged(nameof(CanClearFinished));
            ClearFinishedCommand.NotifyCanExecuteChanged();
        }
    }

    private void Refresh(bool raiseAdded)
    {
        if (Volatile.Read(ref _disposed) != 0 || _queue is null)
        {
            return;
        }

        var snapshots = _queue.GetTasks();
        var added = false;
        var index = 0;
        UpdateGroup(finished: false);
        UpdateGroup(finished: true);

        // The ordered prefix now contains every live item. Remove the stale tail backwards.
        while (Tasks.Count > snapshots.Count)
        {
            _items.Remove(Tasks[^1].Id);
            Tasks.RemoveAt(Tasks.Count - 1);
        }

        OnPropertyChanged(nameof(HasTasks));
        OnPropertyChanged(nameof(HasNoTasks));
        OnPropertyChanged(nameof(CanClearFinished));
        ClearFinishedCommand.NotifyCanExecuteChanged();

        if (added && raiseAdded)
        {
            TaskAdded?.Invoke(this, EventArgs.Empty);
        }

        void UpdateGroup(bool finished)
        {
            for (var i = snapshots.Count - 1; i >= 0; i--)
            {
                var snapshot = snapshots[i];
                if (snapshot.IsFinished != finished)
                {
                    continue;
                }

                if (!_items.TryGetValue(snapshot.Id, out var item))
                {
                    item = new TransferItemViewModel(this, snapshot);
                    _items.Add(snapshot.Id, item);
                    Tasks.Insert(index, item);
                    added = true;
                }
                else
                {
                    item.Update(snapshot);
                    if (Tasks[index] != item)
                    {
                        Tasks.Move(Tasks.IndexOf(item), index);
                    }
                }

                item.QueueIndex = i;
                index++;
            }
        }
    }
}
