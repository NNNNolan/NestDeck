using System.Security.Cryptography;
using NestDeck.Core.Security;

namespace NestDeck.AI;

public static class AiApiKeyFormat
{
    public const int MaximumBytes = 2048;

    public static byte[] CopyValidated(
        SecretMaterial material,
        string parameterName)
    {
        ArgumentNullException.ThrowIfNull(material);
        byte[] bytes;
        try
        {
            bytes = material.CopyBytes();
        }
        catch (ObjectDisposedException)
        {
            throw new ArgumentException("The AI API key is invalid.", parameterName);
        }

        if (!IsValid(bytes))
        {
            CryptographicOperations.ZeroMemory(bytes);
            throw new ArgumentException("The AI API key is invalid.", parameterName);
        }

        return bytes;
    }

    public static bool IsValid(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is 0 or > MaximumBytes)
        {
            return false;
        }

        var index = 0;
        while (index < bytes.Length && IsTokenByte(bytes[index]))
        {
            index++;
        }

        if (index == 0)
        {
            return false;
        }

        while (index < bytes.Length && bytes[index] == (byte)'=')
        {
            index++;
        }

        return index == bytes.Length;
    }

    private static bool IsTokenByte(byte value) =>
        value is (>= (byte)'a' and <= (byte)'z') or
            (>= (byte)'A' and <= (byte)'Z') or
            (>= (byte)'0' and <= (byte)'9') or
            (byte)'-' or
            (byte)'.' or
            (byte)'_' or
            (byte)'~' or
            (byte)'+' or
            (byte)'/';
}
