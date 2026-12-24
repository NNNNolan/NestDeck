using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using NestDeck.Core.Connections;
using NestDeck.Core.Hosts;
using NestDeck.Services.Sessions;
using NestDeck.Models.Sessions;
using NestDeck.Resources;

namespace NestDeck.ViewModels.Sessions;

public sealed partial class SshMonitorViewModel : LocalizedObservableObject, IDisposable
{
    private const int TrendSeconds = 60;
    private static readonly TimeSpan SampleInterval = TimeSpan.FromSeconds(3);
    private static readonly string[] ByteUnits = ["B", "KB", "MB", "GB", "TB"];
    private readonly SshSessionRuntime _runtime;
    private CancellationTokenSource? _samplingCancellation;
    private Task? _samplingTask;
    private long _generation;
    private bool _isVisible;
    private bool _isSelected;
    private bool _isHostActive = true;
    private bool _canSample;
    private bool _hasData;
    private bool _restartRequested;
    private int _disposed;

    public SshMonitorViewModel(
        SshSessionRuntime runtime,
        HostProfile host,
        string endpoint)
    {
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        ArgumentNullException.ThrowIfNull(host);
        HostName = host.Name;
        Endpoint = endpoint ?? throw new ArgumentNullException(nameof(endpoint));
        _generation = runtime.Generation;

        Cpu = new SshMonitorMeterViewModel("SessionMonitorCpu");
        Memory = new SshMonitorMeterViewModel("SessionMonitorMemory");
        Swap = new SshMonitorMeterViewModel("SessionMonitorSwap");
        ResetMetricContent();
    }

    public Guid SessionId => _runtime.Id;

    public string HostName { get; }

    public string Endpoint { get; }

    public SshMonitorMeterViewModel Cpu { get; }

    public SshMonitorMeterViewModel Memory { get; }

    public SshMonitorMeterViewModel Swap { get; }

    public ObservableCollection<SshMonitorProcessRow> Processes { get; } = [];

    public ObservableCollection<SshMonitorDiskRow> Disks { get; } = [];

    public ObservableCollection<SshMonitorCombinedTrendPoint> CpuTrend { get; } = [];

    public ObservableCollection<SshMonitorNetworkTrendPoint> NetworkTrend { get; } = [];

    public bool HasProcesses => Processes.Count > 0;

    public bool HasNoProcesses => !HasProcesses;

    public bool HasDisks => Disks.Count > 0;

    public bool HasNoDisks => !HasDisks;

    public bool HasCpuTrend => CpuTrend.Count >= 2;

    public bool HasNoCpuTrend => !HasCpuTrend;

    public bool HasNetworkTrend => NetworkTrend.Count >= 2;

    public bool HasNoNetworkTrend => !HasNetworkTrend;

    public double ContentOpacity => IsStale ? 0.68 : 1;

    public string ConnectionStateLabel => IsConnected
        ? Strings.Get("SessionMonitorConnected")
        : Strings.Get("SessionMonitorDisconnected");

