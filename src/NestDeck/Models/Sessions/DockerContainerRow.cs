using NestDeck.Services.Sessions;
using NestDeck.Resources;
using TKCode.Arc;

namespace NestDeck.Models.Sessions;

public enum DockerContainerDisplayState
{
    Running,
    Stopped,
    Stopping,
    Paused,
    Restarting,
    Removing,
    Other,
}

public sealed class DockerContainerRow : LocalizedObservableObject
{
    private string _name;
    private string _state;
    private string _image;
    private string _ports;
    private bool _isRunning;

    public DockerContainerRow(
        string id,
        string name,
        string state,
        string image,
        string ports,
        bool isRunning)
    {
        Id = id;
        _name = name;
        _state = state;
        _image = image;
        _ports = ports;
        _isRunning = isRunning;
    }

    public string Id { get; }

    public string Name => _name;

    public string State => _state;

    public string Image => _image;

    public string Ports => _ports;

    public bool IsRunning => _isRunning;

    public DockerUsage? Usage
    {
        get;
        internal set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(CpuText));
                OnPropertyChanged(nameof(MemoryText));
                OnPropertyChanged(nameof(MemoryLimit));
                OnPropertyChanged(nameof(MemoryPercent));
            }
        }
    }

    public string CpuText => Usage is null ? "—" : $"{Usage.CpuPercent:0.##}%";
    public string MemoryText => Usage is null ? "—" : FormatMemory(Usage.MemoryMiB);
    public string MemoryLimit => Usage is { LimitMiB: > 0 } ? FormatMemory(Usage.LimitMiB) : "—";
    public double MemoryPercent => Usage is { LimitMiB: > 0 } ? 100 * Usage.MemoryMiB / Usage.LimitMiB : 0;

    internal static string FormatMemory(double mib) =>
        mib >= 1024 ? $"{mib / 1024:0.##} GiB" : $"{mib:0.##} MiB";

    public DockerContainerDisplayState DisplayState =>
        (State ?? string.Empty).Trim()
        .ToLowerInvariant() switch
        {
            "running" => DockerContainerDisplayState.Running,
            "paused" => DockerContainerDisplayState.Paused,
            "restarting" => DockerContainerDisplayState.Restarting,
            "stopping" => DockerContainerDisplayState.Stopping,
            "removing" => DockerContainerDisplayState.Removing,
            "exited" or "created" or "dead" or "stopped" or "initialized" =>
                DockerContainerDisplayState.Stopped,
            _ when IsRunning => DockerContainerDisplayState.Running,
            _ => DockerContainerDisplayState.Other,
        };

    public string StateText => DisplayState switch
    {
        DockerContainerDisplayState.Running =>
            Strings.Get("DockerRunning"),
        DockerContainerDisplayState.Stopped =>
            Strings.Get("DockerStopped"),
        DockerContainerDisplayState.Stopping =>
            Strings.Get("DockerStopping"),
        DockerContainerDisplayState.Paused =>
            Strings.Get("DockerPaused"),
        DockerContainerDisplayState.Restarting =>
            Strings.Get("DockerRestarting"),
        DockerContainerDisplayState.Removing =>
            Strings.Get("DockerRemoving"),
        _ when !string.IsNullOrWhiteSpace(State) => State.Trim(),
        _ => Strings.Get("DockerUnknownState"),
    };

    public BadgeTone StateTone => DisplayState switch
    {
        DockerContainerDisplayState.Running =>
            BadgeTone.Success,
        DockerContainerDisplayState.Paused or
            DockerContainerDisplayState.Stopping or
            DockerContainerDisplayState.Restarting =>
            BadgeTone.Warning,
        _ => BadgeTone.Neutral,
    };

    public string PortsText => string.IsNullOrWhiteSpace(Ports)
        ? Strings.Get("DockerUnmappedPorts")
        : Ports.Replace("->", " → ", StringComparison.Ordinal);

    protected override void RefreshLocalizedProperties()
    {
        OnPropertyChanged(nameof(StateText));
        OnPropertyChanged(nameof(PortsText));
    }

    public static DockerContainerRow From(SshDockerContainer container)
    {
        ArgumentNullException.ThrowIfNull(container);
        return new DockerContainerRow(
            container.Id,
            container.Name,
            container.State,
            container.Image,
            container.Ports,
            container.IsRunning);
    }

    internal void Apply(SshDockerContainer container)
    {
        ArgumentNullException.ThrowIfNull(container);
        if (!string.Equals(Id, container.Id, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "The container identity cannot change.",
                nameof(container));
        }

        Usage = null;
        var nameChanged = !string.Equals(
            _name,
            container.Name,
            StringComparison.Ordinal);
        var stateChanged = !string.Equals(
            _state,
            container.State,
            StringComparison.Ordinal);
        var imageChanged = !string.Equals(
            _image,
            container.Image,
            StringComparison.Ordinal);
        var portsChanged = !string.Equals(
            _ports,
            container.Ports,
            StringComparison.Ordinal);
        var runningChanged = _isRunning != container.IsRunning;
        if (!nameChanged &&
            !stateChanged &&
            !imageChanged &&
            !portsChanged &&
            !runningChanged)
        {
            return;
        }

        _name = container.Name;
        _state = container.State;
        _image = container.Image;
        _ports = container.Ports;
        _isRunning = container.IsRunning;

        if (nameChanged)
        {
            OnPropertyChanged(nameof(Name));
        }

        if (stateChanged)
        {
            OnPropertyChanged(nameof(State));
            OnPropertyChanged(nameof(DisplayState));
            OnPropertyChanged(nameof(StateText));
            OnPropertyChanged(nameof(StateTone));
        }

        if (imageChanged)
        {
            OnPropertyChanged(nameof(Image));
        }

        if (portsChanged)
        {
            OnPropertyChanged(nameof(Ports));
            OnPropertyChanged(nameof(PortsText));
        }

        if (runningChanged)
        {
            OnPropertyChanged(nameof(IsRunning));
            OnPropertyChanged(nameof(DisplayState));
            OnPropertyChanged(nameof(StateText));
            OnPropertyChanged(nameof(StateTone));
        }
    }
}
