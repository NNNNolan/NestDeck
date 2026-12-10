using Avalonia.Input;
using Avalonia.Threading;
using Remote.Rdp;
using Remote.UI.Models.Sessions;
using Remote.UI.Resources;

namespace Remote.UI.ViewModels.Sessions;

public sealed partial class RdpSessionTabViewModel
{
    private static readonly TimeSpan ClipboardPasteTimeout =
        TimeSpan.FromSeconds(30);
    private readonly object _clipboardPasteGate = new();
    private ClipboardPasteOperation? _clipboardPasteOperation;
    private IRdpSessionConnection? _clipboardPublicationConnection;
    private Action<RdpClipboardState>? _clipboardStateHandler;

    public string ClipboardPasteToolTip => Strings.Get(
        CanSendInput &&
        _connection?.ClipboardState == RdpClipboardState.Ready
            ? "RdpPasteHint"
            : "RdpPasteUnavailable");

    internal Task StartClipboardPasteAsync(
        Func<CancellationToken, Task<RdpClipboardPasteContent?>> readClipboard,
        Func<bool> isContextCurrent,
        Func<bool> isPasteModifierHeld,
        TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(readClipboard);
        ArgumentNullException.ThrowIfNull(isContextCurrent);
        ArgumentNullException.ThrowIfNull(isPasteModifierHeld);
        if (!Dispatcher.UIThread.CheckAccess())
        {
            throw new InvalidOperationException(
                "RDP clipboard paste must start on the UI thread.");
        }

        lock (_clipboardPasteGate)
        {
            if (_clipboardPasteOperation is not null)
            {
                SetClipboardPasteNotice(Strings.Get("RdpPasteBusy"));
                return Task.CompletedTask;
            }
        }

        var connection = _connection;
        var generation = CaptureInputGeneration();
        if (connection is null || generation == 0)
        {
            SetClipboardPasteNotice(Strings.Get("RdpPasteUnavailable"));
            return Task.CompletedTask;
        }

        if (!isContextCurrent())
        {
            SetClipboardPasteNotice(Strings.Get("RdpPasteFocusRequired"));
            return Task.CompletedTask;
        }

        if (connection.ClipboardState != RdpClipboardState.Ready)
        {
            SetClipboardPasteNotice(Strings.Get("RdpPasteUnavailable"));
            return Task.CompletedTask;
        }

        CancelPublishedClipboardContent();
        var operation = new ClipboardPasteOperation(
            connection,
            generation,
            isContextCurrent,
            isPasteModifierHeld);
        lock (_clipboardPasteGate)
        {
            if (_clipboardPasteOperation is not null)
            {
                operation.Dispose();
                SetClipboardPasteNotice(Strings.Get("RdpPasteBusy"));
                return Task.CompletedTask;
            }

            _clipboardPasteOperation = operation;
        }

        operation.StartTimeout(
            timeout ?? ClipboardPasteTimeout,
            () => OnClipboardPasteTimeout(operation));
        return RunClipboardPasteAsync(operation, readClipboard);
    }

    internal void CancelClipboardPaste()
    {
        CancelRdpTransientClipboardActions();
        ClipboardPasteOperation? operation;
        IRdpSessionConnection? publication;
        lock (_clipboardPasteGate)
        {
            operation = _clipboardPasteOperation;
            operation?.SetCancelReason(ClipboardPasteCancelReason.Context);
            publication = _clipboardPublicationConnection;
            _clipboardPublicationConnection = null;
        }

        if (operation is not null)
        {
            operation.Cancel();
            CancelClipboardPublication(operation.Connection);
        }

        if (publication is not null &&
            !ReferenceEquals(publication, operation?.Connection))
        {
            CancelClipboardPublication(publication);
        }

        if (State != RdpSessionState.Connected ||
            Volatile.Read(ref _disposed) != 0)
        {
            CancelRdpClipboardFileSave(showNotice: false);
        }
    }

    internal void ShowClipboardPasteStatus(string resourceKey)
    {
        SetClipboardPasteNotice(Strings.Get(resourceKey));
    }

    internal bool TrySendClipboardPasteShortcut(
        long generation,
        bool controlHeld)
    {
        return TrySendClipboardShortcut(
            PhysicalKey.V,
            generation,
            controlHeld);
    }

