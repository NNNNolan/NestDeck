using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using NestDeck.Core.Security;

namespace NestDeck.Security;

internal sealed class WindowsCredentialManagerStore : ISecretStore
{
    private const uint CredentialTypeGeneric = 1;
    private const uint CredentialPersistLocalMachine = 2;
    private const int ErrorAccessDenied = 5;
    private const int ErrorNotFound = 1168;
    private const int ErrorNoSuchLogonSession = 1312;
    private const int MaximumTargetNameLength = 32767;

    public ValueTask<SecretMaterial?> ResolveAsync(
        SecretReference reference,
        CancellationToken cancellationToken)
    {
        var bytes = ReadBytes(reference, cancellationToken);
        if (bytes is null)
        {
            return ValueTask.FromResult<SecretMaterial?>(null);
        }

        try
        {
            return ValueTask.FromResult<SecretMaterial?>(
                SecretMaterial.FromUtf8Bytes(bytes));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    public ValueTask<bool> ExistsAsync(
        SecretReference reference,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var targetName = GetTargetName(reference);
        if (!CredReadW(targetName, CredentialTypeGeneric, 0, out var credentialPointer))
        {
            var error = Marshal.GetLastWin32Error();
            return error == ErrorNotFound
                ? ValueTask.FromResult(false)
                : throw CreateException(SecretStoreError.Read, error);
        }

        CredFree(credentialPointer);
        return ValueTask.FromResult(true);
    }

    public ValueTask SaveAsync(
        SecretReference reference,
        SecretMaterial value,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(value);
        cancellationToken.ThrowIfCancellationRequested();
        var bytes = value.CopyBytes();
        if (bytes.Length > SystemSecretStore.MaximumSecretBytes)
        {
            CryptographicOperations.ZeroMemory(bytes);
            throw new SecretStoreException(
                SecretStoreError.Write,
                "The secret is too large for Windows Credential Manager.");
        }

        var blob = IntPtr.Zero;
        try
        {
            blob = Marshal.AllocHGlobal(bytes.Length);
            Marshal.Copy(bytes, 0, blob, bytes.Length);
            var credential = new NativeCredential
            {
                Type = CredentialTypeGeneric,
                TargetName = GetTargetName(reference),
                CredentialBlobSize = (uint)bytes.Length,
                CredentialBlob = blob,
                Persist = CredentialPersistLocalMachine,
                UserName = Environment.UserName,
            };

            if (!CredWriteW(ref credential, 0))
            {
                throw CreateException(SecretStoreError.Write, Marshal.GetLastWin32Error());
            }

            return ValueTask.CompletedTask;
        }
        finally
        {
            if (blob != IntPtr.Zero)
            {
                var zeros = new byte[bytes.Length];
                Marshal.Copy(zeros, 0, blob, zeros.Length);
                CryptographicOperations.ZeroMemory(zeros);
                Marshal.FreeHGlobal(blob);
            }

            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    public ValueTask DeleteAsync(
        SecretReference reference,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (CredDeleteW(GetTargetName(reference), CredentialTypeGeneric, 0))
        {
            return ValueTask.CompletedTask;
        }

        var error = Marshal.GetLastWin32Error();
        if (error == ErrorNotFound)
        {
            return ValueTask.CompletedTask;
        }

        throw CreateException(SecretStoreError.Delete, error);
    }

    private static byte[]? ReadBytes(
        SecretReference reference,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var targetName = GetTargetName(reference);
        if (!CredReadW(targetName, CredentialTypeGeneric, 0, out var credentialPointer))
        {
            var error = Marshal.GetLastWin32Error();
            if (error == ErrorNotFound)
            {
                return null;
            }

            throw CreateException(SecretStoreError.Read, error);
        }

        try
        {
            var credential = Marshal.PtrToStructure<NativeCredential>(credentialPointer);
            if (credential.CredentialBlobSize > SystemSecretStore.MaximumSecretBytes)
            {
                throw new SecretStoreException(
                    SecretStoreError.Read,
                    "The stored secret exceeds the supported size.");
            }

            if (credential.CredentialBlobSize > 0 && credential.CredentialBlob == IntPtr.Zero)
            {
                throw new SecretStoreException(
                    SecretStoreError.Read,
                    "Windows Credential Manager returned an invalid secret.");
            }

            var bytes = new byte[(int)credential.CredentialBlobSize];
            if (bytes.Length > 0)
            {
                Marshal.Copy(credential.CredentialBlob, bytes, 0, bytes.Length);
            }

            if (cancellationToken.IsCancellationRequested)
            {
                CryptographicOperations.ZeroMemory(bytes);
                cancellationToken.ThrowIfCancellationRequested();
            }

            return bytes;
        }
        finally
        {
            CredFree(credentialPointer);
        }
    }

    private static string GetTargetName(SecretReference reference)
    {
        var targetName = SystemSecretStore.GetStorageKey(reference);
        if (targetName.Length > MaximumTargetNameLength)
        {
            throw new ArgumentException("The credential reference is too long.", nameof(reference));
        }

        return targetName;
    }

    private static SecretStoreException CreateException(
        SecretStoreError operation,
        int error)
    {
        if (error == ErrorAccessDenied)
        {
            return new SecretStoreException(
                SecretStoreError.AccessDenied,
                "Access to Windows Credential Manager was denied.");
        }

        if (error == ErrorNoSuchLogonSession)
        {
            return new SecretStoreException(
                SecretStoreError.Unavailable,
                "Windows Credential Manager is unavailable in the current logon session.");
        }

        return new SecretStoreException(
            operation,
            $"Windows Credential Manager failed with error {error}.");
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredReadW(
        string target,
        uint type,
        uint reservedFlag,
        out IntPtr credentialPointer);

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredWriteW(
        ref NativeCredential credential,
        uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredDeleteW(
        string target,
        uint type,
        uint flags);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern void CredFree(IntPtr buffer);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeCredential
    {
        public uint Flags;
        public uint Type;

        [MarshalAs(UnmanagedType.LPWStr)]
        public string? TargetName;

        [MarshalAs(UnmanagedType.LPWStr)]
        public string? Comment;

        public long LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;

        [MarshalAs(UnmanagedType.LPWStr)]
        public string? TargetAlias;

        [MarshalAs(UnmanagedType.LPWStr)]
        public string UserName;
    }
}
