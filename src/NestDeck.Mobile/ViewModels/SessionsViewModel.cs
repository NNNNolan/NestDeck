using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using NestDeck.Core.Hosts;
using NestDeck.Mobile.Services;

namespace NestDeck.Mobile.ViewModels;

public sealed partial class SessionsViewModel : ObservableObject
{
    private readonly MobileSessionManager _manager;

    public SessionsViewModel(MobileSessionManager manager)
    {
        _manager = manager;
        Refresh();
    }

    public ObservableCollection<SessionItem> Active { get; } = [];

    public ObservableCollection<SessionItem> Recent { get; } = [];

    [ObservableProperty]
    private int _selectedSectionIndex;

    partial void OnSelectedSectionIndexChanged(int value)
    {
        OnPropertyChanged(nameof(ShowActive));
        OnPropertyChanged(nameof(ShowRecent));
    }

    public bool ShowActive => SelectedSectionIndex == 0;

    public bool ShowRecent => SelectedSectionIndex == 1;

    public bool IsEmpty => Active.Count == 0 && Recent.Count == 0;

    public string ActiveCountText => $"{Active.Count} 个进行中";

    public bool HasActive => Active.Count > 0;

    public bool HasRecent => Recent.Count > 0;

    public Func<MobileSessionRecord, Task>? OpenRequested { get; set; }

    public Func<MobileSessionRecord, Task>? CloseRequested { get; set; }

    public Func<HostProfile, Task>? ReconnectRequested { get; set; }

    public Task OpenAsync(SessionItem item)
    {
        return item.IsRecent || OpenRequested is null
            ? Task.CompletedTask
            : OpenRequested(item.Record);
    }

    public Task CloseAsync(SessionItem item)
    {
        return item.IsRecent || CloseRequested is null
            ? Task.CompletedTask
            : CloseRequested(item.Record);
    }

    public Task ReconnectAsync(SessionItem item)
    {
        return !item.IsRecent || ReconnectRequested is null
            ? Task.CompletedTask
            : ReconnectRequested(item.Record.Host);
    }

    public void Refresh()
    {
        SyncCollection(Active, _manager.Active, isRecent: false);
        SyncCollection(Recent, _manager.Recent, isRecent: true);
        OnChanged();
    }

    public void RefreshLive()
    {
        foreach (var item in Active)
        {
            item.RefreshLive();
        }
    }

    public event Action? Changed;

    private static void SyncCollection(
        ObservableCollection<SessionItem> target,
        IReadOnlyList<MobileSessionRecord> source,
        bool isRecent)
    {
        for (var index = target.Count - 1; index >= 0; index--)
        {
            if (!source.Contains(target[index].Record))
            {
                target.RemoveAt(index);
            }
        }

        for (var index = 0; index < source.Count; index++)
        {
            var record = source[index];
            if (index < target.Count && ReferenceEquals(target[index].Record, record))
            {
                target[index].RefreshLive();
                continue;
            }

            var existingIndex = -1;
            for (var scan = index + 1; scan < target.Count; scan++)
            {
                if (ReferenceEquals(target[scan].Record, record))
                {
                    existingIndex = scan;
                    break;
                }
            }

            if (existingIndex >= 0)
            {
                target.Move(existingIndex, index);
                target[index].RefreshLive();
            }
            else
            {
                target.Insert(index, new SessionItem(record, isRecent));
            }
        }
    }

    private void OnChanged()
    {
        OnPropertyChanged(nameof(ActiveCountText));
        OnPropertyChanged(nameof(HasActive));
        OnPropertyChanged(nameof(HasRecent));
        OnPropertyChanged(nameof(IsEmpty));
        Changed?.Invoke();
    }
}
