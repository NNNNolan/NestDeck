using Avalonia.Input;
using Avalonia.Threading;
using Remote.Rdp;
using Remote.UI.Models.Sessions;
using Remote.UI.Resources;

namespace Remote.UI.ViewModels.Sessions;

public sealed partial class RdpSessionTabViewModel
{
    private static readonly TimeSpan RdpClipboardCopyTimeout =
        TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RdpAutotypeCharacterDelay =
        TimeSpan.FromMilliseconds(10);
    private readonly object _rdpClipboardActionGate = new();
    private IRdpSessionConnection? _observedRdpClipboard;
    private Action<RdpClipboardText>? _observedRdpClipboardTextHandler;
    private Action<RdpClipboardFileList>? _observedRdpClipboardFilesHandler;
    private CancellationTokenSource? _rdpClipboardCopyCancellation;
    private bool _rdpClipboardCopyRunning;
    private CancellationTokenSource? _rdpAutotypeCancellation;
    private bool _rdpAutotypeRunning;
    private int _rdpAutotypeCompleted;
    private int _rdpAutotypeTotal;
    private RdpClipboardSaveRequest? _rdpClipboardSaveRequest;
    private CancellationTokenSource? _rdpClipboardSaveCancellation;
    private bool _rdpClipboardSaveRunning;

    public bool CanUseRdpCopy =>
        CanSendInput &&
        !IsRdpClipboardCopyRunning &&
        _connection?.ClipboardState == RdpClipboardState.Ready;

    public bool CanUseRdpAutotype =>
        CanSendInput &&
        !IsRdpAutotypeRunning;

    public bool CanUseRdpSaveFiles =>
        IsRdpClipboardSaveRunning ||
        (CanSendInput &&
         _connection?.ClipboardState == RdpClipboardState.Ready &&
         GetRdpClipboardFiles() is { Files.Count: > 0 });

    public bool IsRdpClipboardCopyRunning
    {
        get
        {
            lock (_rdpClipboardActionGate)
            {
                return _rdpClipboardCopyRunning;
            }
        }
    }

    public bool IsRdpAutotypeRunning
    {
        get
        {
            lock (_rdpClipboardActionGate)
            {
                return _rdpAutotypeRunning;
            }
        }
    }

    public bool IsRdpClipboardSaveRunning
    {
        get
        {
            lock (_rdpClipboardActionGate)
            {
                return _rdpClipboardSaveRunning;
            }
        }
    }

    public string RdpCopyToolTip => Strings.Get(
        IsRdpClipboardCopyRunning
            ? "RdpCopyWaiting"
            : _connection?.ClipboardState == RdpClipboardState.Ready
                ? "RdpCopyHint"
                : "RdpCopyUnavailable");

    public string RdpAutotypeToolTip => Strings.Get(
        IsRdpAutotypeRunning
            ? "RdpAutotypeStopHint"
            : CanSendInput
                ? "RdpAutotypeHint"
                : "RdpAutotypeUnavailable");

    public string RdpSaveFilesHeader => Strings.Format(
        "RdpSaveFilesCount",
        GetRdpClipboardFileCount());

    public string RdpSaveFilesToolTip => Strings.Get(
        IsRdpClipboardSaveRunning
            ? "RdpSaveFilesCancelHint"
            : _connection?.ClipboardState != RdpClipboardState.Ready
                ? "RdpSaveFilesUnavailable"
                : GetRdpClipboardFileCount() > 0
                    ? "RdpSaveFilesHint"
                    : "RdpSaveFilesNoFiles");

    internal void RefreshRdpClipboardActionState()
    {
        ObserveRdpClipboardContent();
        NotifyRdpClipboardActionState();
    }

    internal void CancelRdpTransientClipboardActions()
    {
        CancelRdpClipboardCopy();
        _ = TryStopRdpAutotype();
    }

    private void DetachObservedRdpClipboardContent()
    {
        lock (_rdpClipboardActionGate)
        {
            if (_observedRdpClipboard is { } observed)
            {
                if (_observedRdpClipboardTextHandler is { } textHandler)
                {
                    observed.ClipboardTextReceived -= textHandler;
                }

                if (_observedRdpClipboardFilesHandler is { } filesHandler)
                {
                    observed.ClipboardFilesReceived -= filesHandler;
                }
            }

            _observedRdpClipboard = null;
            _observedRdpClipboardTextHandler = null;
            _observedRdpClipboardFilesHandler = null;
        }
    }

