using System.Diagnostics;
using Avalonia.Threading;

namespace NestDeck.ViewModels.Sessions;

// Parsing and terminal replies stay synchronous. Only presentation can wait for the next frame.
internal sealed class TerminalFrameScheduler(Action<bool> publish)
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(1d / 60);
    private DispatcherTimer? _timer;
    private long _lastFrame;

    public void Request(bool force = false)
    {
        var remaining = Interval - Stopwatch.GetElapsedTime(_lastFrame);
        if (force || _lastFrame == 0 || remaining <= TimeSpan.Zero)
        {
            _timer?.Stop();
            _lastFrame = Stopwatch.GetTimestamp();
            publish(force);
            return;
        }

        if (_timer is null)
        {
            _timer = new DispatcherTimer(DispatcherPriority.Render);
            _timer.Tick += OnTick;
        }
        if (!_timer.IsEnabled)
        {
            _timer.Interval = remaining;
            _timer.Start();
        }
    }

    private void OnTick(object? sender, EventArgs args) => Flush();

    public void Flush()
    {
        if (_timer?.IsEnabled == true)
        {
            _timer.Stop();
            _lastFrame = Stopwatch.GetTimestamp();
            publish(false);
        }
    }

    public void Reset()
    {
        _timer?.Stop();
        _lastFrame = 0;
    }
}
