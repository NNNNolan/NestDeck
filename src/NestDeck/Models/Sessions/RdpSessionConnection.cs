using NestDeck.Core.Events;
using NestDeck.Core.Hosts;
using NestDeck.Rdp;
using NestDeck.Services.Events;
using NestDeck.Services.Sessions;
using NestDeck.ViewModels.Settings;

namespace NestDeck.Models.Sessions;

public interface IRdpSessionConnectionFactory
{
    Task<IRdpSessionConnection> CreateAsync(
        HostProfile host,
        Guid sessionId,
        IRdpConnectionInteraction interaction,
        RdpCertificateVerifier certificateVerifier,
        CancellationToken cancellationToken);
}

public interface IRdpSessionConnection : IAsyncDisposable
{
    RdpSessionState State { get; }

    RdpFrameInfo? LatestFrame { get; }

    RdpClipboardState ClipboardState { get; }

    ulong ClipboardGeneration { get; }

    RdpClipboardFileList? ClipboardFiles { get; }

    event Action<RdpSessionStatus>? StatusChanged;

    event Action<RdpFrameInfo>? FrameUpdated;

    event Action<RdpSessionFault>? Faulted;

    event Action<RdpClipboardState>? ClipboardStateChanged;

    event Action<RdpClipboardText>? ClipboardTextReceived;

    event Action<RdpClipboardFileList>? ClipboardFilesReceived;

    void Start();

    void Cancel(RdpCancelReason reason);

    Task RequestResizeAsync(
        int width,
        int height,
        int scalePercent,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException("This RDP connection does not support viewport resizing.");

    Task SetDisplayUpdatesAsync(
        bool visible,
        CancellationToken cancellationToken = default) => Task.CompletedTask;

    RdpOperationStatus QueueInput(RdpInputEvent input);

    Task<RdpClipboardPublicationResult> PublishClipboardTextAsync(
        string text,
        CancellationToken cancellationToken);

    Task<RdpClipboardPublicationResult> PublishClipboardFilesAsync(
        IReadOnlyList<string> localPaths,
        CancellationToken cancellationToken);

    void CancelClipboardPublication();

    Task<RdpClipboardSaveResult> SaveClipboardFilesAsync(
        RdpClipboardFileList files,
        string destinationDirectory,
        RdpClipboardSaveOptions? options = null,
        IProgress<RdpClipboardSaveProgress>? progress = null,
        CancellationToken cancellationToken = default);

    RdpFrameReadResult CopyFrame(
        Span<byte> destination,
        int destinationStride,
        RdpPixelRect? region = null,
        RdpFrameInfo? expectedFrame = null);
}

internal sealed class RdpSessionConnectionFactory(
    RdpSessionFactory factory,
    RdpCertificateTrustService certificateTrust,
    IEventLogService eventLog,
    AppearanceSettingsViewModel settings,
    TimeProvider clock) : IRdpSessionConnectionFactory
{
    public async Task<IRdpSessionConnection> CreateAsync(
        HostProfile host,
        Guid sessionId,
        IRdpConnectionInteraction interaction,
        RdpCertificateVerifier certificateVerifier,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(certificateVerifier);
        var events = new RdpConnectionEventLog(eventLog, clock, host.Id, sessionId);
        RdpSession? session = null;
        try
        {
            var preferences = settings.SavedPreferences;
            var sharing = preferences.ShareRdpDrives
                ? new RdpDriveSharing(OperatingSystem.IsWindows(), preferences.RdpSharedFolders ?? [])
                : null;
            session = await factory.CreateSessionAsync(host, interaction, sharing, cancellationToken)
                .ConfigureAwait(false);
            session.CertificateVerifier = certificateTrust.CreateVerifier(certificateVerifier, cancellationToken);
            events.Attach(session);
            return new RdpSessionConnection(session, events);
        }
        catch (Exception exception)
        {
            await events.RecordCreationFailureAsync(exception).ConfigureAwait(false);
            if (session is not null)
            {
                await session.DisposeAsync().ConfigureAwait(false);
            }

            throw;
        }
    }
}

internal sealed class RdpSessionConnection(
    RdpSession session,
    RdpConnectionEventLog events) : IRdpSessionConnection
{
    public RdpSessionState State => session.State;

    public RdpFrameInfo? LatestFrame => session.LatestFrame;

    public RdpClipboardState ClipboardState => session.ClipboardState;

    public event Action<RdpSessionStatus>? StatusChanged
    {
        add => session.StatusChanged += value;
        remove => session.StatusChanged -= value;
    }

    public event Action<RdpFrameInfo>? FrameUpdated
    {
        add => session.FrameUpdated += value;
        remove => session.FrameUpdated -= value;
    }

    public event Action<RdpSessionFault>? Faulted
    {
        add => session.Faulted += value;
        remove => session.Faulted -= value;
    }

    public event Action<RdpClipboardState>? ClipboardStateChanged
    {
        add => session.ClipboardStateChanged += value;
        remove => session.ClipboardStateChanged -= value;
    }

    public ulong ClipboardGeneration => session.ClipboardGeneration;

    public RdpClipboardFileList? ClipboardFiles => session.ClipboardFiles;

    public event Action<RdpClipboardText>? ClipboardTextReceived
    {
        add => session.ClipboardTextReceived += value;
        remove => session.ClipboardTextReceived -= value;
    }

    public event Action<RdpClipboardFileList>? ClipboardFilesReceived
    {
        add => session.ClipboardFilesReceived += value;
        remove => session.ClipboardFilesReceived -= value;
    }

    public void Start() => session.Start();

    public void Cancel(RdpCancelReason reason) => session.Cancel(reason);

    public Task RequestResizeAsync(
        int width,
        int height,
        int scalePercent,
        CancellationToken cancellationToken) =>
        session.RequestResizeAsync(width, height, scalePercent, cancellationToken);

    public Task SetDisplayUpdatesAsync(
        bool visible,
        CancellationToken cancellationToken = default) =>
        session.SetDisplayUpdatesAsync(visible, cancellationToken);

    public RdpOperationStatus QueueInput(RdpInputEvent input) =>
        session.QueueInput(input);

    public Task<RdpClipboardPublicationResult> PublishClipboardTextAsync(
        string text,
        CancellationToken cancellationToken) =>
        session.PublishClipboardTextAsync(text, cancellationToken);

    public Task<RdpClipboardPublicationResult> PublishClipboardFilesAsync(
        IReadOnlyList<string> localPaths,
        CancellationToken cancellationToken) =>
        session.PublishClipboardFilesAsync(localPaths, cancellationToken);

    public void CancelClipboardPublication() =>
        session.CancelClipboardPublication();

    public Task<RdpClipboardSaveResult> SaveClipboardFilesAsync(
        RdpClipboardFileList files,
        string destinationDirectory,
        RdpClipboardSaveOptions? options = null,
        IProgress<RdpClipboardSaveProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        session.SaveClipboardFilesAsync(
            files,
            destinationDirectory,
            options,
            progress,
            cancellationToken);

    public RdpFrameReadResult CopyFrame(
        Span<byte> destination,
        int destinationStride,
        RdpPixelRect? region = null,
        RdpFrameInfo? expectedFrame = null)
    {
        return session.CopyFrame(
            destination,
            destinationStride,
            region,
            expectedFrame);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            await events.FlushAsync().ConfigureAwait(false);
        }
    }
}
