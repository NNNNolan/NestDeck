using System.Runtime.ExceptionServices;
using NestDeck.Core.Connections;
using NestDeck.Core.Hosts;
using NestDeck.Core.Security;
using NestDeck.Rdp;

namespace NestDeck.Services.Sessions;

/// <summary>
/// Creates unstarted RDP sessions after validating configuration and acquiring credentials.
/// </summary>
public sealed class RdpSessionFactory : IDisposable, IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly ISecretStore _storedSecrets;
    private readonly IRdpManagedSessionFactory _managedFactory;
    private readonly List<PendingSessionDisposal> _pendingDisposals = [];
    private int _disposed;

    public RdpSessionFactory(ISecretStore storedSecrets)
        : this(storedSecrets, RdpManagedSessionFactory.Instance)
    {
    }

    internal RdpSessionFactory(
        ISecretStore storedSecrets,
        IRdpManagedSessionFactory managedFactory)
    {
        _storedSecrets = storedSecrets ?? throw new ArgumentNullException(nameof(storedSecrets));
        _managedFactory = managedFactory ?? throw new ArgumentNullException(nameof(managedFactory));
    }

    /// <summary>
    /// Creates an unstarted session. The caller must subscribe to session events before starting it.
    /// </summary>
    public ValueTask<RdpSession> CreateSessionAsync(
        HostProfile host,
        IRdpConnectionInteraction interaction,
        CancellationToken cancellationToken) =>
        CreateSessionAsync(host, interaction, null, cancellationToken);

    public async ValueTask<RdpSession> CreateSessionAsync(
        HostProfile host,
        IRdpConnectionInteraction interaction,
        RdpDriveSharing? driveSharing,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(interaction);
        cancellationToken.ThrowIfCancellationRequested();
        if (host.Protocol != ConnectionProtocol.Rdp)
        {
            throw new HostConnectionException(
                HostConnectionError.Configuration,
                "The host is not configured for RDP.");
        }

        if (host.Id == Guid.Empty)
        {
            throw new HostConnectionException(
                HostConnectionError.Configuration,
                "The RDP host identifier is missing.");
        }

        ValidateCredentialStrategy(host.CredentialStrategy);
        var options = host.RdpOptions ?? new RdpOptions();
        var plan = CreatePlan(host, options, driveSharing);

        ThrowIfUnavailable(cancellationToken);

        SecretMaterial? desktopSecret = null;
        SecretMaterial? gatewaySecret = null;
        try
        {
            desktopSecret = await AcquireDesktopCredentialAsync(
                    host,
                    interaction,
                    cancellationToken)
                .ConfigureAwait(false);

            if (plan.Gateway is not null)
            {
                gatewaySecret = await AcquireGatewayCredentialAsync(
                        host,
                        options,
                        interaction,
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            RdpSession session;
            Task cleanup;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed != 0, this);
                cancellationToken.ThrowIfCancellationRequested();
                session = new RdpSession(
                    plan,
                    desktopSecret,
                    gatewaySecret,
                    _managedFactory);
                var pending = new PendingSessionDisposal(session);
                _pendingDisposals.Add(pending);
                if (_disposed == 0 && !cancellationToken.IsCancellationRequested)
                {
                    _pendingDisposals.Remove(pending);
                    return session;
                }

                cleanup = StartCleanupLocked(pending);
            }

            await cleanup.ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            ThrowIfDisposed();

            throw new InvalidOperationException(
                "The RDP session ownership could not be released to the caller.");
        }
        finally
        {
            gatewaySecret?.Dispose();
            desktopSecret?.Dispose();
        }
    }

    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    public async ValueTask DisposeAsync()
    {
        Task[] cleanupTasks;
        lock (_gate)
        {
            _disposed = 1;
            // Cleanup can complete synchronously and reentrantly remove its entry.
            var pending = _pendingDisposals.ToArray();
            cleanupTasks = pending
                .Select(StartCleanupLocked)
                .ToArray();
        }

        await AwaitCleanupTasksAsync(cleanupTasks).ConfigureAwait(false);
    }

    private static void ValidateCredentialStrategy(CredentialStrategy strategy)
    {
        if (!Enum.IsDefined(strategy))
        {
            throw new HostConnectionException(
                HostConnectionError.Configuration,
                "Unsupported RDP credential strategy.");
        }
    }

    private static RdpConnectionPlan CreatePlan(HostProfile host, RdpOptions options, RdpDriveSharing? driveSharing)
    {
        var endpoint = NetworkEndpoint.Create(host.Address, host.Port);
        if (!Enum.IsDefined(options.GatewayMode))
        {
            throw new HostConnectionException(
                HostConnectionError.Configuration,
                "Unsupported RDP gateway mode.");
        }

        RdpGateway? gateway = null;
        if (options.GatewayMode == RdpGatewayMode.Required)
        {
            var gatewayPort = options.GatewayPort ?? 443;
            var gatewayEndpoint = NetworkEndpoint.Create(options.GatewayHost, gatewayPort);
            gateway = new RdpGateway(
                gatewayEndpoint.Host,
                gatewayEndpoint.Port,
                options.GatewayUsername);
        }

        return new RdpConnectionPlan(
            endpoint.Host,
            endpoint.Port,
            host.Username,
            options.Domain,
            options.DesktopWidth,
            options.DesktopHeight,
            gateway)
        {
            DriveSharing = driveSharing
        };
    }

    private async ValueTask<SecretMaterial> AcquireDesktopCredentialAsync(
        HostProfile host,
        IRdpConnectionInteraction interaction,
        CancellationToken cancellationToken)
    {
        if (host.CredentialStrategy == CredentialStrategy.AskEveryTime)
        {
            return await RequestCredentialAsync(
                    new RdpCredentialRequest(host, RdpCredentialKind.Desktop),
                    interaction,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        return await AcquireStoredCredentialAsync(
                host,
                RdpCredentialKind.Desktop,
                host.CredentialReference,
                interaction,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private async ValueTask<SecretMaterial> AcquireGatewayCredentialAsync(
        HostProfile host,
        RdpOptions options,
        IRdpConnectionInteraction interaction,
        CancellationToken cancellationToken)
    {
        return await AcquireStoredCredentialAsync(
                host,
                RdpCredentialKind.Gateway,
                options.GatewayCredentialReference,
                interaction,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private async ValueTask<SecretMaterial> AcquireStoredCredentialAsync(
        HostProfile host,
        RdpCredentialKind kind,
        string? storedReference,
        IRdpConnectionInteraction interaction,
        CancellationToken cancellationToken)
    {
        ThrowIfUnavailable(cancellationToken);
        if (string.IsNullOrWhiteSpace(storedReference) ||
            !TryGetStoredReference(host, kind, storedReference, out var reference))
        {
            return await RequestCredentialAsync(
                    new RdpCredentialRequest(host, kind, ReferenceMissing: true),
                    interaction,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        SecretMaterial? stored;
        try
        {
            stored = await _storedSecrets
                .ResolveAsync(reference, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (SecretStoreException exception)
        {
            return await RequestCredentialAsync(
                    new RdpCredentialRequest(host, kind, StoreError: exception.Error),
                    interaction,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        if (stored is null)
        {
            return await RequestCredentialAsync(
                    new RdpCredentialRequest(host, kind, ReferenceMissing: true),
                    interaction,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        try
        {
            ThrowIfUnavailable(cancellationToken);
            return stored;
        }
        catch
        {
            stored.Dispose();
            throw;
        }
    }

    private static bool TryGetStoredReference(
        HostProfile host,
        RdpCredentialKind kind,
        string? value,
        out SecretReference reference)
    {
        return kind switch
        {
            RdpCredentialKind.Desktop =>
                HostSecretReferences.TryGetRdpLogin(host.Id, value, out reference),
            RdpCredentialKind.Gateway =>
                HostSecretReferences.TryGetRdpGateway(host.Id, value, out reference),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
    }

    private async ValueTask<SecretMaterial> RequestCredentialAsync(
        RdpCredentialRequest request,
        IRdpConnectionInteraction interaction,
        CancellationToken cancellationToken)
    {
        ThrowIfUnavailable(cancellationToken);
        var secret = await interaction
            .RequestCredentialAsync(request, cancellationToken)
            .ConfigureAwait(false);
        if (secret is not null)
        {
            try
            {
                ThrowIfUnavailable(cancellationToken);
                return secret;
            }
            catch
            {
                secret.Dispose();
                throw;
            }
        }

        ThrowIfUnavailable(cancellationToken);
        if (request.StoreError is { } storeError)
        {
            throw new HostConnectionException(
                HostConnectionError.Configuration,
                "The stored RDP credential is unavailable.",
                new SecretStoreException(
                    storeError,
                    "The system credential store could not provide the RDP credential."));
        }

        if (request.ReferenceMissing)
        {
            throw new HostConnectionException(
                HostConnectionError.Configuration,
                "The RDP credential reference is missing or invalid for this host.");
        }

        throw new OperationCanceledException("The RDP credential request was cancelled.");
    }

    private void ThrowIfUnavailable(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    }

    private Task StartCleanupLocked(PendingSessionDisposal pending)
    {
        if (pending.Cleanup is { } cleanup)
        {
            return cleanup;
        }

        var completion = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        pending.Cleanup = completion.Task;
        _ = CleanupPendingSessionAsync(pending, completion);
        return completion.Task;
    }

    private async Task CleanupPendingSessionAsync(
        PendingSessionDisposal pending,
        TaskCompletionSource completion)
    {
        try
        {
            await pending.Session.DisposeAsync().ConfigureAwait(false);
            lock (_gate)
            {
                _pendingDisposals.Remove(pending);
            }

            completion.TrySetResult();
        }
        catch (Exception exception)
        {
            lock (_gate)
            {
                pending.Cleanup = null;
            }

            completion.TrySetException(exception);
        }
    }

    private static async Task AwaitCleanupTasksAsync(Task[] cleanupTasks)
    {
        List<Exception>? failures = null;
        foreach (var cleanupTask in cleanupTasks)
        {
            try
            {
                await cleanupTask.ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                (failures ??= []).Add(exception);
            }
        }

        if (failures is null)
        {
            return;
        }

        if (failures.Count == 1)
        {
            ExceptionDispatchInfo.Capture(failures[0]).Throw();
        }

        throw new AggregateException(failures);
    }

    private sealed class PendingSessionDisposal
    {
        public PendingSessionDisposal(RdpSession session)
        {
            Session = session;
        }

        public RdpSession Session { get; }

        public Task? Cleanup { get; set; }
    }
}
