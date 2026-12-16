using System.Diagnostics;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Remote.Rdp;
using Remote.UI.Models.Sessions;

namespace Remote.UI.ViewModels.Sessions;

public sealed partial class RdpSessionTabViewModel
{
    private static readonly TimeSpan FramePresentationInterval =
        TimeSpan.FromMilliseconds(1000d / 60d);
    private DispatcherTimer? _framePresentationTimer;
    private bool _isPresentationVisible;
    private bool _isWindowActive;
    private int _framePresentationEnabled;
    private int _framePumpScheduled;
    private int _displayUpdateGeneration;
    private Task _displayUpdateTask = Task.CompletedTask;
    private long _lastFramePresentationTimestamp;
    private long _framePresentationGeneration;
    private WriteableBitmap? _cachedFrameBitmap;

    internal bool HasCachedFrameBitmap => _cachedFrameBitmap is not null;

    internal WriteableBitmap? TakeCachedFrameBitmap()
    {
        var bitmap = _cachedFrameBitmap;
        _cachedFrameBitmap = null;
        return bitmap;
    }

    internal bool TryRetainCachedFrameBitmap(WriteableBitmap bitmap)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        if (Volatile.Read(ref _disposed) != 0 ||
            State != RdpSessionState.Connected ||
            !HasRemoteFrame)
        {
            return false;
        }