    public bool IsDisconnected => !IsConnected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDisconnected))]
    [NotifyPropertyChangedFor(nameof(ConnectionStateLabel))]
    private bool _isConnected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ContentOpacity))]
    private bool _isStale;

    private DisplayText _sampleStatus =
        new(new LocalizedMessage("SessionMonitorWaiting"));
    private DisplayText _sampleTimeLabel =
        new(new LocalizedMessage("SessionMonitorNoSample"));
    private DisplayText _uptimeValue = new(null);
    private DisplayText _loadValue = new(null);
    private DisplayText _networkName = new(null);
    private DisplayText _receivedRate = new(null);
    private DisplayText _transmittedRate = new(null);
    private DisplayText _processNotice = new(null);
    private DisplayText _diskNotice = new(null);

    public string SampleStatus => _sampleStatus.Text;

    public bool ShowSampleStatus => _sampleStatus.Message?.Key != "SessionMonitorLive";

    public string TrendPeriod => Strings.Format("SessionMonitorPeriod", TrendSeconds);

    public string ProcessCountLabel => Strings.Format("SessionMonitorTop", Processes.Count);

    public string SampleTimeLabel => _sampleTimeLabel.Text;

    public string UptimeValue => _uptimeValue.Text;

    public string LoadValue => _loadValue.Text;

    public string NetworkName => _networkName.Text;

    public string ReceivedRate => _receivedRate.Text;

    public string TransmittedRate => _transmittedRate.Text;

    public string ProcessNotice => _processNotice.Text;

    public string DiskNotice => _diskNotice.Text;

    public void SetVisible(bool visible)
    {
        if (Volatile.Read(ref _disposed) != 0 || _isVisible == visible)
        {
            return;
        }

        _isVisible = visible;
        if (visible)
        {
            RefreshActivity();
        }
        else
        {
            SuspendSampling();
        }
    }

    public void SetSelected(bool selected)
    {
        if (Volatile.Read(ref _disposed) != 0 || _isSelected == selected)
        {
            return;
        }

        _isSelected = selected;
        if (selected)
        {
            RefreshActivity();
        }
        else
        {
            SuspendSampling();
        }
    }

    public void SetHostActive(bool active)
    {
        if (Volatile.Read(ref _disposed) != 0 || _isHostActive == active)
        {
            return;
        }

        _isHostActive = active;
        if (active)
        {
            RefreshActivity();
        }
        else
        {
            SuspendSampling();
        }
    }

    public void SyncSession(
        SshSessionState state,
        long generation,
        bool canSample)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var generationChanged = generation != _generation;
        _generation = generation;
        _canSample = canSample;
        IsConnected = state == SshSessionState.Connected;

        if (generationChanged)
        {
            CancelSampling();
            ClearSample();
        }

        if (!IsConnected)
        {
            CancelSampling();
            if (_hasData)
            {
                IsStale = true;
                SetSampleStatus(new LocalizedMessage("SessionMonitorStale"));
            }
            else
            {
                IsStale = false;
                SetSampleStatus(DescribeConnectionState(state));
            }

            return;
        }

        if (!_canSample)
        {
            CancelSampling();
            IsStale = _hasData;
            SetSampleStatus(new LocalizedMessage("SessionMonitorUnsupported"));
            if (!_hasData)
            {
                ResetMetricContent(
                    new LocalizedMessage("SessionMonitorUnsupported"));
            }

            return;
        }

        RefreshActivity();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _isVisible = false;
        _isSelected = false;
        CancelSampling();
    }

    private bool CanSampleNow =>
        Volatile.Read(ref _disposed) == 0 &&
        _isVisible &&
        _isSelected &&
        _isHostActive &&
        IsConnected &&
        _canSample &&
        _runtime.CanSampleMonitor;

    private void RefreshActivity()
    {
        if (CanSampleNow)
        {
            StartSampling();
        }
        else
        {
            CancelSampling();
        }
    }

    private void StartSampling()
    {
        if (!CanSampleNow)
        {
            return;
        }

        if (!_hasData)
        {
            SetSampleStatus(new LocalizedMessage("SessionMonitorSampling"));
        }
        else if (IsStale)
        {
            SetSampleStatus(new LocalizedMessage("SessionMonitorUpdating"));
        }

        if (_samplingTask is { IsCompleted: false })
        {
            _restartRequested =
                _samplingCancellation?.IsCancellationRequested == true;
            return;
        }

        var cancellation = new CancellationTokenSource();
        _samplingCancellation = cancellation;
        _restartRequested = false;

        _samplingTask = RunSamplingAsync(cancellation);
    }

    private async Task RunSamplingAsync(CancellationTokenSource cancellation)
    {
        var token = cancellation.Token;
        try
        {
            while (!token.IsCancellationRequested && CanSampleNow)
            {
                try
                {
                    var sample = await _runtime
                        .SampleMonitorAsync(token);
                    if (token.IsCancellationRequested)
                    {
                        break;
                    }

                    if (sample.SessionId != _runtime.Id ||
                        sample.Generation != _runtime.Generation ||
                        sample.Generation != _generation)
                    {
                        break;
                    }

                    ApplySample(sample);
                }
                catch (OperationCanceledException)
                {
                    if (!token.IsCancellationRequested)
                    {
                        MarkSamplingFailure();
                    }

                    break;
                }
                catch (HostConnectionException)
                {
                    MarkSamplingFailure();
                    break;
                }
                catch (ObjectDisposedException)
                {
                    MarkSamplingFailure();
                    break;
                }
                catch (InvalidOperationException) when (!_runtime.CanSampleMonitor)
                {
                    MarkSamplingFailure();
                    break;
                }
                catch (IOException)
                {
                    MarkSamplingFailure();
                    break;
                }
                catch (TimeoutException)
                {
                    MarkSamplingFailure();
                    break;
                }

                if (!CanSampleNow)
                {
                    if (!token.IsCancellationRequested && _hasData)
                    {
                        IsStale = true;
                        SetSampleStatus(new LocalizedMessage(
                            "SessionMonitorStale"));
                    }

                    break;
                }

                await Task.Delay(SampleInterval, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        finally
        {
            cancellation.Dispose();
            if (ReferenceEquals(_samplingCancellation, cancellation))
            {
                _samplingCancellation = null;
            }

            _samplingTask = null;
            var restart = _restartRequested;
            _restartRequested = false;
            if (restart && CanSampleNow)
            {
                StartSampling();
            }
        }
    }

    private void CancelSampling()
    {
        try
        {
            _samplingCancellation?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void SuspendSampling()
    {
        CancelSampling();
        if (!IsConnected || !_canSample)
        {
            return;
        }

        IsStale = _hasData;
        SetSampleStatus(new LocalizedMessage(
            _hasData
                ? "SessionMonitorPaused"
                : "SessionMonitorWaiting"));
    }

    private void ApplySample(SshMonitorSample sample)
    {
        var cutoff = sample.SampledAt.AddSeconds(-TrendSeconds);
        while (CpuTrend.Count > 0 && CpuTrend[0].SampledAt < cutoff)
        {
            CpuTrend.RemoveAt(0);
        }
        while (NetworkTrend.Count > 0 && NetworkTrend[0].SampledAt < cutoff)
        {
            NetworkTrend.RemoveAt(0);
        }

        _hasData = true;
        IsStale = false;
        SetSampleTimeLabel(new LocalizedMessage(
            "SessionMonitorSampledAt",
            sample.SampledAt.ToLocalTime().ToString(
                "HH:mm:ss",
                CultureInfo.CurrentCulture)));

        SetUptimeValue(new DisplayText(
            sample.Uptime.Value is { } uptime
                ? FormatDuration(uptime.Duration)
                : ReadingMessage(sample.Uptime)));
        SetLoadValue(sample.Load.Value is { } load
            ? new DisplayText(new LocalizedMessage(
                "SessionMonitorLoad",
                string.Create(
                    CultureInfo.CurrentCulture,
                    $"{load.OneMinute:0.00} {load.FiveMinutes:0.00} {load.FifteenMinutes:0.00}")))
            : new DisplayText(ReadingMessage(sample.Load)));

        ApplyCpu(sample.Cpu);
        ApplyMemory(sample.Memory);
        ApplySwap(sample.Swap);
        ApplyProcesses(sample.Processes);
        ApplyNetwork(sample.NetworkInterfaces, sample.SampledAt);
        ApplyDisks(sample.Disks);
        ApplyCpuTrend(sample, sample.SampledAt);

        var readings = new[]
        {
            sample.Uptime.State,
            sample.Load.State,
            sample.Cpu.State,
            sample.Memory.State,
            sample.Swap.State,
            sample.Processes.State,
            sample.NetworkInterfaces.State,
            sample.Disks.State,
        };
        SetSampleStatus(new LocalizedMessage(
            readings.All(state => state == SshMonitorReadingState.Available)
                ? "SessionMonitorLive"
                : readings.Any(state => state == SshMonitorReadingState.Available)
                    ? "SessionMonitorPartial"
                    : "SessionMonitorSamplingUnavailable"));
    }

    private void ApplyCpu(SshMonitorReading<SshCpuMetrics> reading)
    {
        if (reading.Value is { } cpu)
        {
            var detail = new LocalizedMessage(
                "SessionMonitorCores",
                cpu.LogicalProcessorCount);
            if (cpu.UsagePercent is { } usage)
            {
                Cpu.Update(usage, new LocalizedMessage("SessionMonitorUsedCores",
                    (usage * cpu.LogicalProcessorCount / 100).ToString("0.#", CultureInfo.CurrentCulture),
                    cpu.LogicalProcessorCount));
                return;
            }

            Cpu.ShowPlaceholder(
                new LocalizedMessage("SessionMonitorNoData"),
                detail);
            return;
        }

        Cpu.ShowPlaceholder(ReadingMessage(reading));
    }

    private void ApplyMemory(SshMonitorReading<SshMemoryMetrics> reading)
    {
        if (reading.Value is { TotalBytes: > 0 } memory)
        {
            var percent = memory.UsedBytes * 100d / memory.TotalBytes;
            Memory.Update(
                percent,
                FormatBytePair(memory.UsedBytes, memory.TotalBytes));
            return;
        }

        Memory.ShowPlaceholder(
            reading.Value is null
                ? ReadingMessage(reading)
                : new LocalizedMessage("SessionMonitorNoData"));
    }

    private void ApplySwap(SshMonitorReading<SshSwapMetrics> reading)
    {
        if (reading.Value is { } swap)
        {
            var percent = swap.TotalBytes == 0
                ? 0
                : swap.UsedBytes * 100d / swap.TotalBytes;
            Swap.Update(
                percent,
                FormatBytePair(swap.UsedBytes, swap.TotalBytes));
            return;
        }

        Swap.ShowPlaceholder(ReadingMessage(reading));
    }

    private void ApplyProcesses(
        SshMonitorReading<IReadOnlyList<SshProcessMetrics>> reading)
    {
        Processes.Clear();
        if (reading.Value is { } processes)
        {
            foreach (var process in processes.Take(4))
            {
                Processes.Add(new SshMonitorProcessRow(
                    process.Name,
                    $"{process.CpuPercent:0.0}%",
                    FormatBytes(process.ResidentSetBytes)));
            }

            SetProcessNotice(processes.Count == 0
                ? new LocalizedMessage("SessionMonitorNoData")
                : null);
        }
        else
        {
            SetProcessNotice(ReadingMessage(reading));
        }

        OnPropertyChanged(nameof(HasProcesses));
        OnPropertyChanged(nameof(ProcessCountLabel));
        OnPropertyChanged(nameof(HasNoProcesses));
    }

    private void ApplyNetwork(
        SshMonitorReading<IReadOnlyList<SshNetworkInterfaceMetrics>> reading,
        DateTimeOffset sampledAt)
    {
        var network = reading.Value?.FirstOrDefault();
        if (network is null)
        {
            var unavailable = reading.Value is null
                ? ReadingMessage(reading)
                : new LocalizedMessage("SessionMonitorNoData");
            SetNetwork(
                unavailable,
                unavailable,
                unavailable);
            OnPropertyChanged(nameof(HasNetworkTrend));
            OnPropertyChanged(nameof(HasNoNetworkTrend));
            return;
        }

        if (!string.Equals(NetworkName, network.Name, StringComparison.Ordinal))
        {
            NetworkTrend.Clear();
        }

        SetNetwork(
            new DisplayText(null, network.Name),
            FormatRate(network.ReceivedBytesPerSecond),
            FormatRate(network.TransmittedBytesPerSecond));
        if (network.ReceivedBytesPerSecond is { } received &&
            network.TransmittedBytesPerSecond is { } transmitted)
        {
            NetworkTrend.Add(new SshMonitorNetworkTrendPoint(
                sampledAt,
                received,
                transmitted));
        }

        OnPropertyChanged(nameof(HasNetworkTrend));
        OnPropertyChanged(nameof(HasNoNetworkTrend));
    }

    private void ApplyDisks(
        SshMonitorReading<IReadOnlyList<SshDiskMetrics>> reading)
    {
        Disks.Clear();
        if (reading.Value is { } disks)
        {
            foreach (var disk in disks)
            {
                Disks.Add(new SshMonitorDiskRow(
                    disk.MountPoint,
                    FormatBytePair(disk.UsedBytes, disk.TotalBytes),
                    Math.Clamp(disk.UsedPercent, 0, 100)));
            }

            SetDiskNotice(disks.Count == 0
                ? new LocalizedMessage("SessionMonitorNoData")
                : null);
        }
        else
        {
            SetDiskNotice(ReadingMessage(reading));
        }

        OnPropertyChanged(nameof(HasDisks));
        OnPropertyChanged(nameof(HasNoDisks));
    }

    private void ApplyCpuTrend(
        SshMonitorSample sample,
        DateTimeOffset sampledAt)
    {
        if (sample.Cpu.Value?.UsagePercent is not { } cpu ||
            sample.Memory.Value is not { TotalBytes: > 0 } memory)
        {
            OnPropertyChanged(nameof(HasCpuTrend));
            OnPropertyChanged(nameof(HasNoCpuTrend));
            return;
        }

        CpuTrend.Add(new SshMonitorCombinedTrendPoint(
            sampledAt,
            cpu,
            memory.UsedBytes * 100d / memory.TotalBytes));
        OnPropertyChanged(nameof(HasCpuTrend));
        OnPropertyChanged(nameof(HasNoCpuTrend));
    }

    private void MarkSamplingFailure()
    {
        IsStale = _hasData;
        SetSampleStatus(new LocalizedMessage("SessionMonitorFailed"));
    }

    private void ClearSample()
    {
        _hasData = false;
        IsStale = false;
        SetSampleTimeLabel(new LocalizedMessage("SessionMonitorNoSample"));
        Processes.Clear();
        Disks.Clear();
        CpuTrend.Clear();
        NetworkTrend.Clear();
        ResetMetricContent();
        OnPropertyChanged(nameof(HasProcesses));
        OnPropertyChanged(nameof(HasNoProcesses));
        OnPropertyChanged(nameof(HasDisks));
        OnPropertyChanged(nameof(HasNoDisks));
        OnPropertyChanged(nameof(HasCpuTrend));
        OnPropertyChanged(nameof(HasNoCpuTrend));
        OnPropertyChanged(nameof(HasNetworkTrend));
        OnPropertyChanged(nameof(HasNoNetworkTrend));
    }

    private void ResetMetricContent(LocalizedMessage? placeholder = null)
    {
        var value = placeholder ?? new LocalizedMessage("SessionMonitorNoData");
        SetUptimeValue(new DisplayText(value));
        SetLoadValue(new DisplayText(value));
        Cpu.ShowPlaceholder(value);
        Memory.ShowPlaceholder(value);
        Swap.ShowPlaceholder(value);
        SetProcessNotice(value);
        SetNetwork(value, value, value);
        SetDiskNotice(value);
    }

    private static LocalizedMessage DescribeConnectionState(
        SshSessionState state) =>
        new(state switch
        {
            SshSessionState.Failed =>
                "SessionMonitorConnectionFailed",
            SshSessionState.Canceled =>
                "SessionMonitorConnectionCanceled",
            SshSessionState.Disconnected or SshSessionState.Closed =>
                "SessionMonitorDisconnected",
            _ => "SessionMonitorWaiting",
        });

    private static LocalizedMessage ReadingMessage<T>(
        SshMonitorReading<T> reading)
        where T : class =>
        new(reading.State switch
        {
            SshMonitorReadingState.Available =>
                "SessionMonitorNoData",
            SshMonitorReadingState.PermissionDenied =>
                "SessionMonitorPermissionDenied",
            SshMonitorReadingState.TimedOut =>
                "SessionMonitorTimedOut",
            SshMonitorReadingState.Malformed =>
                "SessionMonitorMalformed",
            SshMonitorReadingState.Unsupported =>
                "SessionMonitorUnsupported",
            _ => "SessionMonitorUnavailable",
        });

    private static LocalizedMessage FormatDuration(TimeSpan duration)
    {
        var days = Math.Max(0, duration.Days);
        var hours = Math.Max(0, duration.Hours);
        return new LocalizedMessage(
            "SessionMonitorUptimeValue",
            days,
            hours);
    }

    private static DisplayText FormatRate(double? bytesPerSecond) =>
        bytesPerSecond is { } rate
            ? new DisplayText(null, $"{FormatBytes(rate)}/s")
            : new DisplayText(
                new LocalizedMessage("SessionMonitorNoData"));

    private static string FormatBytes(double bytes)
    {
        var value = Math.Max(0, bytes);
        var unit = 0;
        while (value >= 1024 && unit < ByteUnits.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return string.Create(
            CultureInfo.CurrentCulture,
            $"{FormatScaled(value)} {ByteUnits[unit]}");
    }

    private static string FormatBytePair(double used, double total)
    {
        var unit = 0;
        while (total >= 1024 && unit < ByteUnits.Length - 1)
        {
            total /= 1024;
            used /= 1024;
            unit++;
        }

        return string.Create(
            CultureInfo.CurrentCulture,
            $"{FormatScaled(Math.Max(0, used))} / {FormatScaled(Math.Max(0, total))} {ByteUnits[unit][0]}");
    }

    private static string FormatScaled(double value)
    {
        var format = value >= 100 ? "0" : value >= 10 ? "0.0" : "0.##";
        return value.ToString(format, CultureInfo.CurrentCulture);
    }

    protected override void RefreshLocalizedProperties()
    {
        base.RefreshLocalizedProperties();
        OnPropertyChanged(nameof(ConnectionStateLabel));
        OnPropertyChanged(nameof(SampleStatus));
        OnPropertyChanged(nameof(SampleTimeLabel));
        OnPropertyChanged(nameof(UptimeValue));
        OnPropertyChanged(nameof(LoadValue));
        OnPropertyChanged(nameof(TrendPeriod));
        OnPropertyChanged(nameof(ProcessCountLabel));
        OnPropertyChanged(nameof(NetworkName));
        OnPropertyChanged(nameof(ReceivedRate));
        OnPropertyChanged(nameof(TransmittedRate));
        OnPropertyChanged(nameof(ProcessNotice));
        OnPropertyChanged(nameof(DiskNotice));
    }

    private void SetSampleStatus(LocalizedMessage message)
    {
        SetText(
            ref _sampleStatus,
            new DisplayText(message),
            nameof(SampleStatus));
        OnPropertyChanged(nameof(ShowSampleStatus));
    }

    private void SetSampleTimeLabel(LocalizedMessage message)
    {
        SetText(
            ref _sampleTimeLabel,
            new DisplayText(message),
            nameof(SampleTimeLabel));
    }

    private void SetUptimeValue(DisplayText value)
    {
        SetText(ref _uptimeValue, value, nameof(UptimeValue));
    }

    private void SetLoadValue(DisplayText value)
    {
        SetText(ref _loadValue, value, nameof(LoadValue));
    }

    private void SetProcessNotice(LocalizedMessage? message)
    {
        SetText(
            ref _processNotice,
            new DisplayText(message),
            nameof(ProcessNotice));
    }

    private void SetDiskNotice(LocalizedMessage? message)
    {
        SetText(
            ref _diskNotice,
            new DisplayText(message),
            nameof(DiskNotice));
    }

    private void SetNetwork(
        LocalizedMessage? message,
        LocalizedMessage? received,
        LocalizedMessage? transmitted)
    {
        SetNetwork(
            new DisplayText(message),
            new DisplayText(received),
            new DisplayText(transmitted));
    }

    private void SetNetwork(
        DisplayText name,
        DisplayText received,
        DisplayText transmitted)
    {
        SetText(ref _networkName, name, nameof(NetworkName));
        SetText(ref _receivedRate, received, nameof(ReceivedRate));
        SetText(ref _transmittedRate, transmitted, nameof(TransmittedRate));
    }

    private void SetText(
        ref DisplayText field,
        DisplayText value,
        string propertyName)
    {
        field = value;
        OnPropertyChanged(propertyName);
    }

    private sealed record DisplayText(
        LocalizedMessage? Message,
        string Raw = "")
    {
        public string Text => Message?.Text ?? Raw;
    }
}