    internal void CancelRdpClipboardCopy()
    {
        CancellationTokenSource? cancellation;
        lock (_rdpClipboardActionGate)
        {
            cancellation = _rdpClipboardCopyCancellation;
        }

        TryCancel(cancellation);
    }

    internal bool TryStopRdpAutotype()
    {
        CancellationTokenSource? cancellation;
        lock (_rdpClipboardActionGate)
        {
            if (!_rdpAutotypeRunning)
            {
                return false;
            }

            cancellation = _rdpAutotypeCancellation;
        }

        TryCancel(cancellation);
        return cancellation is not null;
    }

    internal void CancelRdpClipboardFileSave(bool showNotice = true)
    {
        CancellationTokenSource? cancellation;
        lock (_rdpClipboardActionGate)
        {
            cancellation = _rdpClipboardSaveCancellation;
        }

        if (cancellation is null)
        {
            return;
        }

        if (showNotice)
        {
            SetClipboardPasteNotice(Strings.Get("RdpSaveFilesCanceling"));
        }

        TryCancel(cancellation);
    }

    internal async Task StartRdpClipboardCopyAsync(
        long generation,
        Func<string, Task> writeClipboard,
        Func<bool> isContextCurrent,
        Func<bool> isControlHeld,
        TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(writeClipboard);
        ArgumentNullException.ThrowIfNull(isContextCurrent);
        ArgumentNullException.ThrowIfNull(isControlHeld);
        if (!Dispatcher.UIThread.CheckAccess())
        {
            throw new InvalidOperationException(
                "RDP clipboard copy must start on the UI thread.");
        }

        var connection = _connection;
        if (connection is null ||
            generation == 0 ||
            generation != Volatile.Read(ref _inputGeneration) ||
            !CanSendInput)
        {
            ShowRdpClipboardActionNotice("RdpCopyUnavailable");
            return;
        }

        if (connection.ClipboardState != RdpClipboardState.Ready)
        {
            ShowRdpClipboardActionNotice("RdpCopyUnavailable");
            return;
        }

        if (!isContextCurrent())
        {
            ShowRdpClipboardActionNotice("RdpCopyFocusRequired");
            return;
        }

        var cancellation = new CancellationTokenSource();
        lock (_rdpClipboardActionGate)
        {
            if (_rdpClipboardCopyRunning)
            {
                cancellation.Dispose();
                ShowRdpClipboardActionNotice("RdpCopyBusy");
                return;
            }

            _rdpClipboardCopyRunning = true;
            _rdpClipboardCopyCancellation = cancellation;
        }

        NotifyRdpClipboardActionState();
        var baseline = connection.ClipboardGeneration;
        var completion = new TaskCompletionSource<RdpClipboardText>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        Action<RdpClipboardText>? handler = text =>
        {
            if (text.Generation > baseline)
            {
                completion.TrySetResult(text);
            }
        };

        connection.ClipboardTextReceived += handler;
        try
        {
            if (!TrySendClipboardShortcut(
                    PhysicalKey.C,
                    generation,
                    isControlHeld()))
            {
                ShowRdpClipboardActionNotice("RdpCopyShortcutFailed");
                return;
            }

            var text = await completion.Task
                .WaitAsync(
                    timeout ?? RdpClipboardCopyTimeout,
                    cancellation.Token);
            if (!isContextCurrent() ||
                !IsRdpClipboardCopyCurrent(generation, connection))
            {
                ShowRdpClipboardActionNotice("RdpCopyFocusRequired");
                return;
            }

            await writeClipboard(text.Text);
            ShowRdpClipboardActionNotice("RdpCopyCompleted");
        }
        catch (TimeoutException)
        {
            ShowRdpClipboardActionNotice("RdpCopyTimedOut");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            ShowRdpClipboardActionNotice("RdpCopyFailed");
        }
        finally
        {
            connection.ClipboardTextReceived -= handler;
            cancellation.Dispose();
            lock (_rdpClipboardActionGate)
            {
                if (ReferenceEquals(
                        _rdpClipboardCopyCancellation,
                        cancellation))
                {
                    _rdpClipboardCopyCancellation = null;
                    _rdpClipboardCopyRunning = false;
                }
            }

            NotifyRdpClipboardActionState();
        }
    }