    private bool TrySendClipboardShortcut(
        PhysicalKey key,
        long generation,
        bool controlHeld)
    {
        if (generation == 0 ||
            generation != Volatile.Read(ref _inputGeneration) ||
            !CanSendInput ||
            !RdpInputMapping.TryMapKeyboard(
                PhysicalKey.ControlLeft,
                release: false,
                out var controlDown) ||
            !RdpInputMapping.TryMapKeyboard(
                PhysicalKey.ControlLeft,
                release: true,
                out var controlUp) ||
            !RdpInputMapping.TryMapKeyboard(
                key,
                release: false,
                out var pasteDown) ||
            !RdpInputMapping.TryMapKeyboard(
                key,
                release: true,
                out var pasteUp))
        {
            return false;
        }

        if (controlHeld)
        {
            var held = QueueHeldInput(pasteDown);
            if (held.Status != RdpOperationStatus.Ok ||
                held.Generation != generation)
            {
                return false;
            }

            QueueInputRelease(pasteUp, generation);
            return true;
        }

        var control = QueueHeldInput(controlDown);
        if (control.Status != RdpOperationStatus.Ok ||
            control.Generation != generation)
        {
            return false;
        }

        var paste = QueueHeldInput(pasteDown);
        if (paste.Status != RdpOperationStatus.Ok ||
            paste.Generation != generation)
        {
            QueueInputRelease(controlUp, generation);
            return false;
        }

        QueueInputRelease(pasteUp, generation);
        QueueInputRelease(controlUp, generation);
        return true;
    }

    private async Task RunClipboardPasteAsync(
        ClipboardPasteOperation operation,
        Func<CancellationToken, Task<RdpClipboardPasteContent?>> readClipboard)
    {
        try
        {
            var content = await readClipboard(operation.Cancellation.Token)
                .ConfigureAwait(true);
            if (!IsClipboardPasteCurrent(operation))
            {
                return;
            }

            if (content is not { } value)
            {
                SetClipboardPasteNotice(Strings.Get("RdpPasteNoContent"));
                return;
            }

            if (value.HasFiles)
            {
                if (value.LocalFiles is not { Count: > 0 })
                {
                    SetClipboardPasteNotice(Strings.Get("RdpPasteInvalidFiles"));
                    return;
                }
            }
            else if (string.IsNullOrEmpty(value.Text))
            {
                SetClipboardPasteNotice(Strings.Get("RdpPasteNoContent"));
                return;
            }

            RdpClipboardPublicationResult result;
            try
            {
                result = value.HasFiles
                    ? await operation.Connection.PublishClipboardFilesAsync(
                            value.LocalFiles!,
                            operation.Cancellation.Token)
                        .ConfigureAwait(true)
                    : await operation.Connection.PublishClipboardTextAsync(
                            value.Text!,
                            operation.Cancellation.Token)
                        .ConfigureAwait(true);
            }
            catch (OperationCanceledException)
                when (operation.Cancellation.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
                when (value.HasFiles &&
                      IsInvalidClipboardFileFailure(exception))
            {
                if (IsClipboardPasteCurrent(operation))
                {
                    SetClipboardPasteNotice(
                        Strings.Get("RdpPasteInvalidFiles"));
                }

                AbandonClipboardPublication(operation.Connection);
                return;
            }

            operation.StopTimeout();
            if (operation.CancelReason != ClipboardPasteCancelReason.None ||
                result.Status == RdpClipboardStatus.Cancelled)
            {
                return;
            }

            if (!result.IsSuccess)
            {
                if (IsClipboardPasteCurrent(operation))
                {
                    SetClipboardPasteNotice(DescribePasteFailure(result.Status));
                }

                AbandonClipboardPublication(operation.Connection);
                return;
            }

            lock (_clipboardPasteGate)
            {
                if (!ReferenceEquals(_clipboardPasteOperation, operation))
                {
                    return;
                }

                _clipboardPublicationConnection = operation.Connection;
            }

            if (!IsClipboardPasteCurrent(operation) ||
                !TrySendClipboardPasteShortcut(
                    operation.Generation,
                    operation.IsPasteModifierHeld()))
            {
                if (IsClipboardPasteContextAvailable(operation))
                {
                    SetClipboardPasteNotice(
                        Strings.Get("RdpPasteShortcutFailed"));
                }

                AbandonClipboardPublication(operation.Connection);
            }
        }
        catch (OperationCanceledException)
            when (operation.Cancellation.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            if (IsClipboardPasteCurrent(operation))
            {
                SetClipboardPasteNotice(Strings.Get("RdpPasteFailed"));
            }

            AbandonClipboardPublication(operation.Connection);
        }
        finally
        {
            operation.StopTimeout();
            lock (_clipboardPasteGate)
            {
                if (ReferenceEquals(_clipboardPasteOperation, operation))
                {
                    _clipboardPasteOperation = null;
                }
            }

            if (operation.CancelReason == ClipboardPasteCancelReason.Timeout &&
                IsClipboardPasteContextAvailable(operation))
            {
                SetClipboardPasteNotice(Strings.Get("RdpPasteTimedOut"));
            }

            operation.Dispose();
        }
    }

    private void OnClipboardPasteTimeout(ClipboardPasteOperation operation)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(
                () => OnClipboardPasteTimeout(operation));
            return;
        }

        lock (_clipboardPasteGate)
        {
            if (!ReferenceEquals(_clipboardPasteOperation, operation))
            {
                return;
            }

            operation.SetCancelReason(ClipboardPasteCancelReason.Timeout);
        }

