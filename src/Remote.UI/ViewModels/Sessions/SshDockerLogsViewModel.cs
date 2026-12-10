using CommunityToolkit.Mvvm.ComponentModel;
using Remote.Services.Sessions;
using Remote.UI.Models.Sessions;
using Remote.UI.Resources;

namespace Remote.UI.ViewModels.Sessions;

internal sealed partial class SshDockerLogsViewModel :
    SshDockerReadViewModel<SshDockerLogsResult>
{
    internal SshDockerLogsViewModel(
        Guid sessionId,
        long generation,
        string hostName,
        DockerContainerRow container,
        Func<long, string, CancellationToken, Task<SshDockerLogsResult>>
            load)
        : base(
            sessionId,
            generation,
            hostName,
            container,
            "DockerLogsWindowTitle",
            "DockerLogsLoading",
            "DockerLogsFailed",
            load)
    {
    }

    public string CardTitle => Strings.Format(
        "DockerLogCardTitle",
        ContainerName);

    protected override void RefreshLocalizedProperties()
    {
        base.RefreshLocalizedProperties();
        OnPropertyChanged(nameof(CardTitle));
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCopy))]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    private string _logText = string.Empty;

    [ObservableProperty]
    private bool _isTruncated;

    public bool CanCopy => LogText.Length > 0;

    public bool IsEmpty => LogText.Length == 0;

    protected override bool Matches(
        SshDockerLogsResult result,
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
        SshDockerLogsResult result) =>
        result.Status;

    protected override void ApplyAvailable(
        SshDockerLogsResult result)
    {
        LogText = result.Content ?? string.Empty;
        IsTruncated = result.Truncated;
    }

    protected override void ClearContent()
    {
        LogText = string.Empty;
        IsTruncated = false;
    }
}
