using System.Security.Cryptography;
using System.Text;
using Android.Content;
using Android.Security.Keystore;
using Android.Util;
using Java.Security;
using Javax.Crypto;
using Javax.Crypto.Spec;
using NestDeck.Core.Security;
using NestDeck.Mobile.Platform;

namespace NestDeck.Mobile.Droid;

internal sealed class AndroidSecretStore : ISecretStore
{
    private const string PreferencesName = "remote.secrets";
    private const string MasterKeyAlias = "remote.mobile.master";
    private const string CipherTransformation = "AES/GCM/NoPadding";

    private readonly Context _context;
    private readonly ISharedPreferences _preferences;
    private readonly Lock _gate = new();

    public AndroidSecretStore(Context context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _preferences = context.GetSharedPreferences(
                PreferencesName,
                FileCreationMode.Private)
            ?? throw new InvalidOperationException("无法打开 Android 凭据存储");
    }

    public ValueTask<SecretMaterial?> ResolveAsync(
        SecretReference reference,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = GetStorageKey(reference);
        lock (_gate)
        {
            var encoded = _preferences.GetString(key, null);
            if (string.IsNullOrEmpty(encoded))
            {
                return ValueTask.FromResult<SecretMaterial?>(null);
            }

            try
            {
                var payload = Base64.Decode(encoded, Base64Flags.Default)
                    ?? throw new SecretStoreException(
                        SecretStoreError.Read,
                        "Android 凭据数据无效");
                var plaintext = Decrypt(payload);
                byte[]? sanitized = null;
                try
                {
                    sanitized = MobileInputSanitizer.StripNullBytes(plaintext);
                    return ValueTask.FromResult(
                        sanitized.Length == 0
                            ? null
                            : SecretMaterial.FromUtf8Bytes(sanitized));
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(plaintext);
                    if (sanitized is not null)
                    {
                        CryptographicOperations.ZeroMemory(sanitized);
                    }
                }
            }
            catch (SecretStoreException)
            {
                throw;
            }
            catch (Exception exception)
            {
                throw new SecretStoreException(
                    SecretStoreError.Read,
                    "读取 Android 凭据失败",
                    exception);
            }
        }
    }

    public ValueTask<bool> ExistsAsync(
        SecretReference reference,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(_preferences.Contains(GetStorageKey(reference)));
    }

    public ValueTask SaveAsync(
        SecretReference reference,
        SecretMaterial value,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(value);
        cancellationToken.ThrowIfCancellationRequested();
        var key = GetStorageKey(reference);
        var raw = value.CopyBytes();
        var plaintext = MobileInputSanitizer.StripNullBytes(raw);
        CryptographicOperations.ZeroMemory(raw);
        try
        {
            lock (_gate)
            {
                var payload = Encrypt(plaintext);
                var encoded = Base64.EncodeToString(payload, Base64Flags.NoWrap)
                    ?? throw new SecretStoreException(
                        SecretStoreError.Write,
                        "无法编码 Android 凭据");
                var editor = _preferences.Edit()
                    ?? throw new SecretStoreException(
                        SecretStoreError.Write,
                        "无法编辑 Android 凭据存储");
                editor.PutString(key, encoded);
                if (!editor.Commit())
                {
                    throw new SecretStoreException(
                        SecretStoreError.Write,
                        "保存 Android 凭据失败");
                }
            }
        }
        catch (SecretStoreException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw new SecretStoreException(
                SecretStoreError.Write,
                "保存 Android 凭据失败",
                exception);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask DeleteAsync(
        SecretReference reference,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var editor = _preferences.Edit()
                ?? throw new SecretStoreException(
                    SecretStoreError.Delete,
                    "无法编辑 Android 凭据存储");
            editor.Remove(GetStorageKey(reference));
            if (!editor.Commit())
            {
                throw new SecretStoreException(
                    SecretStoreError.Delete,
                    "删除 Android 凭据失败");
            }
        }

        return ValueTask.CompletedTask;
    }

    private byte[] Encrypt(byte[] plaintext)
    {
        var cipher = Cipher.GetInstance(CipherTransformation)
            ?? throw new SecretStoreException(
                SecretStoreError.Unavailable,
                "Android 不支持 AES-GCM");
        cipher.Init(Javax.Crypto.CipherMode.EncryptMode, GetOrCreateKey());
        var encrypted = cipher.DoFinal(plaintext)
            ?? throw new SecretStoreException(
                SecretStoreError.Write,
                "Android 凭据加密失败");
        var iv = cipher.GetIV()
            ?? throw new SecretStoreException(
                SecretStoreError.Write,
                "Android 凭据缺少随机向量");
        if (iv.Length is 0 or > byte.MaxValue)
        {
            throw new SecretStoreException(
                SecretStoreError.Write,
                "Android 凭据随机向量无效");
        }

        var payload = new byte[1 + iv.Length + encrypted.Length];
        payload[0] = (byte)iv.Length;
        Buffer.BlockCopy(iv, 0, payload, 1, iv.Length);
        Buffer.BlockCopy(encrypted, 0, payload, 1 + iv.Length, encrypted.Length);
        return payload;
    }

    private byte[] Decrypt(byte[] payload)
    {
        if (payload.Length < 2)
        {
            throw new SecretStoreException(
                SecretStoreError.Read,
                "Android 凭据数据已损坏");
        }

        var ivLength = payload[0];
        if (ivLength == 0 || payload.Length <= 1 + ivLength)
        {
            throw new SecretStoreException(
                SecretStoreError.Read,
                "Android 凭据数据已损坏");
        }

        var iv = payload.AsSpan(1, ivLength).ToArray();
        var encrypted = payload.AsSpan(1 + ivLength).ToArray();
        var cipher = Cipher.GetInstance(CipherTransformation)
            ?? throw new SecretStoreException(
                SecretStoreError.Unavailable,
                "Android 不支持 AES-GCM");
        cipher.Init(
            Javax.Crypto.CipherMode.DecryptMode,
            GetOrCreateKey(),
            new GCMParameterSpec(128, iv));
        return cipher.DoFinal(encrypted)
            ?? throw new SecretStoreException(
                SecretStoreError.Read,
                "Android 凭据解密失败");
    }

    private Java.Security.IKey GetOrCreateKey()
    {
        var keyStore = KeyStore.GetInstance("AndroidKeyStore")
            ?? throw new SecretStoreException(
                SecretStoreError.Unavailable,
                "Android Keystore 不可用");
        keyStore.Load(null, null);
        if (keyStore.GetKey(MasterKeyAlias, null) is { } existing)
        {
            return existing;
        }

        var generator = KeyGenerator.GetInstance(
                KeyProperties.KeyAlgorithmAes!,
                "AndroidKeyStore")
            ?? throw new SecretStoreException(
                SecretStoreError.Unavailable,
                "Android Keystore 无法生成主密钥");
        var builder = new KeyGenParameterSpec.Builder(
            MasterKeyAlias,
            KeyStorePurpose.Encrypt | KeyStorePurpose.Decrypt)
            .SetBlockModes(KeyProperties.BlockModeGcm!)
            .SetEncryptionPaddings(KeyProperties.EncryptionPaddingNone!)
            .SetKeySize(256)
            .SetRandomizedEncryptionRequired(true);
        generator.Init(builder.Build());
        return generator.GenerateKey()
            ?? throw new SecretStoreException(
                SecretStoreError.Unavailable,
                "Android Keystore 主密钥无效");
    }

    private static string GetStorageKey(SecretReference reference)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(reference.Value));
        return Convert.ToHexString(hash);
    }
}