        operation.Cancel();
        CancelClipboardPublication(operation.Connection);
    }

    private bool IsClipboardPasteCurrent(
        ClipboardPasteOperation operation)
    {
        return !operation.Cancellation.IsCancellationRequested &&
               IsClipboardPasteContextAvailable(operation);
    }

    private bool IsClipboardPasteContextAvailable(
        ClipboardPasteOperation operation)
    {
        return ReferenceEquals(_connection, operation.Connection) &&
               Volatile.Read(ref _disposed) == 0 &&
               operation.Generation ==
                   Volatile.Read(ref _inputGeneration) &&
               IsSelected &&
               IsConnected &&
               HasRemoteFrame &&
               !_inputFaulted &&
               operation.IsContextCurrent();
    }

    private void OnClipboardStateChanged(
        IRdpSessionConnection connection)
    {
        if (!ReferenceEquals(_connection, connection))
        {
            return;
        }

        RunOnUiThread(() =>
        {
            if (!ReferenceEquals(_connection, connection))
            {
                return;
            }

            OnPropertyChanged(nameof(ClipboardPasteToolTip));
            if (connection.ClipboardState != RdpClipboardState.Ready)
            {
                CancelClipboardPaste();
                CancelRdpClipboardFileSave(showNotice: false);
            }

            RefreshRdpClipboardActionState();
        });
    }

    private void CancelPublishedClipboardContent()
    {
        IRdpSessionConnection? connection;
        lock (_clipboardPasteGate)
        {
            connection = _clipboardPublicationConnection;
            _clipboardPublicationConnection = null;
        }

        if (connection is not null)
        {
            CancelClipboardPublication(connection);
        }
    }

    private void AbandonClipboardPublication(
        IRdpSessionConnection connection)
    {
        lock (_clipboardPasteGate)
        {
            if (ReferenceEquals(
                    _clipboardPublicationConnection,
                    connection))
            {
                _clipboardPublicationConnection = null;
            }
        }

        CancelClipboardPublication(connection);
    }

    private void CancelClipboardPublication(
        IRdpSessionConnection connection)
    {
        try
        {
            connection.CancelClipboardPublication();
        }
        catch (Exception)
        {
            SetClipboardPasteNotice(
                Strings.Get("RdpPasteCancellationFailed"));
        }
    }

    private void SetClipboardPasteNotice(string message)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            Notice = message;
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                Notice = message;
            }
        });
    }

    private static string DescribePasteFailure(RdpClipboardStatus status)
    {
        return Strings.Get(status switch
        {
            RdpClipboardStatus.Unavailable or
                RdpClipboardStatus.FormatUnavailable =>
                "RdpPasteUnavailable",
            RdpClipboardStatus.RemoteRejected => "RdpPasteRejected",
            RdpClipboardStatus.FileTooLarge or
                RdpClipboardStatus.RequestLimit =>
                "RdpPasteTooLarge",
            RdpClipboardStatus.Busy => "RdpPasteBusy",
            _ => "RdpPasteFailed",
        });
    }

    private static bool IsInvalidClipboardFileFailure(
        Exception exception)
    {
        return exception is IOException or
            UnauthorizedAccessException or
            ArgumentException or
            NotSupportedException or
            System.Security.SecurityException;
    }

    private sealed class ClipboardPasteOperation(
        IRdpSessionConnection connection,
        long generation,
        Func<bool> isContextCurrent,
        Func<bool> isPasteModifierHeld) : IDisposable
    {
        private readonly object _gate = new();
        private Timer? _timeoutTimer;
        private int _disposed;
        private ClipboardPasteCancelReason _cancelReason;

        public IRdpSessionConnection Connection { get; } = connection;

        public long Generation { get; } = generation;

        public CancellationTokenSource Cancellation { get; } = new();

        public ClipboardPasteCancelReason CancelReason
        {
            get
            {
                lock (_gate)
                {
                    return _cancelReason;
                }
            }
        }

        public bool IsContextCurrent() => isContextCurrent();

        public bool IsPasteModifierHeld() => isPasteModifierHeld();

        public void SetCancelReason(ClipboardPasteCancelReason reason)
        {
            lock (_gate)
            {
                if (_cancelReason == ClipboardPasteCancelReason.None)
                {
                    _cancelReason = reason;
                }
            }
        }

        public void StartTimeout(
            TimeSpan timeout,
            Action onTimeout)
        {
            _timeoutTimer = new Timer(
                _ =>
                {
                    onTimeout();
                },
                null,
                timeout,
                Timeout.InfiniteTimeSpan);
        }

        public void StopTimeout()
        {
            Interlocked.Exchange(ref _timeoutTimer, null)?.Dispose();
        }

        public void Cancel()
        {
            try
            {
                Cancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            StopTimeout();
            Cancellation.Dispose();
        }
    }

    private enum ClipboardPasteCancelReason
    {
        None,
        Context,
        Timeout,
    }
}

internal readonly record struct RdpClipboardPasteContent(
    IReadOnlyList<string>? LocalFiles,
    string? Text,
    bool HasFiles);
