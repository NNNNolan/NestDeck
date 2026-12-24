using NestDeck.Protocols.Ssh.Session;

namespace NestDeck.Ssh;

public sealed class SshConnectionLease : IAsyncDisposable
{
    private readonly SshConnection _connection;
    private readonly IReadOnlyList<IDisposable> _ownedResources;
    private readonly TaskCompletionSource<Exception?> _disposeCompletion = new(
        TaskCreationOptions.RunContinuationsAsynchronously);
    private int _disposed;

    internal SshConnectionLease(
        SshConnection connection,
        string fingerprint,
        IReadOnlyList<IDisposable>? ownedResources = null)
    {
        _connection = connection ?? throw new ArgumentNullException(nameof(connection));
        ArgumentException.ThrowIfNullOrWhiteSpace(fingerprint);
        Fingerprint = fingerprint;
        _ownedResources = ownedResources ?? [];
    }

    public SshConnection Connection => _connection;

    public string Fingerprint { get; }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.CompareExchange(ref _disposed, 1, 0) == 0)
        {
            try
            {
                await DisposeCoreAsync().ConfigureAwait(false);
                _disposeCompletion.TrySetResult(null);
            }
            catch (Exception exception)
            {
                _disposeCompletion.TrySetResult(exception);
                throw;
            }

            return;
        }

        var failure = await _disposeCompletion.Task.ConfigureAwait(false);
        if (failure is not null)
        {
            throw failure;
        }
    }

    private async Task DisposeCoreAsync()
    {
        var errors = new List<Exception>();
        try
        {
            await _connection.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            errors.Add(exception);
        }

        foreach (var resource in _ownedResources)
        {
            try
            {
                resource.Dispose();
            }
            catch (Exception exception)
            {
                errors.Add(exception);
            }
        }

        if (errors.Count > 0)
        {
            throw new AggregateException("SSH connection cleanup failed.", errors);
        }
    }
}
