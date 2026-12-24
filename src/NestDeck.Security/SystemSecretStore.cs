using System.Runtime.CompilerServices;
using NestDeck.Core.Security;

[assembly: InternalsVisibleTo("NestDeck.Security.Tests")]

namespace NestDeck.Security;

public sealed class SystemSecretStore : ISecretStore, IDisposable
{
    internal const int MaximumSecretBytes = 5 * 512;

    private readonly ISecretStore _backend;
    private int _disposed;

    internal SystemSecretStore(ISecretStore backend)
    {
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
    }

    internal static string GetStorageKey(SecretReference reference)
    {
        var value = reference.Value;
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        if (value.Any(char.IsControl))
        {
            throw new ArgumentException("Secret reference contains control characters.", nameof(reference));
        }

        return $"Remote/{value}";
    }

    public static SystemSecretStore CreateDefault()
    {
        ISecretStore backend = OperatingSystem.IsWindows()
            ? new WindowsCredentialManagerStore()
            : OperatingSystem.IsLinux()
                ? new LinuxSecretToolStore()
                : new UnsupportedSecretStore();
        return new SystemSecretStore(backend);
    }

    public static SystemSecretStore Create(ISecretStore backend)
    {
        ArgumentNullException.ThrowIfNull(backend);
        return new SystemSecretStore(backend);
    }

    public ValueTask<SecretMaterial?> ResolveAsync(
        SecretReference reference,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        return _backend.ResolveAsync(reference, cancellationToken);
    }

    public ValueTask<bool> ExistsAsync(
        SecretReference reference,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        return _backend.ExistsAsync(reference, cancellationToken);
    }

    public ValueTask SaveAsync(
        SecretReference reference,
        SecretMaterial value,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        return _backend.SaveAsync(reference, value, cancellationToken);
    }

    public ValueTask DeleteAsync(
        SecretReference reference,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        return _backend.DeleteAsync(reference, cancellationToken);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_backend is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    }
}

internal sealed class UnsupportedSecretStore : ISecretStore
{
    public ValueTask<SecretMaterial?> ResolveAsync(
        SecretReference reference,
        CancellationToken cancellationToken)
    {
        throw CreateException();
    }

    public ValueTask<bool> ExistsAsync(
        SecretReference reference,
        CancellationToken cancellationToken)
    {
        throw CreateException();
    }

    public ValueTask SaveAsync(
        SecretReference reference,
        SecretMaterial value,
        CancellationToken cancellationToken)
    {
        throw CreateException();
    }

    public ValueTask DeleteAsync(
        SecretReference reference,
        CancellationToken cancellationToken)
    {
        throw CreateException();
    }

    private static SecretStoreException CreateException()
    {
        return new SecretStoreException(
            SecretStoreError.Unavailable,
            "No system credential store is available on this platform.");
    }
}
