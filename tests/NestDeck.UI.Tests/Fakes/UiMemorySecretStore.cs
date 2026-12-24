using NestDeck.Core.Security;

namespace NestDeck.UI.Tests;

internal sealed class UiMemorySecretStore : ISecretStore, IDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<string, SecretMaterial> _values = new(StringComparer.Ordinal);

    public int SaveCount { get; private set; }

    public SecretStoreException? DeleteFailure { get; set; }

    public ValueTask<bool> ExistsAsync(
        SecretReference reference,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            return ValueTask.FromResult(_values.ContainsKey(reference.Value));
        }
    }

    public ValueTask SaveAsync(
        SecretReference reference,
        SecretMaterial value,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            SaveCount++;
            if (_values.Remove(reference.Value, out var previous))
            {
                previous.Dispose();
            }

            _values[reference.Value] = value.Copy();
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask<SecretMaterial?> ResolveAsync(
        SecretReference reference,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            return ValueTask.FromResult(
                _values.TryGetValue(reference.Value, out var value)
                    ? value.Copy()
                    : null);
        }
    }

    public ValueTask DeleteAsync(
        SecretReference reference,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (DeleteFailure is not null)
        {
            throw new SecretStoreException(
                DeleteFailure.Error,
                DeleteFailure.Message);
        }

        lock (_gate)
        {
            if (_values.Remove(reference.Value, out var value))
            {
                value.Dispose();
            }
        }

        return ValueTask.CompletedTask;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            foreach (var value in _values.Values)
            {
                value.Dispose();
            }

            _values.Clear();
        }
    }
}
