using System.Security.Cryptography;
using Foundation;
using NestDeck.Core.Security;
using NestDeck.Mobile.Platform;
using Security;

namespace NestDeck.Mobile.Ios;

internal sealed class IosSecretStore : ISecretStore
{
    private const string ServiceName = "com.tkcode.remote";

    public ValueTask<SecretMaterial?> ResolveAsync(
        SecretReference reference,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var query = CreateQuery(reference);
        using var record = SecKeyChain.QueryAsRecord(query, out var status);
        if (status == SecStatusCode.ItemNotFound)
        {
            return ValueTask.FromResult<SecretMaterial?>(null);
        }

        if (status != SecStatusCode.Success || record?.ValueData is null)
        {
            throw new SecretStoreException(
                MapError(status, SecretStoreError.Read),
                "读取 iOS 钥匙串凭据失败");
        }

        var bytes = record.ValueData.ToArray();
        byte[]? sanitized = null;
        try
        {
            sanitized = MobileInputSanitizer.StripNullBytes(bytes);
            return ValueTask.FromResult(
                sanitized.Length == 0
                    ? null
                    : SecretMaterial.FromUtf8Bytes(sanitized));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            if (sanitized is not null)
            {
                CryptographicOperations.ZeroMemory(sanitized);
            }
        }
    }

    public ValueTask<bool> ExistsAsync(
        SecretReference reference,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var query = CreateQuery(reference);
        using var record = SecKeyChain.QueryAsRecord(query, out var status);
        if (status == SecStatusCode.ItemNotFound)
        {
            return ValueTask.FromResult(false);
        }

        if (status != SecStatusCode.Success)
        {
            throw new SecretStoreException(
                MapError(status, SecretStoreError.Read),
                "读取 iOS 钥匙串凭据状态失败");
        }

        return ValueTask.FromResult(record is not null);
    }

    public ValueTask SaveAsync(
        SecretReference reference,
        SecretMaterial value,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(value);
        cancellationToken.ThrowIfCancellationRequested();
        var raw = value.CopyBytes();
        var bytes = MobileInputSanitizer.StripNullBytes(raw);
        CryptographicOperations.ZeroMemory(raw);
        try
        {
            using var existing = CreateQuery(reference);
            var removeStatus = SecKeyChain.Remove(existing);
            if (removeStatus is not (SecStatusCode.Success or SecStatusCode.ItemNotFound))
            {
                throw new SecretStoreException(
                    MapError(removeStatus, SecretStoreError.Write),
                    "替换 iOS 钥匙串凭据失败");
            }

            using var data = NSData.FromArray(bytes);
            using var record = new SecRecord(SecKind.GenericPassword)
            {
                Service = ServiceName,
                Account = reference.Value,
                ValueData = data,
                Accessible = SecAccessible.WhenUnlockedThisDeviceOnly,
            };
            var status = SecKeyChain.Add(record);
            if (status != SecStatusCode.Success)
            {
                throw new SecretStoreException(
                    MapError(status, SecretStoreError.Write),
                    "保存 iOS 钥匙串凭据失败");
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask DeleteAsync(
        SecretReference reference,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var query = CreateQuery(reference);
        var status = SecKeyChain.Remove(query);
        if (status is not (SecStatusCode.Success or SecStatusCode.ItemNotFound))
        {
            throw new SecretStoreException(
                MapError(status, SecretStoreError.Delete),
                "删除 iOS 钥匙串凭据失败");
        }

        return ValueTask.CompletedTask;
    }

    private static SecRecord CreateQuery(SecretReference reference)
    {
        return new SecRecord(SecKind.GenericPassword)
        {
            Service = ServiceName,
            Account = reference.Value,
        };
    }

    private static SecretStoreError MapError(
        SecStatusCode status,
        SecretStoreError fallback)
    {
        return status switch
        {
            SecStatusCode.AuthFailed or SecStatusCode.InteractionNotAllowed =>
                SecretStoreError.AccessDenied,
            SecStatusCode.UserCanceled => SecretStoreError.AccessDenied,
            _ => fallback,
        };
    }
}
