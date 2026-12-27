using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using NestDeck.Core.Connections;
using NestDeck.Core.Files;
using NestDeck.Core.Hosts;
using NestDeck.Core.Security;
using NestDeck.Data.Connections;
using NestDeck.Data.Hosts;
using NestDeck.Security;
using NestDeck.Services.Hosts;
using NestDeck.Sftp;
using NestDeck.Ssh;
using NestDeck.Ssh.OhMyPosh;

[assembly: InternalsVisibleTo("NestDeck.Services.Tests")]

namespace NestDeck.Services.Sessions;

public sealed class SshConnectionFactory :
    ISshConnectionFactory,
    ISftpConnectionFactory,
    IDisposable
{
    private readonly ISecretProvider _storedSecrets;
    private readonly IHostKeyTrustRepository _trustRepository;
    private readonly IHostStore? _hosts;
    private readonly SshConnectHandler _connectHandler;
    private readonly SftpConnectHandler _sftpConnectHandler;
    private readonly ConcurrentDictionary<NetworkEndpoint, SemaphoreSlim> _endpointLocks = new();
    private readonly bool _ownsDependencies;
    private int _disposed;

    public SshConnectionFactory(
        ISecretProvider storedSecrets,
        IHostKeyTrustRepository trustRepository,
        IHostStore? hosts = null)
        : this(
            storedSecrets,
            trustRepository,
            ConnectWithSshConnectorAsync,
            ownsDependencies: false,
            sftpConnectHandler: ConnectWithSftpConnectorAsync,
            hosts: hosts)
    {
    }

    internal SshConnectionFactory(
        ISecretProvider storedSecrets,
        IHostKeyTrustRepository trustRepository,
        SshConnectHandler connectHandler,
        bool ownsDependencies = false,
        SftpConnectHandler? sftpConnectHandler = null,
        IHostStore? hosts = null)
    {
        _storedSecrets = storedSecrets ?? throw new ArgumentNullException(nameof(storedSecrets));
        _trustRepository = trustRepository ?? throw new ArgumentNullException(nameof(trustRepository));
        _connectHandler = connectHandler ?? throw new ArgumentNullException(nameof(connectHandler));
        _sftpConnectHandler = sftpConnectHandler ?? ConnectWithSftpConnectorAsync;
        _ownsDependencies = ownsDependencies;
        _hosts = hosts;
    }

    public static SshConnectionFactory CreateDefault(string? databasePath = null)
    {
        databasePath ??= SqliteHostStore.GetDefaultDatabasePath();
        var repository = new SqliteHostKeyTrustRepository(databasePath);
        var hosts = new SqliteHostStore(databasePath);
        try
        {
            var secretStore = SystemSecretStore.CreateDefault();
            return new SshConnectionFactory(
                secretStore,
                repository,
                ConnectWithSshConnectorAsync,
                ownsDependencies: true,
                sftpConnectHandler: ConnectWithSftpConnectorAsync,
                hosts: hosts);
        }
        catch
        {
            hosts.Dispose();
            repository.Dispose();
            throw;
        }
    }

    public async ValueTask<ISshSessionConnection> ConnectAsync(
        HostProfile host,
        ISshConnectionInteraction interaction,
        IProgress<SshConnectionPhase>? progress,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(interaction);
        cancellationToken.ThrowIfCancellationRequested();
        if (host.Protocol != ConnectionProtocol.Ssh)
        {
            throw new HostConnectionException(
                HostConnectionError.Configuration,
                "The host is not configured for SSH.");
        }

        var scopedSecrets = new ScopedSecretProvider();
        try
        {
            progress?.Report(SshConnectionPhase.AwaitingCredentials);
            var spec = await CreateSpecAsync(
                host,
                interaction,
                scopedSecrets,
                cancellationToken).ConfigureAwait(false);
            return await ConnectRouteAsync(spec, async trust =>
            {
                var connection = await _connectHandler(
                        spec,
                        scopedSecrets,
                        trust,
                        interaction,
                        progress,
                        cancellationToken)
                    .ConfigureAwait(false)
                    ?? throw new InvalidOperationException("The SSH connection factory returned no connection.");
                return new ScopedSessionConnection(
                    connection,
                    scopedSecrets,
                    trust,
                    spec.Endpoint);
            }, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            scopedSecrets.Dispose();
            throw;
        }
    }

    public async ValueTask<ISftpDirectorySession> ConnectSftpAsync(
        HostProfile host,
        ISshConnectionInteraction interaction,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(interaction);
        cancellationToken.ThrowIfCancellationRequested();
        if (host.Protocol != ConnectionProtocol.Ssh)
        {
            throw new HostConnectionException(
                HostConnectionError.Configuration,
                "The host is not configured for SSH.");
        }

        var scopedSecrets = new ScopedSecretProvider();
        try
        {
            var spec = await CreateSpecAsync(
                host,
                interaction,
                scopedSecrets,
                cancellationToken).ConfigureAwait(false);
            var session = await ConnectRouteAsync(
                    spec,
                    trust => _sftpConnectHandler(spec, scopedSecrets, trust, interaction, cancellationToken),
                    cancellationToken)
                .ConfigureAwait(false)
                ?? throw new InvalidOperationException("The SFTP connection factory returned no session.");

            if (cancellationToken.IsCancellationRequested)
            {
                await session.DisposeAsync().ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
            }

            return session is IFileStorage storage
                ? new ScopedSftpStorageSession(session, storage, scopedSecrets)
                : new ScopedSftpSession(session, scopedSecrets);
        }
        catch
        {
            scopedSecrets.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0 || !_ownsDependencies)
        {
            return;
        }

        try
        {
            (_hosts as IDisposable)?.Dispose();
            if (_trustRepository is IDisposable repository)
            {
                repository.Dispose();
            }
        }
        finally
        {
            if (_storedSecrets is IDisposable secrets)
            {
                secrets.Dispose();
            }
        }
    }

    private async ValueTask<T> ConnectRouteAsync<T>(
        SshConnectionSpec spec,
        Func<HostKeyTrustService, ValueTask<T>> connect,
        CancellationToken cancellationToken)
    {
        // Each handshake snapshots trust for every hop. Lock in a global order even for reversed routes.
        var endpoints = spec.JumpHosts.Append(spec)
            .Select(static hop => hop.Endpoint)
            .Distinct()
            .OrderBy(static endpoint => endpoint.Host, StringComparer.Ordinal)
            .ThenBy(static endpoint => endpoint.Port);
        var held = new Stack<SemaphoreSlim>(spec.JumpHosts.Count + 1);
        try
        {
            foreach (var endpoint in endpoints)
            {
                var gate = _endpointLocks.GetOrAdd(endpoint, static _ => new SemaphoreSlim(1, 1));
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                held.Push(gate);
            }

            return await connect(new HostKeyTrustService(_trustRepository)).ConfigureAwait(false);
        }
        finally
        {
            while (held.TryPop(out var gate))
            {
                gate.Release();
            }
        }
    }

    private async ValueTask<SshConnectionSpec> CreateSpecAsync(
        HostProfile host,
        ISshConnectionInteraction interaction,
        ScopedSecretProvider scopedSecrets,
        CancellationToken cancellationToken)
    {
        SshRoute route;
        SshProxyOptions? proxy;
        try
        {
            route = await SshRoute.ResolveAsync(host, _hosts, cancellationToken).ConfigureAwait(false);
            proxy = route.ProxyOwner?.SshOptions.Proxy?.Normalize();
        }
        catch (Exception error) when (error is HostValidationException or ArgumentException)
        {
            throw new HostConnectionException(
                HostConnectionError.Configuration,
                "The SSH jump host or proxy configuration is invalid.", error);
        }

        var proxyPassword = proxy is { Username.Length: > 0 }
            ? await ResolveProxyPasswordAsync(route.ProxyOwner!, scopedSecrets, cancellationToken).ConfigureAwait(false)
            : (SecretReference?)null;

        var jumps = new List<SshConnectionSpec>(route.JumpHosts.Count);
        foreach (var jump in route.JumpHosts)
        {
            jumps.Add(await CreateHostSpecAsync(jump, interaction, scopedSecrets, cancellationToken)
                .ConfigureAwait(false));
        }

        var target = await CreateHostSpecAsync(host, interaction, scopedSecrets, cancellationToken)
            .ConfigureAwait(false);
        return target with { JumpHosts = jumps, Proxy = proxy, ProxyPassword = proxyPassword };
    }

    private async ValueTask<SecretReference> ResolveProxyPasswordAsync(
        HostProfile owner, ScopedSecretProvider scopedSecrets, CancellationToken cancellationToken)
    {
        if (!HostSecretReferences.TryGetSshProxy(owner.Id, owner.SshOptions.ProxyCredentialReference, out var reference))
        {
            throw new HostConnectionException(HostConnectionError.ProxyCredentials, "The proxy password is missing.");
        }

        try
        {
            var secret = await _storedSecrets.ResolveAsync(reference, cancellationToken).ConfigureAwait(false)
                ?? throw new HostConnectionException(HostConnectionError.ProxyCredentials, "The proxy password is unavailable.");
            return scopedSecrets.Add(secret);
        }
        catch (SecretStoreException error)
        {
            throw new HostConnectionException(HostConnectionError.ProxyCredentials, "Cannot read the proxy password.", error);
        }
    }

    private async ValueTask<SshConnectionSpec> CreateHostSpecAsync(
        HostProfile host,
        ISshConnectionInteraction interaction,
        ScopedSecretProvider scopedSecrets,
        CancellationToken cancellationToken)
    {
        var endpoint = NetworkEndpoint.Create(host.Address, host.Port);
        var options = host.SshOptions ?? new SshOptions();
        SshAuthentication authentication = options.AuthenticationMethod switch
        {
            SshAuthenticationMethod.Password => new SshAuthentication.Password(
                await AcquirePasswordReferenceAsync(
                        host,
                        interaction,
                        scopedSecrets,
                        cancellationToken)
                    .ConfigureAwait(false)),
            SshAuthenticationMethod.PrivateKey => await CreatePrivateKeyAuthenticationAsync(
                    host,
                    options,
                    interaction,
                    scopedSecrets,
                    cancellationToken)
                .ConfigureAwait(false),
            _ => throw new HostConnectionException(
                HostConnectionError.Configuration,
                "Unsupported SSH authentication method."),
        };

        return new SshConnectionSpec(endpoint, host.Username, authentication);
    }

    private async ValueTask<SshAuthentication> CreatePrivateKeyAuthenticationAsync(
        HostProfile host,
        SshOptions options,
        ISshConnectionInteraction interaction,
        ScopedSecretProvider scopedSecrets,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(host.PrivateKeyReference))
        {
            throw new HostConnectionException(
                HostConnectionError.Configuration,
                "The private key reference is missing.");
        }

        if (host.CredentialStrategy == CredentialStrategy.StoredReference &&
            string.IsNullOrWhiteSpace(options.PrivateKeyPassphraseReference))
        {
            return new SshAuthentication.PrivateKey(host.PrivateKeyReference)
            {
                RequestPassphrase = token => RequestCredentialAsync(
                    new SshCredentialRequest(host, SshCredentialKind.PrivateKeyPassphrase),
                    interaction,
                    token)
            };
        }

        var secret = await AcquireCredentialAsync(
                host,
                SshCredentialKind.PrivateKeyPassphrase,
                options.PrivateKeyPassphraseReference,
                interaction,
                cancellationToken)
            .ConfigureAwait(false);
        if (secret.IsEmpty)
        {
            secret.Dispose();
            return new SshAuthentication.PrivateKey(host.PrivateKeyReference);
        }

        try
        {
            return new SshAuthentication.PrivateKey(
                host.PrivateKeyReference,
                scopedSecrets.Add(secret));
        }
        catch
        {
            secret.Dispose();
            throw;
        }
    }

    private async ValueTask<SecretReference> AcquirePasswordReferenceAsync(
        HostProfile host,
        ISshConnectionInteraction interaction,
        ScopedSecretProvider scopedSecrets,
        CancellationToken cancellationToken)
    {
        var secret = await AcquireCredentialAsync(
                host,
                SshCredentialKind.Password,
                host.CredentialReference,
                interaction,
                cancellationToken)
            .ConfigureAwait(false);
        try
        {
            return scopedSecrets.Add(secret);
        }
        catch
        {
            secret.Dispose();
            throw;
        }
    }

    private async ValueTask<SecretMaterial> AcquireCredentialAsync(
        HostProfile host,
        SshCredentialKind kind,
        string? storedReference,
        ISshConnectionInteraction interaction,
        CancellationToken cancellationToken)
    {
        if (host.CredentialStrategy == CredentialStrategy.AskEveryTime)
        {
            return await RequestCredentialAsync(
                    new SshCredentialRequest(host, kind),
                    interaction,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        if (host.CredentialStrategy != CredentialStrategy.StoredReference)
        {
            throw new HostConnectionException(
                HostConnectionError.Configuration,
                "Unsupported SSH credential strategy.");
        }

        if (string.IsNullOrWhiteSpace(storedReference))
        {
            return await RequestCredentialAsync(
                    new SshCredentialRequest(host, kind, ReferenceMissing: true),
                    interaction,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        SecretReference reference;
        if (!TryGetStoredReference(host, kind, storedReference, out reference))
        {
            return await RequestCredentialAsync(
                    new SshCredentialRequest(host, kind, ReferenceMissing: true),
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
                    new SshCredentialRequest(host, kind, StoreError: exception.Error),
                    interaction,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        if (stored is not null)
        {
            return stored;
        }

        return await RequestCredentialAsync(
                new SshCredentialRequest(host, kind, ReferenceMissing: true),
                interaction,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private static bool TryGetStoredReference(
        HostProfile host,
        SshCredentialKind kind,
        string? value,
        out SecretReference reference)
    {
        return kind switch
        {
            SshCredentialKind.Password =>
                HostSecretReferences.TryGetSshLogin(host.Id, value, out reference),
            SshCredentialKind.PrivateKeyPassphrase =>
                HostSecretReferences.TryGetSshPrivateKeyPassphrase(host.Id, value, out reference),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
    }

    private static async ValueTask<SecretMaterial> RequestCredentialAsync(
        SshCredentialRequest request,
        ISshConnectionInteraction interaction,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var secret = await interaction
            .RequestCredentialAsync(request, cancellationToken)
            .ConfigureAwait(false);
        if (secret is not null)
        {
            return secret;
        }

        if (cancellationToken.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }

        if (request.StoreError is { } storeError)
        {
            throw new HostConnectionException(
                HostConnectionError.Configuration,
                "The stored SSH credential is unavailable.",
                new SecretStoreException(storeError, "The system credential store could not provide the SSH credential."));
        }

        if (request.ReferenceMissing)
        {
            throw new HostConnectionException(
                HostConnectionError.Configuration,
                "The SSH credential reference is missing or invalid for this host.");
        }

        throw new OperationCanceledException("The SSH credential request was cancelled.");
    }

    private static async ValueTask<ISshSessionConnection> ConnectWithSshConnectorAsync(
        SshConnectionSpec spec,
        ISecretProvider secrets,
        HostKeyTrustService trust,
        IHostKeyApprover approver,
        IProgress<SshConnectionPhase>? progress,
        CancellationToken cancellationToken)
    {
        var connector = new SshConnector(secrets, trust, approver);
        var session = await connector
            .ConnectAsync(spec, progress, cancellationToken)
            .ConfigureAwait(false);
        return session;
    }

    private static async ValueTask<ISftpDirectorySession> ConnectWithSftpConnectorAsync(
        SshConnectionSpec spec,
        ISecretProvider secrets,
        HostKeyTrustService trust,
        IHostKeyApprover approver,
        CancellationToken cancellationToken)
    {
        var connector = new SftpConnector(secrets, trust, approver);
        return await connector
            .ConnectAsync(spec, cancellationToken)
            .ConfigureAwait(false);
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    }

    internal delegate ValueTask<ISshSessionConnection> SshConnectHandler(
        SshConnectionSpec spec,
        ISecretProvider secrets,
        HostKeyTrustService trust,
        IHostKeyApprover approver,
        IProgress<SshConnectionPhase>? progress,
        CancellationToken cancellationToken);

    internal delegate ValueTask<ISftpDirectorySession> SftpConnectHandler(
        SshConnectionSpec spec,
        ISecretProvider secrets,
        HostKeyTrustService trust,
        IHostKeyApprover approver,
        CancellationToken cancellationToken);

    private sealed class ScopedSessionConnection :
        ISshTunnelSession,
        ISshDockerCommandSession,
        ISshDockerTerminalSession,
        ISshShellCommandSession,
        ISshFileSessionConnection
    {
        private readonly ISshSessionConnection _connection;
        private readonly ScopedSecretProvider _secrets;
        private readonly NetworkEndpoint _endpoint;
        private int _disposed;

        public ScopedSessionConnection(
            ISshSessionConnection connection,
            ScopedSecretProvider secrets,
            HostKeyTrustService trust,
            NetworkEndpoint endpoint)
        {
            _connection = connection;
            _secrets = secrets;
            Trust = trust;
            _endpoint = endpoint;
        }

        public HostKeyTrustService Trust { get; }

        public bool CanRunFixedCommands =>
            Volatile.Read(ref _disposed) == 0 &&
            _connection is ISshFixedCommandSession
            {
                CanRunFixedCommands: true
            };

        public bool CanReadProcSnapshot => CanRunFixedCommands &&
            _connection is ISshFixedCommandSession { CanReadProcSnapshot: true };

        public bool CanRunShellCommands =>
            Volatile.Read(ref _disposed) == 0 &&
            _connection is ISshShellCommandSession
            {
                CanRunShellCommands: true
            };

        public bool IsConnected =>
            Volatile.Read(ref _disposed) == 0 && _connection.IsConnected;

        public bool CanOpenDockerTerminal => Volatile.Read(ref _disposed) == 0 &&
            _connection is ISshDockerTerminalSession { CanOpenDockerTerminal: true };

        public ValueTask<ISshTerminalChannel> OpenDockerTerminalAsync(
            string containerId, PtySize size, CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return _connection is ISshDockerTerminalSession terminal
                ? terminal.OpenDockerTerminalAsync(containerId, size, cancellationToken)
                : throw new NotSupportedException("The SSH connection does not support Docker terminals.");
        }

        public ValueTask<ISshTerminalChannel> OpenTerminalAsync(
            PtySize size,
            CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return _connection.OpenTerminalAsync(size, cancellationToken);
        }

        public ValueTask<IAsyncDisposable> OpenTunnelAsync(
            SshTunnel rule, Action? onForwardError, CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return _connection is ISshTunnelSession tunnels
                ? tunnels.OpenTunnelAsync(rule, onForwardError, cancellationToken)
                : throw new NotSupportedException("The SSH connection does not support port forwarding.");
        }

        public ValueTask<ISftpDirectorySession> OpenSftpAsync(
            CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_connection is not ISshSharedTransport shared || !_connection.IsConnected)
            {
                throw new HostConnectionException(
                    HostConnectionError.Disconnected,
                    "The authenticated SSH transport is unavailable for SFTP.");
            }

            return SftpConnector.ConnectSharedAsync(
                shared.Connection,
                shared.HostKeyFingerprint,
                _endpoint,
                cancellationToken);
        }

        public ValueTask<SshCommandResult> RunFixedAsync(
            SshFixedAction action,
            CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return _connection is ISshFixedCommandSession
                {
                    CanRunFixedCommands: true
                } fixedCommandSession
                ? fixedCommandSession.RunFixedAsync(action, cancellationToken)
                : throw new NotSupportedException(
                    "The SSH connection does not support fixed commands.");
        }

        public ValueTask<SshCommandResult> RunShellCommandAsync(
            string command,
            string workingDirectory,
            TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return _connection is ISshShellCommandSession
                {
                    CanRunShellCommands: true
                } shellCommandSession
                ? shellCommandSession.RunShellCommandAsync(
                    command,
                    workingDirectory,
                    timeout,
                    cancellationToken)
                : throw new NotSupportedException(
                    "The SSH connection does not support Shell commands.");
        }

        public ValueTask<SshCommandResult> RunDockerAsync(
            SshDockerCommand command,
            string containerId,
            CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return _connection is ISshDockerCommandSession dockerSession
                ? dockerSession.RunDockerAsync(
                    command,
                    containerId,
                    cancellationToken)
                : throw new NotSupportedException(
                    "The SSH connection does not support Docker commands.");
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            try
            {
                await _connection.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                _secrets.Dispose();
            }
        }
    }

    private sealed class ScopedSftpSession : ISftpDirectorySession
    {
        private readonly ISftpDirectorySession _session;
        private readonly ScopedSecretProvider _secrets;
        private int _disposed;

        public ScopedSftpSession(
            ISftpDirectorySession session,
            ScopedSecretProvider secrets)
        {
            _session = session ?? throw new ArgumentNullException(nameof(session));
            _secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
        }

        public bool IsConnected =>
            Volatile.Read(ref _disposed) == 0 && _session.IsConnected;

        public string WorkingDirectory
        {
            get
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                return _session.WorkingDirectory;
            }
        }

        public ValueTask<IReadOnlyList<NestDeck.Core.Files.FileEntry>> ListAsync(
            string path,
            CancellationToken cancellationToken)
        {
            ThrowIfDisposed();
            return _session.ListAsync(ValidateDirectoryPath(path), cancellationToken);
        }

        public void ThrowIfDisposed()
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            try
            {
                await _session.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                _secrets.Dispose();
            }
        }

        private static string ValidateDirectoryPath(string path)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
            if (!path.StartsWith('/') || path.Any(char.IsControl))
            {
                throw new ArgumentException(
                    "An SFTP directory path must be absolute POSIX.",
                    nameof(path));
            }

            return path;
        }
    }

    private sealed class ScopedSftpStorageSession :
        ISftpDirectorySession,
        IResumableFileStorage,
        IFileDirectoryStorage,
        IPosixPermissionStorage
    {
        private readonly ScopedSftpSession _session;
        private readonly IFileStorage _storage;

        public ScopedSftpStorageSession(
            ISftpDirectorySession session,
            IFileStorage storage,
            ScopedSecretProvider secrets)
        {
            _storage = storage ?? throw new ArgumentNullException(nameof(storage));
            _session = new ScopedSftpSession(session, secrets);
        }

        public string DisplayName => _storage.DisplayName;

        public string? TransferIdentity => (_storage as IResumableFileStorage)?.TransferIdentity;

        public FilePathStyle PathStyle => _storage.PathStyle;

        public bool IsConnected => _session.IsConnected;

        public string WorkingDirectory => _session.WorkingDirectory;

        public ValueTask<IReadOnlyList<FileEntry>> ListAsync(
            string path,
            CancellationToken cancellationToken)
        {
            return _session.ListAsync(path, cancellationToken);
        }

        public ValueTask<FileEntry?> GetEntryAsync(
            string path,
            CancellationToken cancellationToken)
        {
            _session.ThrowIfDisposed();
            return _storage.GetEntryAsync(path, cancellationToken);
        }

        public ValueTask<Stream> OpenReadAsync(
            string path,
            CancellationToken cancellationToken)
        {
            _session.ThrowIfDisposed();
            return _storage.OpenReadAsync(path, cancellationToken);
        }

        public ValueTask EnsureDirectoryAsync(
            string path,
            CancellationToken cancellationToken)
        {
            _session.ThrowIfDisposed();
            return _storage.EnsureDirectoryAsync(path, cancellationToken);
        }

        public ValueTask<Stream> CreateNewAsync(
            string path,
            CancellationToken cancellationToken)
        {
            _session.ThrowIfDisposed();
            return _storage.CreateNewAsync(path, cancellationToken);
        }

        public ValueTask<Stream> OpenCheckpointAsync(string path, CancellationToken cancellationToken)
        {
            _session.ThrowIfDisposed();
            return _storage is IResumableFileStorage resumable
                ? resumable.OpenCheckpointAsync(path, cancellationToken)
                : throw new RemoteFileException(RemoteFileError.Unsupported, "The SFTP lease does not support transfer checkpoints.");
        }

        public ValueTask RenameAsync(
            string sourcePath,
            string destinationPath,
            FilePublishMode mode,
            CancellationToken cancellationToken)
        {
            _session.ThrowIfDisposed();
            return _storage.RenameAsync(sourcePath, destinationPath, mode, cancellationToken);
        }

        public ValueTask DeleteFileAsync(
            string path,
            CancellationToken cancellationToken)
        {
            _session.ThrowIfDisposed();
            return _storage.DeleteFileAsync(path, cancellationToken);
        }

        public ValueTask RenameDirectoryAsync(
            string sourcePath,
            string destinationPath,
            FilePublishMode mode,
            CancellationToken cancellationToken)
        {
            _session.ThrowIfDisposed();
            return _storage is IFileDirectoryStorage storage
                ? storage.RenameDirectoryAsync(
                    sourcePath,
                    destinationPath,
                    mode,
                    cancellationToken)
                : throw UnsupportedDirectoryMutation();
        }

        public ValueTask DeleteDirectoryAsync(
            string path,
            CancellationToken cancellationToken)
        {
            _session.ThrowIfDisposed();
            return _storage is IFileDirectoryStorage storage
                ? storage.DeleteDirectoryAsync(path, cancellationToken)
                : throw UnsupportedDirectoryMutation();
        }

        public ValueTask SetPermissionsAsync(
            string path,
            UnixFileMode mode,
            CancellationToken cancellationToken)
        {
            _session.ThrowIfDisposed();
            return _storage is IPosixPermissionStorage storage
                ? storage.SetPermissionsAsync(path, mode, cancellationToken)
                : throw UnsupportedPermissionMutation();
        }

        public ValueTask DisposeAsync() => _session.DisposeAsync();

        private static RemoteFileException UnsupportedDirectoryMutation()
        {
            return new RemoteFileException(
                RemoteFileError.Unsupported,
                "The SFTP lease does not expose directory mutations.");
        }

        private static RemoteFileException UnsupportedPermissionMutation()
        {
            return new RemoteFileException(
                RemoteFileError.Unsupported,
                "The SFTP lease does not expose POSIX permission changes.");
        }
    }

}