        _cachedFrameBitmap?.Dispose();
        _cachedFrameBitmap = bitmap;
        return true;
    }

    internal void ReleaseCachedFrameBitmap()
    {
        _cachedFrameBitmap?.Dispose();
        _cachedFrameBitmap = null;
    }

    internal void SetPresentationContext(
        bool visible,
        bool windowActive)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            throw new InvalidOperationException(
                "The RDP presentation context must change on the UI thread.");
        }

        if (_isPresentationVisible != visible ||
            _isWindowActive != windowActive)
        {
            InvalidateFramePresentation();
        }

        _isPresentationVisible = visible;
        _isWindowActive = windowActive;
        UpdateDisplayUpdates();

        RefreshFramePresentation();
        if (IsFramePresentationActive())
        {
            RequestFrameRedraw();
        }
    }

    private void UpdateDisplayUpdates() =>
        SetDisplayUpdates(
            _connection,
            _isPresentationVisible && _isWindowActive && IsSelected);

    private void RefreshFramePresentation()
    {
        var active = IsFramePresentationActive();
        Volatile.Write(
            ref _framePresentationEnabled,
            active ? 1 : 0);
        if (!active)
        {
            ClearPendingFrame();
            StopFramePresentation();
            return;
        }

        if (HasPendingFrame())
        {
            ScheduleFramePump();
            return;
        }

        StopFramePresentation();
        if (HasPendingFrame())
        {
            ScheduleFramePump();
        }
    }

    private bool IsFramePresentationActive()
    {
        return Volatile.Read(ref _disposed) == 0 &&
               IsSelected &&
               State == RdpSessionState.Connected &&
               _isPresentationVisible &&
               _isWindowActive;
    }

    private void SetDisplayUpdates(
        IRdpSessionConnection? connection,
        bool visible)
    {
        var generation = Interlocked.Increment(
            ref _displayUpdateGeneration);
        if (connection is null)
        {
            return;
        }

        var updateTask = ApplyDisplayUpdatesAfterAsync(
            _displayUpdateTask,
            connection,
            visible,
            generation);
        _displayUpdateTask = updateTask;
        _ = ObserveDisplayUpdatesAsync(updateTask);
    }

    private async Task ApplyDisplayUpdatesAfterAsync(
        Task previousUpdate,
        IRdpSessionConnection connection,
        bool visible,
        int generation)
    {
        try
        {
            await previousUpdate.ConfigureAwait(false);
        }
        catch (Exception)
        {
        }

        if (generation != Volatile.Read(ref _displayUpdateGeneration) ||
            !ReferenceEquals(_connection, connection) ||
            Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            await connection.SetDisplayUpdatesAsync(visible, _lifetime.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (generation == Volatile.Read(ref _displayUpdateGeneration) &&
                ReferenceEquals(_connection, connection) &&
                Volatile.Read(ref _disposed) == 0)
            {
                RunOnUiThread(() => PresentFailure(exception));
            }
        }
    }

    private static async Task ObserveDisplayUpdatesAsync(Task updateTask)
    {
        try
        {
            await updateTask.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            System.Diagnostics.Trace.TraceError(
                "RDP display update transition failed: {0}",
                exception);
        }
    }

    private DispatcherTimer EnsureFramePresentationTimer()
    {
        if (_framePresentationTimer is { } timer)
        {
            return timer;
        }

        var generation = Volatile.Read(
            ref _framePresentationGeneration);
        return _framePresentationTimer = new DispatcherTimer(
            FramePresentationInterval,
            DispatcherPriority.Render,
            (sender, e) => PresentLatestFrame(
                generation,
                sender,
                e));
    }

    private void StopFramePresentation()
    {
        Interlocked.Exchange(ref _framePumpScheduled, 0);
        _framePresentationTimer?.Stop();
    }

    private void PresentLatestFrame(
        long generation,
        object? sender,
        EventArgs e)
    {
        if (generation != Volatile.Read(
                ref _framePresentationGeneration))
        {
            (sender as DispatcherTimer)?.Stop();
            return;
        }

        Interlocked.Exchange(ref _framePumpScheduled, 0);
        _framePresentationTimer?.Stop();
        if (!IsFramePresentationActive())
        {
            ClearPendingFrame();
            return;
        }

        if (_lastFramePresentationTimestamp != 0 &&
            Stopwatch.GetElapsedTime(_lastFramePresentationTimestamp) <
            FramePresentationInterval)
        {
            StartScheduledFramePump(generation);
            return;
        }

        RdpFrameInfo? frame;
        lock (_frameGate)
        {
            frame = _pendingFrame;
            _pendingFrame = null;
        }

        if (frame is not null)
        {
            _lastFramePresentationTimestamp = Stopwatch.GetTimestamp();
            FrameAvailable?.Invoke(this, EventArgs.Empty);
            RefreshFramePresentation();
        }
    }

    private bool HasPendingFrame()
    {
        lock (_frameGate)
        {
            return _pendingFrame.HasValue;
        }
    }

    private void ScheduleFramePump()
    {
        var generation = Volatile.Read(
            ref _framePresentationGeneration);
        if (Volatile.Read(ref _framePresentationEnabled) == 0 ||
            Interlocked.CompareExchange(
                ref _framePumpScheduled,
                1,
                0) != 0)
        {
            return;
        }

        if (generation != Volatile.Read(
                ref _framePresentationGeneration) ||
            Volatile.Read(ref _framePresentationEnabled) == 0)
        {
            Interlocked.Exchange(ref _framePumpScheduled, 0);
            return;
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            StartScheduledFramePump(generation);
            return;
        }

        Dispatcher.UIThread.Post(
            () => StartScheduledFramePump(generation));
    }

    private void StartScheduledFramePump(long generation)
    {
        if (generation != Volatile.Read(
                ref _framePresentationGeneration))
        {
            return;
        }

        if (!IsFramePresentationActive() ||
            !HasPendingFrame())
        {
            StopFramePresentation();
            if (IsFramePresentationActive() &&
                HasPendingFrame())
            {
                ScheduleFramePump();
            }

            return;
        }

        Interlocked.Exchange(ref _framePumpScheduled, 1);
        var timer = EnsureFramePresentationTimer();
        if (timer.IsEnabled)
        {
            return;
        }

        var remaining = _lastFramePresentationTimestamp == 0
            ? TimeSpan.Zero
            : FramePresentationInterval - Stopwatch.GetElapsedTime(
                _lastFramePresentationTimestamp);
        timer.Interval = remaining > TimeSpan.Zero
            ? remaining
            : TimeSpan.FromMilliseconds(1);
        timer.Start();
    }

    private void QueueFrameForPresentation(
        RdpFrameInfo frame,
        long generation)
    {
        if (generation != Volatile.Read(
                ref _framePresentationGeneration) ||
            Volatile.Read(ref _framePresentationEnabled) == 0)
        {
            return;
        }

        lock (_frameGate)
        {
            if (generation != Volatile.Read(
                    ref _framePresentationGeneration) ||
                Volatile.Read(ref _framePresentationEnabled) == 0)
            {
                return;
            }

            _pendingFrame = frame;
        }

        ScheduleFramePump();
    }

    private void InvalidateFramePresentation()
    {
        Interlocked.Increment(ref _framePresentationGeneration);
        ClearPendingFrame();
        StopFramePresentation();
        _framePresentationTimer = null;
    }
}