    internal static bool TryValidateRdpAutotypeText(
        string? text,
        out string errorResourceKey)
    {
        if (string.IsNullOrEmpty(text))
        {
            errorResourceKey = "RdpAutotypeNoText";
            return false;
        }

        for (var index = 0; index < text.Length; index++)
        {
            var character = text[index];
            if (char.IsHighSurrogate(character))
            {
                if (index + 1 >= text.Length ||
                    !char.IsLowSurrogate(text[index + 1]))
                {
                    errorResourceKey = "RdpAutotypeInvalidText";
                    return false;
                }

                index++;
                continue;
            }

            if (char.IsLowSurrogate(character) ||
                (char.IsControl(character) &&
                 character is not '\r' and not '\n' and not '\t'))
            {
                errorResourceKey = "RdpAutotypeInvalidText";
                return false;
            }
        }

        errorResourceKey = string.Empty;
        return true;
    }

    internal async Task StartRdpAutotypeAsync(
        long generation,
        string text,
        Func<bool> isContextCurrent)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(isContextCurrent);
        if (!Dispatcher.UIThread.CheckAccess())
        {
            throw new InvalidOperationException(
                "RDP autotype must start on the UI thread.");
        }

        if (!TryValidateRdpAutotypeText(text, out var errorResourceKey))
        {
            ShowRdpClipboardActionNotice(errorResourceKey);
            return;
        }

        var connection = _connection;
        if (connection is null ||
            generation == 0 ||
            generation != Volatile.Read(ref _inputGeneration) ||
            !CanSendInput)
        {
            ShowRdpClipboardActionNotice("RdpAutotypeUnavailable");
            return;
        }

        if (!isContextCurrent())
        {
            ShowRdpClipboardActionNotice("RdpAutotypeFocusRequired");
            return;
        }

        if (!TryMapRdpAutotypeKey(
                PhysicalKey.Enter,
                out var enterDown,
                out var enterUp) ||
            !TryMapRdpAutotypeKey(
                PhysicalKey.Tab,
                out var tabDown,
                out var tabUp))
        {
            ShowRdpClipboardActionNotice("RdpAutotypeUnavailable");
            return;
        }

        var cancellation = new CancellationTokenSource();
        lock (_rdpClipboardActionGate)
        {
            if (_rdpAutotypeRunning)
            {
                cancellation.Dispose();
                ShowRdpClipboardActionNotice("RdpAutotypeBusy");
                return;
            }

            _rdpAutotypeRunning = true;
            _rdpAutotypeCancellation = cancellation;
            _rdpAutotypeCompleted = 0;
            _rdpAutotypeTotal = text.Length;
        }

        NotifyRdpClipboardActionState();
        var completed = 0;
        var queueFull = false;
        var failed = false;
        try
        {
            ShowRdpAutotypeProgress(completed, text.Length);
            for (var index = 0; index < text.Length; index++)
            {
                if (!CanContinueRdpAutotype(
                        connection,
                        generation,
                        isContextCurrent,
                        cancellation.Token))
                {
                    break;
                }

                var character = text[index];
                var consumed = 1;
                if (character == '\r' &&
                    index + 1 < text.Length &&
                    text[index + 1] == '\n')
                {
                    consumed = 2;
                    index++;
                }

                if (character is '\r' or '\n')
                {
                    if (!QueueRdpAutotypeKey(
                            enterDown,
                            enterUp,
                            generation,
                            out var enterFailure))
                    {
                        queueFull = enterFailure;
                        failed = !enterFailure;
                        break;
                    }
                }
                else if (character == '\t')
                {
                    if (!QueueRdpAutotypeKey(
                            tabDown,
                            tabUp,
                            generation,
                            out var tabFailure))
                    {
                        queueFull = tabFailure;
                        failed = !tabFailure;
                        break;
                    }
                }
                else
                {
                    if (!QueueRdpAutotypeKey(
                            RdpInputEvent.Unicode(
                                character,
                                RdpKeyboardFlags.None),
                            RdpInputEvent.Unicode(
                                character,
                                RdpKeyboardFlags.Release),
                            generation,
                            out var unicodeFailure))
                    {
                        queueFull = unicodeFailure;
                        failed = !unicodeFailure;
                        break;
                    }

                    if (char.IsHighSurrogate(character) &&
                        index + 1 < text.Length)
                    {
                        consumed++;
                        var low = text[++index];
                        if (!QueueRdpAutotypeKey(
                                RdpInputEvent.Unicode(
                                    low,
                                    RdpKeyboardFlags.None),
                                RdpInputEvent.Unicode(
                                    low,
                                    RdpKeyboardFlags.Release),
                                generation,
                                out var surrogateFailure))
                        {
                            queueFull = surrogateFailure;
                            failed = !surrogateFailure;
                            break;
                        }
                    }
                }

                completed += consumed;
                lock (_rdpClipboardActionGate)
                {
                    _rdpAutotypeCompleted = completed;
                }

                ShowRdpAutotypeProgress(completed, text.Length);
                await Task.Delay(
                    RdpAutotypeCharacterDelay,
                    cancellation.Token);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            failed = true;
        }
        finally
        {
            if (queueFull)
            {
                ShowRdpClipboardActionNotice("RdpAutotypeQueueFull");
            }
            else if (failed)
            {
                ShowRdpClipboardActionNotice("RdpAutotypeFailed");
            }
            else if (completed >= text.Length)
            {
                ShowRdpClipboardActionNotice("RdpAutotypeCompleted");
            }
            else
            {
                SetClipboardPasteNotice(
                    Strings.Format(
                        "RdpAutotypeStopped",
                        completed,
                        text.Length));
            }

            cancellation.Dispose();
            lock (_rdpClipboardActionGate)
            {
                if (ReferenceEquals(
                        _rdpAutotypeCancellation,
                        cancellation))
                {
                    _rdpAutotypeCancellation = null;
                    _rdpAutotypeRunning = false;
                }
            }

            NotifyRdpClipboardActionState();
        }
    }

