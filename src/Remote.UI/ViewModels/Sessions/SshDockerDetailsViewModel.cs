using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Remote.Services.Sessions;
using Remote.UI.Models.Sessions;
using Remote.UI.Resources;
using TKCode.Arc;

namespace Remote.UI.ViewModels.Sessions;

internal sealed partial class SshDockerDetailsViewModel :
    SshDockerReadViewModel<SshDockerDetailsResult>
{
    private DockerContainerRow _container;
    private string? _userValue;
    private string? _workingDirectoryValue;
    private IReadOnlyList<string>? _mountValues;

    internal SshDockerDetailsViewModel(
        Guid sessionId,
        long generation,
        string hostName,
        DockerContainerRow container,
        Func<long, string, CancellationToken, Task<SshDockerDetailsResult>>
            load)
        : base(
            sessionId,
            generation,
            hostName,
            container,
            "DockerDetailsWindowTitle",
            "DockerDetailsLoading",
            "DockerDetailsFailed",
            load)
    {
        _container = container;
        ContainerIdText = ShortContainerId(container.Id);
    }

    public string ContainerIdText { get; }

    public string StateText => _container.StateText;

    public BadgeTone StateTone => _container.StateTone;

    public string ImageText => _container.Image;

    public string UserText => _userValue is null
        ? string.Empty
        : ValueOrUnavailable(_userValue);

    [ObservableProperty]
    private string _restartCountText = string.Empty;

    public string PortsText => _container.PortsText;

    public string WorkingDirectoryText => _workingDirectoryValue is null
        ? string.Empty
        : ValueOrUnavailable(_workingDirectoryValue);

    public string MountsText => _mountValues is null
        ? string.Empty
        : _mountValues.Count == 0
            ? Strings.Get("DockerNoMounts")
            : string.Join(Environment.NewLine, _mountValues);

    protected override void RefreshLocalizedProperties()
    {
        base.RefreshLocalizedProperties();
        OnPropertyChanged(nameof(StateText));
        OnPropertyChanged(nameof(PortsText));
        OnPropertyChanged(nameof(UserText));
        OnPropertyChanged(nameof(WorkingDirectoryText));
        OnPropertyChanged(nameof(MountsText));
    }

    protected override bool Matches(
        SshDockerDetailsResult result,
        long generation)
    {
        return result.SessionId == SessionId &&
            result.Generation == generation &&
            string.Equals(
                result.ContainerId,
                ContainerId,
                StringComparison.Ordinal);
    }

    protected override SshDockerReadStatus GetStatus(
        SshDockerDetailsResult result) =>
        result.Status;

    protected override void ApplyAvailable(
        SshDockerDetailsResult result)
    {
        var details = result.Details
            ?? throw new InvalidOperationException(
                "Available Docker details did not include details.");
        SetUserValue(details.User);
        RestartCountText = details.RestartCount.ToString(
            CultureInfo.InvariantCulture);
        SetWorkingDirectoryValue(details.WorkingDirectory);
        SetMountValues(details.Mounts);
    }

    protected override void ClearContent()
    {
        SetUserValue(null);
        RestartCountText = string.Empty;
        SetWorkingDirectoryValue(null);
        SetMountValues(null);
    }

    protected override void OnContainerUpdated(
        DockerContainerRow container)
    {
        _container = container;
        OnPropertyChanged(nameof(StateText));
        OnPropertyChanged(nameof(StateTone));
        OnPropertyChanged(nameof(ImageText));
        OnPropertyChanged(nameof(PortsText));
    }

    private void SetUserValue(string? value)
    {
        if (string.Equals(_userValue, value, StringComparison.Ordinal))
        {
            return;
        }

        _userValue = value;
        OnPropertyChanged(nameof(UserText));
    }

    private void SetWorkingDirectoryValue(string? value)
    {
        if (string.Equals(
                _workingDirectoryValue,
                value,
                StringComparison.Ordinal))
        {
            return;
        }

        _workingDirectoryValue = value;
        OnPropertyChanged(nameof(WorkingDirectoryText));
    }

    private void SetMountValues(IReadOnlyList<string>? values)
    {
        _mountValues = values;
        OnPropertyChanged(nameof(MountsText));
    }

    private static string ShortContainerId(string containerId) =>
        containerId.Length <= 12
            ? containerId
            : containerId[..12];

    private static string ValueOrUnavailable(string value) =>
        string.IsNullOrWhiteSpace(value)
            ? Strings.Get("DockerValueUnavailable")
            : value;
}
