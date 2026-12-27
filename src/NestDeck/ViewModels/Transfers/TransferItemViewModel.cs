using System.ComponentModel;
using System.Diagnostics;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NestDeck.Transfers;
using NestDeck.Models.Transfers;
using TKCode.Arc;
using TransferDirection = NestDeck.Transfers.TransferDirection;

namespace NestDeck.ViewModels.Transfers;

public sealed class TransferItemViewModel : LocalizedObservableObject
{
    private const double MinimumRateSampleSeconds = 0.25;
    private static readonly PropertyChangedEventArgs BytesChanged = new(nameof(ByteText));
    private static readonly PropertyChangedEventArgs StatusChanged = new(nameof(StatusText));
    private static readonly PropertyChangedEventArgs ProgressChanged = new(nameof(ProgressValue));

    private readonly TransferListViewModel _owner;
    private readonly Stopwatch _rateClock = new();
    private TransferTaskSnapshot _snapshot;
    private long _bytesTransferred;
    private long _rateSampleBytes;
    private double _bytesPerSecond;

    internal TransferItemViewModel(
        TransferListViewModel owner,
        TransferTaskSnapshot snapshot)
    {
        _owner = owner ?? throw new ArgumentNullException(nameof(owner));
        _snapshot = snapshot ?? throw new ArgumentNullException(nameof(snapshot));
        _bytesTransferred = snapshot.BytesTransferred;
        if (IsTransferring(snapshot))
        {
            _rateSampleBytes = snapshot.BytesTransferred;
            _rateClock.Start();
        }

        CancelCommand = new RelayCommand(
            () => _owner.Cancel(Id),
            () => CanCancel);
        PauseCommand = new RelayCommand(() => _owner.Pause(Id), () => CanPause);
        ResumeCommand = new RelayCommand(() => _owner.Resume(Id), () => CanResume);
        RestartCommand = new RelayCommand(() => _owner.Restart(Id), () => CanRestart);
        VerifyCommand = new RelayCommand(() => _owner.Verify(Id), () => CanVerify);
        RemoveCommand = new RelayCommand(
            () => _owner.Remove(Id),
            () => CanRemove);
        SkipConflictCommand = new RelayCommand(
            () => _owner.ResolveConflict(Id, TransferConflictPolicy.Skip),
            () => CanResolveConflict);
        RenameConflictCommand = new RelayCommand(
            () => _owner.ResolveConflict(Id, TransferConflictPolicy.Rename),
            () => CanRenameConflict);
    }

    public Guid Id => _snapshot.Id;

    public string FileName => GetFileName(
        _snapshot.SourcePath,
        _snapshot.Direction);

    public string RouteText =>
        _snapshot.Direction switch
        {
            TransferDirection.Upload =>
                TransferText.RouteUpload(_snapshot.HostName),
            TransferDirection.RemoteCopy =>
                TransferText.RouteRemoteCopy(
                    _snapshot.SourceHostName ?? _snapshot.HostName,
                    _snapshot.DestinationHostName ?? string.Empty),
            _ => TransferText.RouteDownload(_snapshot.HostName),
        };

    public Geometry TransferIcon =>
        _snapshot.EntryKind == TransferEntryKind.Directory
            ? ArcIcons.Folder
            : _snapshot.Direction switch
            {
                TransferDirection.Upload => ArcIcons.Upload,
                TransferDirection.RemoteCopy => ArcIcons.Copy,
                _ => ArcIcons.Download,
            };

    public string DestinationPath => _snapshot.DestinationPath;

    public string RouteTooltip =>
        $"{_snapshot.SourcePath} → {_snapshot.DestinationPath}";

    public string StateText => TransferText.State(_snapshot.State);

    public string ByteText => TransferText.Bytes(
        _bytesTransferred,
        _snapshot.TotalBytes);

    public string StatusText => _snapshot.State switch
    {
        TransferState.Succeeded => TransferText.Completed,
        TransferState.Transferring => TransferText.Progress(
            _bytesTransferred,
            _snapshot.TotalBytes,
            _bytesPerSecond),
        _ => StateText,
    };

    public string FailureText => _snapshot.FailureReason is { } reason
        ? TransferText.Failure(reason)
        : string.Empty;

    public string ProgressAccessibleName =>
        TransferText.ProgressAccessible(FileName);

    public string PauseAccessibleName => TransferText.PauseFile(FileName);

    public string CancelAccessibleName => TransferText.CancelFile(FileName);

    public string RemoveAccessibleName => TransferText.RemoveFile(FileName);

    public double ProgressMaximum => Math.Max(1, _snapshot.TotalBytes);

    public double ProgressValue => Math.Clamp(
        _bytesTransferred,
        0,
        ProgressMaximum);

    public bool IsActive =>
        !_snapshot.IsFinished &&
        IsActiveState(_snapshot.State);

    public bool ShowProgress => IsActive || IsPaused;

    public bool ShowPause => IsActive;

    public bool CanPause => IsActive && _owner.SupportsPause &&
        (_snapshot.EntryKind == TransferEntryKind.File || _snapshot.State == TransferState.Queued);

