using System.Security.Cryptography;
using System.Text;

namespace NestDeck.Core.Security;

public sealed class SecretMaterial : IDisposable
{
    private readonly object _gate = new();
    private byte[]? _value;

    private SecretMaterial(byte[] value)
    {
        _value = value;
    }

    public static SecretMaterial FromString(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return new SecretMaterial(Encoding.UTF8.GetBytes(value));
    }

    public static SecretMaterial FromUtf8Bytes(ReadOnlySpan<byte> value)
    {
        return new SecretMaterial(value.ToArray());
    }

    public bool IsEmpty => ByteLength == 0;

    public int ByteLength
    {
        get
        {
            lock (_gate)
            {
                var value = _value ?? throw new ObjectDisposedException(nameof(SecretMaterial));
                return value.Length;
            }
        }
    }

    public SecretMaterial Copy()
    {
        return new SecretMaterial(CopyBytes());
    }

    public byte[] CopyBytes()
    {
        lock (_gate)
        {
            var value = _value ?? throw new ObjectDisposedException(nameof(SecretMaterial));
            return (byte[])value.Clone();
        }
    }

    public string CopyAsString()
    {
        lock (_gate)
        {
            var value = _value ?? throw new ObjectDisposedException(nameof(SecretMaterial));
            return Encoding.UTF8.GetString(value);
        }
    }

    public void Dispose()
    {
        byte[]? value;
        lock (_gate)
        {
            value = _value;
            _value = null;
        }

        if (value is not null)
        {
            CryptographicOperations.ZeroMemory(value);
        }
    }

    public override string ToString() => "[REDACTED]";
}

public interface ISecretProvider
{
    ValueTask<SecretMaterial?> ResolveAsync(SecretReference reference, CancellationToken cancellationToken);
}
