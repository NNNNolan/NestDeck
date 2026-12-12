using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Threading;
using Remote.Core.Connections;
using Remote.Services.Sessions;
using Remote.UI.Models.Sessions;
using Remote.UI.Resources;
using Remote.UI.Styles;
using Remote.UI.ViewModels.Sessions;
using TKCode.Arc;
using TKCode.Terminal.Avalonia;
using TKCode.Terminal.Core;

namespace Remote.UI.Views.Sessions;

public partial class DockerShellWindow : ArcWindow
{
    private readonly SshDockerListViewModel _docker;
    private readonly DockerContainerRow _container;
    private readonly long _generation;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CancellationToken _token;
    private readonly TerminalCore _emulator = TerminalCore.Create(
        new TerminalCoreOptions(new TerminalSize(120, 32, 8, 16)));
    private readonly InputEncoder _input = new();
    private ISshTerminalChannel? _channel;
    private string? _status;
    private bool _stopped;
    private bool _started;

    internal DockerShellWindow(SshDockerListViewModel docker, DockerContainerRow container)
    {
        _docker = docker;
        _container = container;
        _generation = docker.Generation;
        _token = _lifetime.Token;
        InitializeComponent();
        Palette.AttachWindow(this);
        DockerTitleIcon.Data = DockerWindow.TitleIconGeometry;
        ShellTerminal.Layers.Add(new SshTerminalPaneView.TerminalGlass(ShellTerminal));
        ShellTerminal.KeyPressed += OnTerminalKeyPressed;
        ShellTerminal.TextEntered += (_, text) => _ = SendAsync(Encoding.UTF8.GetBytes(text));
        ShellTerminal.SizeChanged += (_, _) => QueueResize();
        ShellTerminal.PropertyChanged += (_, args) =>
        {
            if (args.Property == TerminalView.FontFamilyProperty || args.Property == TerminalView.FontSizeProperty)
            {
                QueueResize();
            }
        };
        Palette.ThemeChanged += OnThemeChanged;
        Strings.CultureChanged += OnCultureChanged;
        Closed += OnClosed;
        ApplyTheme();
        SetStatus("DockerTerminalOpening");
        RefreshLabels();
    }

    internal async Task LoadAsync()
    {
        if (_stopped)
        {
            return;
        }

        _started = true;
        try
        {
            await using var channel = await _docker.OpenDockerTerminalAsync(
                _container, _generation, CurrentPtySize(), _token);
            if (_token.IsCancellationRequested)
            {
                return;
            }

            _channel = channel;
            ResizeTerminal();
            if (_token.IsCancellationRequested)
            {
                return;
            }

            SetStatus(null);
            ShellTerminal.Focus();
            var buffer = new byte[32 * 1024];
            while (!_token.IsCancellationRequested)
            {
                var read = await channel.ReadAsync(buffer, _token);
                if (_token.IsCancellationRequested)
                {
                    return;
                }

                if (read == 0)
                {
                    SetStatus("DockerTerminalEnded");
                    return;
                }

                _emulator.Write(buffer.AsSpan(0, read));
                ShellTerminal.Snapshot = _emulator.CaptureFrame(force: true);
            }
        }
        catch (OperationCanceledException) when (_token.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (!_stopped)
            {
                SetStatus(exception switch
                {
                    TimeoutException => "DockerTerminalTimedOut",
                    SshDockerContainerNotRunningException => "DockerTerminalNotRunning",
                    _ => "DockerTerminalFailed"
                });
            }
        }
        finally
        {
            _channel = null;
            if (_stopped)
            {
                _lifetime.Dispose();
            }

            _started = false;
        }
    }

    private void OnTerminalKeyPressed(object? sender, TerminalKeyEventArgs args)
    {
        if (_channel is null || _stopped || args.Handled)
        {
            return;
        }

        Span<byte> bytes = stackalloc byte[128];
        _input.Apply(_emulator.ReadInputModes());
        var input = args.Input;
        var count = _input.EncodeKey(in input, bytes);
        if (count > 0)
        {
            args.Handled = true;
            _ = SendAsync(bytes[..count].ToArray());
        }
    }

    private async Task SendAsync(byte[] bytes)
    {
        if (_channel is not { } channel || _stopped || _token.IsCancellationRequested)
        {
            return;
        }

        try
        {
            await channel.WriteAsync(bytes, _token);
        }
        catch (OperationCanceledException) when (_token.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            if (!_stopped && ReferenceEquals(_channel, channel))
            {
                FailTerminal();
            }
        }
    }

    private void QueueResize() => Dispatcher.UIThread.Post(ResizeTerminal, DispatcherPriority.Loaded);

    private void ResizeTerminal()
    {
        if (_stopped || _token.IsCancellationRequested ||
            ShellTerminal.Bounds.Width <= 32 || ShellTerminal.Bounds.Height <= 32)
        {
            return;
        }

        var size = ShellTerminal.GridSizeFor(ShellTerminal.Bounds.Size);
        _emulator.Resize(size);
        ShellTerminal.Snapshot = _emulator.CaptureFrame(force: true);
        try
        {
            _channel?.Resize(ToPtySize(size));
        }
        catch (Exception)
        {
            FailTerminal();
        }
    }

    private PtySize CurrentPtySize() =>
        ShellTerminal.Bounds.Width > 32 && ShellTerminal.Bounds.Height > 32
            ? ToPtySize(ShellTerminal.GridSizeFor(ShellTerminal.Bounds.Size))
            : new PtySize();

    private static PtySize ToPtySize(TerminalSize size) => new(
        (uint)Math.Clamp(size.Columns, 1, 1000),
        (uint)Math.Clamp(size.Rows, 1, 1000),
        (uint)Math.Max(0, size.Columns * size.CellWidth),
        (uint)Math.Max(0, size.Rows * size.CellHeight));

    private void FailTerminal()
    {
        _lifetime.Cancel();
        SetStatus("DockerTerminalFailed");
    }

    private void OnThemeChanged(object? sender, EventArgs args) => ApplyTheme();

    private void ApplyTheme()
    {
        if (_emulator.CaptureFrame(force: true) is not { } frame)
        {
            return;
        }

        _emulator.SetDefaultColors(frame.Palette with
        {
            Foreground = SshTerminalPaneViewModel.ReadColor("TerminalInk", frame.Palette.Foreground),
            Background = SshTerminalPaneViewModel.ReadColor("TerminalSurface", frame.Palette.Background),
            Cursor = SshTerminalPaneViewModel.ReadColor("TerminalCursor", frame.Palette.Cursor ?? frame.Palette.Foreground)
        }, Palette.IsDark ? ColorScheme.Dark : ColorScheme.Light);
        ShellTerminal.Snapshot = _emulator.CaptureFrame(force: true);
    }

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
        AutomationProperties.SetName(ShellTerminal, Title);
        SetStatus(_status);
    }

    private void OnClosed(object? sender, EventArgs args)
    {
        _stopped = true;
        _lifetime.Cancel();
        if (!_started)
        {
            _lifetime.Dispose();
        }

        Palette.ThemeChanged -= OnThemeChanged;
        Strings.CultureChanged -= OnCultureChanged;
        _input.Dispose();
        _emulator.Dispose();
    }
}