    public bool IsPaused => _snapshot.State == TransferState.Paused;

    public bool CanResume => IsPaused && _snapshot.IsFinished && !_snapshot.CanRestart &&
        !_snapshot.CancelPending && !_snapshot.WaitsForParent;

    public bool CanRestart => IsPaused && _snapshot.IsFinished && _snapshot.CanRestart &&
        !_snapshot.CancelPending && !_snapshot.WaitsForParent;

    public bool CanVerify => _snapshot.IsFinished && _snapshot.CanVerify;

    public bool CanCancel => IsActive || _snapshot.IsFinished &&
        (IsPaused || _snapshot.State == TransferState.Failed && _snapshot.HasCheckpoint && !CanResolveConflict);

    public bool CanRemove =>
        _snapshot.IsFinished &&
        !_snapshot.HasCheckpoint && _snapshot.State is not (TransferState.NeedsReview or TransferState.Paused);

    public bool CanResolveConflict =>
        _snapshot.IsFinished &&
        _snapshot.State == TransferState.Failed &&
        _snapshot.FailureReason == TransferFailureReason.Conflict;

    public bool CanRenameConflict => CanResolveConflict;

    public bool CanClear =>
        _snapshot.IsFinished &&
        !_snapshot.HasCheckpoint && _snapshot.State is not (TransferState.NeedsReview or TransferState.Paused);

    public bool HasFailureText => !string.IsNullOrWhiteSpace(FailureText);

    public IRelayCommand CancelCommand { get; }

    public IRelayCommand PauseCommand { get; }

    public IRelayCommand ResumeCommand { get; }

    public IRelayCommand RestartCommand { get; }

    public IRelayCommand VerifyCommand { get; }

    public IRelayCommand RemoveCommand { get; }

    public IRelayCommand SkipConflictCommand { get; }

    public IRelayCommand RenameConflictCommand { get; }

    internal int QueueIndex { get; set; }

    internal bool IsFinished => _snapshot.IsFinished;

    internal void ApplyProgress(long bytesTransferred)
    {
        if (!IsTransferring(_snapshot) || bytesTransferred <= _bytesTransferred)
        {
            return;
        }

        UpdateRate(bytesTransferred);
        _bytesTransferred = bytesTransferred;
        OnPropertyChanged(BytesChanged);
        OnPropertyChanged(StatusChanged);
        OnPropertyChanged(ProgressChanged);
    }

    internal void Update(TransferTaskSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (_bytesTransferred == snapshot.BytesTransferred && _snapshot == snapshot)
        {
            return;
        }

        if (snapshot.Id != Id)
        {
            throw new ArgumentException(
                "The transfer id cannot change.",
                nameof(snapshot));
        }

        var wasTransferring = IsTransferring(_snapshot);
        var isTransferring = IsTransferring(snapshot);
        if (isTransferring)
        {
            if (!wasTransferring)
            {
                _rateSampleBytes = snapshot.BytesTransferred;
                _bytesPerSecond = 0;
                _rateClock.Restart();
            }
            else
            {
                UpdateRate(snapshot.BytesTransferred);
            }
        }
        else
        {
            _rateClock.Reset();
            _rateSampleBytes = 0;
            _bytesPerSecond = 0;
        }

        _snapshot = snapshot;
        _bytesTransferred = snapshot.BytesTransferred;
        OnPropertyChanged(string.Empty);
        CancelCommand.NotifyCanExecuteChanged();
        PauseCommand.NotifyCanExecuteChanged();
        ResumeCommand.NotifyCanExecuteChanged();
        RestartCommand.NotifyCanExecuteChanged();
        VerifyCommand.NotifyCanExecuteChanged();
        RemoveCommand.NotifyCanExecuteChanged();
        SkipConflictCommand.NotifyCanExecuteChanged();
        RenameConflictCommand.NotifyCanExecuteChanged();
    }

    private void UpdateRate(long bytesTransferred)
    {
        var elapsed = _rateClock.Elapsed.TotalSeconds;
        if (elapsed < MinimumRateSampleSeconds)
        {
            return;
        }

        var delta = bytesTransferred - _rateSampleBytes;
        if (delta >= 0)
        {
            var sample = delta / elapsed;
            _bytesPerSecond = _bytesPerSecond <= 0
                ? sample
                : (_bytesPerSecond * 0.65) + (sample * 0.35);
        }

        _rateSampleBytes = bytesTransferred;
        _rateClock.Restart();
    }

    private static bool IsTransferring(TransferTaskSnapshot snapshot) =>
        !snapshot.IsFinished &&
        snapshot.State == TransferState.Transferring;

    private static bool IsActiveState(TransferState state) =>
        state is
            TransferState.Queued or
            TransferState.Connecting or
            TransferState.Transferring;

    private static string GetFileName(
        string path,
        NestDeck.Transfers.TransferDirection direction)
    {
        var separator =
            direction == NestDeck.Transfers.TransferDirection.Upload
            ? path.LastIndexOfAny(['/', '\\'])
            : path.LastIndexOf('/');
        return separator >= 0 && separator + 1 < path.Length
            ? path[(separator + 1)..]
            : path;
    }
}
