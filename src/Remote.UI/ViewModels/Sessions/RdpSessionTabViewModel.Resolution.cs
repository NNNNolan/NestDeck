using Remote.Rdp;
using Remote.UI.Models.Sessions;
using Remote.UI.Resources;

namespace Remote.UI.ViewModels.Sessions;

public sealed partial class RdpSessionTabViewModel
{
    private readonly object _viewportGate = new();
    private (int Width, int Height, int ScalePercent)? _viewport;
    private long _viewportRevision;
    private long _viewportWorkerId;
    private Task? _viewportTask;
    private IRdpSessionConnection? _viewportConnection;

    internal void SetViewportSize(int width, int height, int scalePercent)
    {
        if (width is < 200 or > 8192 || height is < 200 or > 8192 ||
            (long)width * height > RdpConnectionPlan.MaximumDesktopPixels ||
            scalePercent is < 100 or > 500)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "Invalid RDP viewport size or scale.");
        }

        lock (_viewportGate)
        {
            if (_viewport == (width, height, scalePercent))
            {
                return;
            }

            _viewport = (width, height, scalePercent);
            _viewportRevision++;
        }

        _ = QueueViewportResize();
    }

    private Task QueueViewportResize()
    {
        lock (_viewportGate)
        {
            var connection = _connection;
            var attempt = _attempt;
            if (Volatile.Read(ref _disposed) != 0 || _viewport is null ||
                connection is null || attempt is null || attempt.IsCancellationRequested ||
                connection.State is not (RdpSessionState.Created or
                    RdpSessionState.Connecting or RdpSessionState.Connected))
            {
                return Task.CompletedTask;
            }

            if (ReferenceEquals(_viewportConnection, connection) && _viewportTask is not null)
            {
                return _viewportTask;
            }

            var workerId = ++_viewportWorkerId;
            var token = attempt.Token;
            _viewportConnection = connection;
            _viewportTask = Task.Run(() => ResizeViewportAsync(connection, workerId, token));
            return _viewportTask;
        }
    }

    private async Task ResizeViewportAsync(
        IRdpSessionConnection connection,
        long workerId,
        CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                if (connection.State == RdpSessionState.Connected)
                {
                    await Task.Delay(150, cancellationToken).ConfigureAwait(false);
                }

                (int Width, int Height, int ScalePercent) viewport;
                long revision;
                lock (_viewportGate)
                {
                    if (!ReferenceEquals(_connection, connection) || _viewport is null)
                    {
                        return;
                    }

                    viewport = _viewport.Value;
                    revision = _viewportRevision;
                }

                cancellationToken.ThrowIfCancellationRequested();
                var connected = connection.State == RdpSessionState.Connected;
                await connection.RequestResizeAsync(
                    viewport.Width, viewport.Height, viewport.ScalePercent, cancellationToken)
                    .ConfigureAwait(false);

                lock (_viewportGate)
                {
                    // A request cached during connection must be sent again after Connected.
                    if (revision == _viewportRevision &&
                        (connected || connection.State != RdpSessionState.Connected))
                    {
                        ClearViewportWorker(workerId);
                        return;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            if (!cancellationToken.IsCancellationRequested &&
                ReferenceEquals(_connection, connection))
            {
                SetNotice(Strings.Get("RdpResizeFailed"));
            }
        }
        finally
        {
            lock (_viewportGate)
            {
                ClearViewportWorker(workerId);
            }
        }
    }

    private void ClearViewportWorker(long workerId)
    {
        if (_viewportWorkerId == workerId)
        {
            _viewportTask = null;
            _viewportConnection = null;
        }
    }
}