    internal RdpClipboardSaveRequest? CaptureRdpClipboardSaveRequest(
        long generation,
        out RdpClipboardActionFailure failure)
    {
        var connection = _connection;
        if (connection is null)
        {
            failure = RdpClipboardActionFailure.Unavailable;
            return null;
        }

        if (generation == 0 ||
            generation != Volatile.Read(ref _inputGeneration) ||
            !CanSendInput)
        {
            failure = RdpClipboardActionFailure.Stale;
            return null;
        }

        if (connection.ClipboardState != RdpClipboardState.Ready)
        {
            failure = RdpClipboardActionFailure.ClipboardUnavailable;
            return null;
        }

        var files = connection.ClipboardFiles;
        if (files is null || files.Files.Count == 0)
        {
            failure = RdpClipboardActionFailure.NoFiles;
            return null;
        }

        failure = RdpClipboardActionFailure.None;
        return new RdpClipboardSaveRequest(
            connection,
            generation,
            files);
    }

    internal async Task<RdpClipboardSaveResult?> StartRdpClipboardFileSaveAsync(
        RdpClipboardSaveRequest request,
        string destinationDirectory,
        RdpClipboardConflictPolicy conflictPolicy)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDirectory);
        if (!Dispatcher.UIThread.CheckAccess())
        {
            throw new InvalidOperationException(
                "RDP clipboard save must start on the UI thread.");
        }

        if (!IsRdpClipboardSaveRequestCurrent(request))
        {
            ShowRdpClipboardActionNotice("RdpSaveFilesStale");
            return null;
        }

        var cancellation = new CancellationTokenSource();
        lock (_rdpClipboardActionGate)
        {
            if (_rdpClipboardSaveRunning)
            {
                cancellation.Dispose();
                ShowRdpClipboardActionNotice("RdpSaveFilesBusy");
                return null;
            }

            _rdpClipboardSaveRunning = true;
            _rdpClipboardSaveCancellation = cancellation;
            _rdpClipboardSaveRequest = request;
        }

        NotifyRdpClipboardActionState();
        ShowRdpClipboardActionNotice("RdpSaveFilesReading");
        var progress = new Progress<RdpClipboardSaveProgress>(
            value => ShowRdpSaveProgress(request, value));
        try
        {
            var result = await request.Connection.SaveClipboardFilesAsync(
                request.Files,
                destinationDirectory,
                new RdpClipboardSaveOptions
                {
                    ConflictPolicy = conflictPolicy,
                },
                progress,
                cancellation.Token);
            if (IsRdpClipboardSaveRequestCurrent(request))
            {
                ShowRdpSaveResult(result);
            }

            return result;
        }
        catch (OperationCanceledException)
        {
            if (IsRdpClipboardSaveRequestCurrent(request))
            {
                ShowRdpClipboardActionNotice("RdpSaveFilesCanceled");
            }

            return null;
        }
        catch (Exception)
        {
            if (IsRdpClipboardSaveRequestCurrent(request))
            {
                ShowRdpClipboardActionNotice("RdpSaveFilesFailed");
            }

            return null;
        }
        finally
        {
            cancellation.Dispose();
            lock (_rdpClipboardActionGate)
            {
                if (ReferenceEquals(
                        _rdpClipboardSaveCancellation,
                        cancellation))
                {
                    _rdpClipboardSaveCancellation = null;
                    _rdpClipboardSaveRunning = false;
                    _rdpClipboardSaveRequest = null;
                }
            }

            NotifyRdpClipboardActionState();
        }
    }

    internal bool IsRdpClipboardSaveRequestCurrent(
        RdpClipboardSaveRequest request)
    {
        return Volatile.Read(ref _disposed) == 0 &&
               _connection is { } connection &&
               ReferenceEquals(connection, request.Connection) &&
               request.InputGeneration == Volatile.Read(ref _inputGeneration) &&
               IsConnected &&
               connection.ClipboardState == RdpClipboardState.Ready &&
               request.Files.Generation == connection.ClipboardGeneration;
    }

    private bool QueueRdpAutotypeKey(
        RdpInputEvent down,
        RdpInputEvent up,
        long generation,
        out bool queueFull)
    {
        queueFull = false;
        var held = QueueHeldInput(down);
        if (held.Status != RdpOperationStatus.Ok ||
            held.Generation != generation)
        {
            queueFull = held.Status == RdpOperationStatus.QueueFull;
            return false;
        }

        QueueInputRelease(up, generation);
        return true;
    }

    private static bool TryMapRdpAutotypeKey(
        PhysicalKey key,
        out RdpInputEvent down,
        out RdpInputEvent up)
    {
        down = default;
        up = default;
        return RdpInputMapping.TryMapKeyboard(
                   key,
                   release: false,
                   out down) &&
               RdpInputMapping.TryMapKeyboard(
                   key,
                   release: true,
                   out up);
    }

    private bool CanContinueRdpAutotype(
        IRdpSessionConnection connection,
        long generation,
        Func<bool> isContextCurrent,
        CancellationToken cancellationToken)
    {
        return !cancellationToken.IsCancellationRequested &&
               generation != 0 &&
               generation == Volatile.Read(ref _inputGeneration) &&
               ReferenceEquals(_connection, connection) &&
               CanSendInput &&
               isContextCurrent();
    }

    private bool IsRdpClipboardCopyCurrent(
        long generation,
        IRdpSessionConnection connection)
    {
        return Volatile.Read(ref _disposed) == 0 &&
               ReferenceEquals(_connection, connection) &&
               generation == Volatile.Read(ref _inputGeneration) &&
               IsConnected;
    }

    private RdpClipboardFileList? GetRdpClipboardFiles()
    {
        lock (_rdpClipboardActionGate)
        {
            if (_rdpClipboardSaveRequest is { } active)
            {
                return active.Files;
            }
        }

        return _connection?.ClipboardFiles;
    }

    private int GetRdpClipboardFileCount()
    {
        return GetRdpClipboardFiles()?.Files.Count ?? 0;
    }

    private void ShowRdpClipboardActionNotice(string resourceKey)
    {
        SetClipboardPasteNotice(Strings.Get(resourceKey));
    }

    private void ShowRdpAutotypeProgress(int completed, int total)
    {
        SetClipboardPasteNotice(
            Strings.Format(
                "RdpAutotypeProgress",
                completed,
                total));
    }

    private void ShowRdpSaveProgress(
        RdpClipboardSaveRequest request,
        RdpClipboardSaveProgress progress)
    {
        if (!IsRdpClipboardSaveRequestCurrent(request))
        {
            return;
        }

        SetClipboardPasteNotice(
            Strings.Format(
                "RdpSaveFilesProgress",
                progress.CompletedItems,
                progress.TotalItems,
                progress.RelativePath ?? string.Empty));
    }

    private void ShowRdpSaveResult(RdpClipboardSaveResult result)
    {
        var saved = result.Items.Count(
            item => item.State == RdpClipboardSaveItemState.Saved);
        var total = result.Items.Count;
        switch (result.State)
        {
            case RdpClipboardSaveState.Completed:
                SetClipboardPasteNotice(
                    Strings.Format("RdpSaveFilesCompleted", saved, total));
                break;
            case RdpClipboardSaveState.Partial:
                SetClipboardPasteNotice(
                    Strings.Format("RdpSaveFilesPartial", saved, total));
                break;
            case RdpClipboardSaveState.Canceled:
                SetClipboardPasteNotice(
                    Strings.Format("RdpSaveFilesCanceledCount", saved, total));
                break;
            default:
                ShowRdpClipboardActionNotice(
                    DescribeRdpSaveFailure(result.Failure));
                break;
        }
    }

    private static string DescribeRdpSaveFailure(
        RdpClipboardSaveFailure failure)
    {
        return Strings.Get(failure switch
        {
            RdpClipboardSaveFailure.Unavailable =>
                "RdpSaveFilesUnavailable",
            RdpClipboardSaveFailure.FormatUnavailable =>
                "RdpSaveFilesFormatUnavailable",
            RdpClipboardSaveFailure.StaleGeneration =>
                "RdpSaveFilesStale",
            RdpClipboardSaveFailure.FileTooLarge or
                RdpClipboardSaveFailure.RequestLimit =>
                "RdpSaveFilesTooLarge",
            RdpClipboardSaveFailure.Timeout =>
                "RdpSaveFilesTimedOut",
            RdpClipboardSaveFailure.InvalidPath =>
                "RdpSaveFilesInvalidPath",
            RdpClipboardSaveFailure.Conflict =>
                "RdpSaveFilesConflict",
            RdpClipboardSaveFailure.Busy =>
                "RdpSaveFilesBusy",
            _ => "RdpSaveFilesFailed",
        });
    }

    private void ObserveRdpClipboardContent()
    {
        var remoteClipboard = _connection;
        lock (_rdpClipboardActionGate)
        {
            if (ReferenceEquals(
                    _observedRdpClipboard,
                    remoteClipboard))
            {
                return;
            }

            if (_observedRdpClipboard is { } previous)
            {
                if (_observedRdpClipboardTextHandler is { } previousTextHandler)
                {
                    previous.ClipboardTextReceived -= previousTextHandler;
                }

                if (_observedRdpClipboardFilesHandler is { } previousFilesHandler)
                {
                    previous.ClipboardFilesReceived -= previousFilesHandler;
                }
            }

            _observedRdpClipboard = remoteClipboard;
            if (remoteClipboard is null)
            {
                _observedRdpClipboardTextHandler = null;
                _observedRdpClipboardFilesHandler = null;
                return;
            }

            void NotifyClipboardChanged()
            {
                if (Dispatcher.UIThread.CheckAccess())
                {
                    NotifyRdpClipboardActionState();
                }
                else
                {
                    Dispatcher.UIThread.Post(NotifyRdpClipboardActionState);
                }
            }

            _observedRdpClipboardTextHandler = _ => NotifyClipboardChanged();
            _observedRdpClipboardFilesHandler = _ => NotifyClipboardChanged();
            remoteClipboard.ClipboardTextReceived +=
                _observedRdpClipboardTextHandler;
            remoteClipboard.ClipboardFilesReceived +=
                _observedRdpClipboardFilesHandler;
        }
    }

    private void NotifyRdpClipboardActionState()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(NotifyRdpClipboardActionState);
            return;
        }

        OnPropertyChanged(nameof(CanUseRdpCopy));
        OnPropertyChanged(nameof(CanUseRdpAutotype));
        OnPropertyChanged(nameof(CanUseRdpSaveFiles));
        OnPropertyChanged(nameof(IsRdpClipboardCopyRunning));
        OnPropertyChanged(nameof(IsRdpAutotypeRunning));
        OnPropertyChanged(nameof(IsRdpClipboardSaveRunning));
        OnPropertyChanged(nameof(RdpCopyToolTip));
        OnPropertyChanged(nameof(RdpAutotypeToolTip));
        OnPropertyChanged(nameof(RdpSaveFilesHeader));
        OnPropertyChanged(nameof(RdpSaveFilesToolTip));
    }

    private static void TryCancel(CancellationTokenSource? cancellation)
    {
        if (cancellation is null)
        {
            return;
        }

        try
        {
            cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }
}

internal sealed record RdpClipboardSaveRequest(
    IRdpSessionConnection Connection,
    long InputGeneration,
    RdpClipboardFileList Files);

internal enum RdpClipboardActionFailure
{
    None,
    Unavailable,
    ClipboardUnavailable,
    NoFiles,
    Stale,
}
