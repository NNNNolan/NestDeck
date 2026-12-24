using NestDeck.Core.Security;

namespace NestDeck.Security;

public sealed class ScopedSecretProvider : ISecretProvider, IDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<SecretReference, SecretMaterial> _secrets = [];
    private bool _disposed;

    public SecretReference Add(SecretMaterial value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var reference = new SecretReference($"ephemeral/{Guid.NewGuid():N}");
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _secrets.Add(reference, value);
        }

        return reference;
    }

    public ValueTask<SecretMaterial?> ResolveAsync(
        SecretReference reference,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return ValueTask.FromResult<SecretMaterial?>(
                _secrets.TryGetValue(reference, out var secret) ? secret.Copy() : null);
        }
    }

    public void Dispose()
    {
        SecretMaterial[] secrets;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            secrets = _secrets.Values.ToArray();
            _secrets.Clear();
        }

        foreach (var secret in secrets)
        {
            secret.Dispose();
        }
    }
}
