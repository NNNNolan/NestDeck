using Avalonia;
using NestDeck.Core.Connections;
using NestDeck.Models.Sessions;
using NestDeck.Resources;
using NestDeck.Services.Sessions;
using NestDeck.Styles;
using NestDeck.ViewModels.Sessions;
using TKCode.Arc;

namespace NestDeck.Views.Sessions;

public partial class DockerShellWindow : ArcWindow
{
    private readonly SshDockerListViewModel _docker;
    private readonly DockerContainerRow _container;
    private readonly long _generation;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CancellationToken _token;
    private readonly TerminalPaneViewModel _terminal = new()
    {
        CommandCompletionEnabled = true,
    };
    private TaskCompletionSource<Exception?>? _terminalClosed;
    private string? _status;
    private bool _stopped;
    private bool _started;

    internal DockerShellWindow(
        SshDockerListViewModel docker,
        DockerContainerRow container)
    {
        _docker = docker;
        _container = container;
        _generation = docker.Generation;
        _token = _lifetime.Token;
        InitializeComponent();
        Palette.AttachWindow(this);
        DockerTitleIcon.Data = DockerWindow.TitleIconGeometry;
        ShellTerminalPane.DataContext = _terminal;
        _terminal.Closed += OnTerminalClosed;
        Palette.ThemeChanged += OnThemeChanged;
        Strings.CultureChanged += OnCultureChanged;
        Closed += OnClosed;
        ApplyTheme();
        SetStatus("DockerTerminalOpening");
        RefreshLabels();
    }

    internal async Task LoadAsync()
    {
        if (_stopped || _started)
        {
            return;
        }

        _started = true;
        var closed = new TaskCompletionSource<Exception?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        _terminalClosed = closed;
        DockerShellChannelAdapter? session = null;
        try
        {
            var channel = await _docker.OpenDockerTerminalAsync(
                _container,
                _generation,
                ShellTerminalPane.CurrentPtySize(),
                _token);
            if (_token.IsCancellationRequested)
            {
                await channel.DisposeAsync();
                return;
            }

            session = new DockerShellChannelAdapter(channel);
            await _terminal.AttachAsync(session);
            if (_token.IsCancellationRequested)
            {
                return;
            }

            SetStatus(null);
            var exception = await closed.Task.WaitAsync(_token);
            if (!_stopped)
            {
                SetStatus(GetFailureStatus(exception));
            }
        }
        catch (OperationCanceledException) when (_token.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (!_stopped)
            {
                SetStatus(GetFailureStatus(exception));
            }
        }
        finally
        {
            _terminalClosed = null;
            await CleanupAsync(session);
            _started = false;
            if (_stopped)
            {
                try
                {
                    await _terminal.DisposeAsync();
                }
                finally
                {
                    _lifetime.Dispose();
                }
            }
        }
    }

    private void OnTerminalClosed(
        TerminalPaneViewModel terminal,
        Exception? exception)
    {
        if (ReferenceEquals(terminal, _terminal))
        {
            _terminalClosed?.TrySetResult(exception);
        }
    }

    private async Task CleanupAsync(DockerShellChannelAdapter? session)
    {
        try
        {
            await _terminal.DetachAsync();
        }
        catch (Exception exception)
        {
            System.Diagnostics.Trace.TraceError(
                "Detaching the container terminal failed: {0}",
                exception);
        }

        if (session is null)
        {
            return;
        }

        try
        {
            await session.DisposeAsync();
        }
        catch (Exception exception)
        {
            System.Diagnostics.Trace.TraceError(
                "Disposing the container terminal failed: {0}",
                exception);
        }
    }

    private static string GetFailureStatus(Exception? exception) => exception switch
    {
        null => "DockerTerminalEnded",
        TimeoutException => "DockerTerminalTimedOut",
        SshDockerContainerNotRunningException => "DockerTerminalNotRunning",
        _ => "DockerTerminalFailed",
    };

    private void OnThemeChanged(object? sender, EventArgs args) => ApplyTheme();

    private void ApplyTheme() => _terminal.ApplyTheme();

    private void OnCultureChanged(object? sender, EventArgs args) => RefreshLabels();

    private void SetStatus(string? key)
    {
        _status = key;
        ShellStatus.Text = key is null ? string.Empty : Strings.Get(key);
        ShellStatus.IsVisible = key is not null;
    }

    private void RefreshLabels()
    {
        Title = Strings.Format("DockerTerminalTitle", _container.Name);
        ShellTitleBar.Title = Title;
        ShellTerminalPane.SetAccessibleName(Title);
        SetStatus(_status);
    }

    private void OnClosed(object? sender, EventArgs args)
    {
        _stopped = true;
        _lifetime.Cancel();
        Palette.ThemeChanged -= OnThemeChanged;
        Strings.CultureChanged -= OnCultureChanged;
        _terminal.Closed -= OnTerminalClosed;
        if (!_started)
        {
            _ = DisposeUnstartedAsync();
        }
    }

    private async Task DisposeUnstartedAsync()
    {
        try
        {
            await _terminal.DisposeAsync();
        }
        catch (Exception exception)
        {
            System.Diagnostics.Trace.TraceError(
                "Disposing the unstarted container terminal failed: {0}",
                exception);
        }
        finally
        {
            _lifetime.Dispose();
        }
    }

    private sealed class DockerShellChannelAdapter(
        ISshTerminalChannel channel) : ITerminalSession
    {
        private ISshTerminalChannel? _channel = channel;
        private int _connected = 1;

        public bool IsConnected => Volatile.Read(ref _connected) != 0;

        public async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            var active = _channel
                ?? throw new ObjectDisposedException(nameof(DockerShellChannelAdapter));
            try
            {
                var read = await active
                    .ReadAsync(buffer, cancellationToken)
                    .ConfigureAwait(false);
                if (read == 0)
                {
                    Disconnect();
                }

                return read;
            }
            catch
            {
                Disconnect();
                throw;
            }
        }

        public async ValueTask WriteAsync(
            ReadOnlyMemory<byte> data,
            CancellationToken cancellationToken = default)
        {
            var active = _channel;
            if (!IsConnected || active is null)
            {
                throw new ObjectDisposedException(nameof(DockerShellChannelAdapter));
            }

            try
            {
                await active
                    .WriteAsync(data, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch
            {
                Disconnect();
                throw;
            }
        }

        public ValueTask ResizeAsync(
            int columns,
            int rows,
            CancellationToken cancellationToken = default) =>
            ResizeAsync(
                new PtySize((uint)columns, (uint)rows),
                cancellationToken);

        public ValueTask ResizeAsync(
            PtySize size,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var active = _channel;
            if (!IsConnected || active is null)
            {
                throw new ObjectDisposedException(nameof(DockerShellChannelAdapter));
            }

            try
            {
                active.Resize(size);
            }
            catch
            {
                Disconnect();
                throw;
            }

            return ValueTask.CompletedTask;
        }

        public async ValueTask DisposeAsync()
        {
            Disconnect();
            var active = Interlocked.Exchange(ref _channel, null);
            if (active is not null)
            {
                await active.DisposeAsync().ConfigureAwait(false);
            }
        }

        private void Disconnect() =>
            Interlocked.Exchange(ref _connected, 0);
    }
}
