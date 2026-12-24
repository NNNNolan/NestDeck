using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text.Unicode;
using NestDeck.Core.Security;

namespace NestDeck.Security;

internal sealed class LinuxSecretToolStore : ISecretStore
{
    private const string DefaultExecutable = "secret-tool";
    private const string ServiceName = "Remote";
    private const int MaximumStandardOutputBytes = SystemSecretStore.MaximumSecretBytes + 16;
    private const int MaximumStandardErrorBytes = 8192;
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ProcessCleanupTimeout = TimeSpan.FromSeconds(5);

    private readonly string _executable;
    private readonly TimeSpan _timeout;

    internal LinuxSecretToolStore(string executable = DefaultExecutable, TimeSpan? timeout = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        _executable = executable;
        _timeout = timeout ?? DefaultTimeout;
        if (_timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout));
        }
    }

    public async ValueTask<SecretMaterial?> ResolveAsync(
        SecretReference reference,
        CancellationToken cancellationToken)
    {
        using var result = await LookupAsync(reference, cancellationToken).ConfigureAwait(false);
        return InterpretLookup(result.ExitCode, result.StandardOutput, result.StandardError);
    }

    public async ValueTask<bool> ExistsAsync(
        SecretReference reference,
        CancellationToken cancellationToken)
    {
        using var result = await LookupAsync(reference, cancellationToken).ConfigureAwait(false);
        var secret = InterpretLookup(
            result.ExitCode,
            result.StandardOutput,
            result.StandardError);
        if (secret is null)
        {
            return false;
        }

        secret.Dispose();
        return true;
    }

    public async ValueTask SaveAsync(
        SecretReference reference,
        SecretMaterial value,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(value);
        cancellationToken.ThrowIfCancellationRequested();
        var bytes = value.CopyBytes();
        try
        {
            if (bytes.Length > SystemSecretStore.MaximumSecretBytes)
            {
                throw new SecretStoreException(
                    SecretStoreError.Write,
                    "The secret is too large for the system credential store.");
            }

            ValidateStoreValue(bytes);
            using var result = await RunAsync(
                [
                    "store",
                    "--label",
                    "NestDeck credential",
                    "service",
                    ServiceName,
                    "key",
                    SystemSecretStore.GetStorageKey(reference),
                ],
                bytes,
                SecretStoreError.Write,
                cancellationToken).ConfigureAwait(false);
            if (result.ExitCode != 0)
            {
                throw new SecretStoreException(
                    SecretStoreError.Write,
                    "The system credential store rejected the secret.");
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    public async ValueTask DeleteAsync(
        SecretReference reference,
        CancellationToken cancellationToken)
    {
        using var result = await RunAsync(
            ["clear", "service", ServiceName, "key", SystemSecretStore.GetStorageKey(reference)],
            null,
            SecretStoreError.Delete,
            cancellationToken).ConfigureAwait(false);
        if (!InterpretClear(result.ExitCode, result.StandardError))
        {
            throw new SecretStoreException(
                SecretStoreError.Delete,
                "The system credential store could not delete the secret.");
        }
    }

    internal static bool InterpretClear(
        int exitCode,
        ReadOnlySpan<byte> standardError)
    {
        return standardError.Length == 0 && exitCode is 0 or 1;
    }

    internal static SecretMaterial? InterpretLookup(
        int exitCode,
        byte[] standardOutput,
        byte[] standardError)
    {
        ArgumentNullException.ThrowIfNull(standardOutput);
        ArgumentNullException.ThrowIfNull(standardError);
        if (exitCode == 127)
        {
            throw new SecretStoreException(
                SecretStoreError.Unavailable,
                "secret-tool is unavailable.");
        }

        if (exitCode == 1 && standardOutput.Length == 0 && standardError.Length == 0)
        {
            return null;
        }

        if (exitCode != 0 || standardError.Length != 0)
        {
            throw new SecretStoreException(
                SecretStoreError.Read,
                "secret-tool could not read the requested secret.");
        }

        var value = TrimSecretToolLineFeed(standardOutput);
        if (value.Length > SystemSecretStore.MaximumSecretBytes)
        {
            throw new SecretStoreException(
                SecretStoreError.Read,
                "The stored secret exceeds the supported size.");
        }

        ValidateUtf8(
            value,
            SecretStoreError.Read,
            "The stored secret is not valid UTF-8.");
        if (value.IndexOf((byte)0) >= 0)
        {
            throw new SecretStoreException(
                SecretStoreError.Read,
                "The stored secret contains a null byte.");
        }

        return SecretMaterial.FromUtf8Bytes(value);
    }

    private async ValueTask<LinuxSecretToolProcessResult> LookupAsync(
        SecretReference reference,
        CancellationToken cancellationToken)
    {
        return await RunAsync(
            ["lookup", "service", ServiceName, "key", SystemSecretStore.GetStorageKey(reference)],
            null,
            SecretStoreError.Read,
            cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<LinuxSecretToolProcessResult> RunAsync(
        IReadOnlyList<string> arguments,
        byte[]? standardInput,
        SecretStoreError failure,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var startInfo = new ProcessStartInfo(_executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
            {
                throw new SecretStoreException(
                    SecretStoreError.Unavailable,
                    "secret-tool could not be started.");
            }
        }
        catch (Win32Exception exception)
        {
            throw new SecretStoreException(
                SecretStoreError.Unavailable,
                "secret-tool is unavailable.",
                exception);
        }
        catch (InvalidOperationException exception)
        {
            throw new SecretStoreException(
                SecretStoreError.Unavailable,
                "secret-tool is unavailable.",
                exception);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_timeout);
        Task<byte[]>? stdoutTask = null;
        Task<byte[]>? stderrTask = null;
        byte[]? standardOutput = null;
        byte[]? standardError = null;
        LinuxSecretToolProcessResult? result = null;
        Exception? operationFailure = null;
        var cleanupFailures = new List<Exception>();
        var standardInputClosed = false;

        try
        {
            var stopProcess = () => KillProcess(process);
            stdoutTask = ReadLimitedBytesAsync(
                process.StandardOutput.BaseStream,
                MaximumStandardOutputBytes,
                stopProcess,
                timeout.Token);
            stderrTask = ReadLimitedBytesAsync(
                process.StandardError.BaseStream,
                MaximumStandardErrorBytes,
                stopProcess,
                timeout.Token);

            if (standardInput is not null)
            {
                await process.StandardInput.BaseStream
                    .WriteAsync(standardInput, timeout.Token)
                    .ConfigureAwait(false);
                await process.StandardInput.BaseStream
                    .FlushAsync(timeout.Token)
                    .ConfigureAwait(false);
            }

            process.StandardInput.Close();
            standardInputClosed = true;
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            standardOutput = await stdoutTask.ConfigureAwait(false);
            standardError = await stderrTask.ConfigureAwait(false);
            result = new LinuxSecretToolProcessResult(
                process.ExitCode,
                standardOutput,
                standardError);
            standardOutput = null;
            standardError = null;
        }
        catch (OperationCanceledException exception) when (cancellationToken.IsCancellationRequested)
        {
            operationFailure = exception;
        }
        catch (OperationCanceledException exception)
        {
            operationFailure = new SecretStoreException(
                failure,
                "The system credential store operation timed out.",
                exception);
        }
        catch (Exception exception) when (IsProcessFailure(exception))
        {
            operationFailure = new SecretStoreException(
                failure,
                "The system credential store process failed.",
                exception);
        }
        finally
        {
            if (!standardInputClosed)
            {
                CloseStandardInput(process, cleanupFailures);
            }

            await KillAndWaitAsync(process, cleanupFailures).ConfigureAwait(false);
            if (result is null)
            {
                await ObserveAndClearReadAsync(
                        stdoutTask,
                        timeout.Token,
                        cleanupFailures)
                    .ConfigureAwait(false);
                await ObserveAndClearReadAsync(
                        stderrTask,
                        timeout.Token,
                        cleanupFailures)
                    .ConfigureAwait(false);
                if (standardOutput is not null)
                {
                    CryptographicOperations.ZeroMemory(standardOutput);
                }

                if (standardError is not null)
                {
                    CryptographicOperations.ZeroMemory(standardError);
                }
            }
        }

        if (cleanupFailures.Count == 0)
        {
            if (operationFailure is null)
            {
                return result
                    ?? throw new InvalidOperationException("The credential store process completed without a result.");
            }

            ExceptionDispatchInfo.Capture(operationFailure).Throw();
            throw new UnreachableException();
        }

        result?.Dispose();
        var failures = new List<Exception>();
        if (operationFailure is not null)
        {
            failures.Add(operationFailure);
        }

        failures.AddRange(cleanupFailures);
        var aggregate = new AggregateException(
            "The system credential store operation failed and process cleanup did not complete.",
            failures);
        if (operationFailure is OperationCanceledException && cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(
                "The system credential store operation was canceled and process cleanup did not complete.",
                aggregate,
                cancellationToken);
        }

        if (operationFailure is SecretStoreException storeException)
        {
            throw new SecretStoreException(
                storeException.Error,
                "The system credential store operation failed and process cleanup did not complete.",
                aggregate);
        }

        throw new SecretStoreException(
            failure,
            "The system credential store operation failed and process cleanup did not complete.",
            aggregate);
    }

    private static async Task<byte[]> ReadLimitedBytesAsync(
        Stream stream,
        int maximumBytes,
        Action onLimit,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[4096];
        using var output = new MemoryStream();
        try
        {
            while (true)
            {
                var read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                if (output.Length + read > maximumBytes)
                {
                    onLimit();
                    throw new InvalidDataException("The credential store process produced too much output.");
                }

                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }

            return output.ToArray();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
            var content = output.GetBuffer();
            CryptographicOperations.ZeroMemory(content);
        }
    }

    private static async Task ObserveAndClearReadAsync(
        Task<byte[]>? task,
        CancellationToken expectedCancellation,
        List<Exception> cleanupFailures)
    {
        if (task is null)
        {
            return;
        }

        try
        {
            var bytes = await task
                .WaitAsync(ProcessCleanupTimeout, CancellationToken.None)
                .ConfigureAwait(false);
            CryptographicOperations.ZeroMemory(bytes);
        }
        catch (OperationCanceledException) when (expectedCancellation.IsCancellationRequested)
        {
        }
        catch (InvalidDataException)
        {
        }
        catch (Exception exception)
        {
            cleanupFailures.Add(exception);
        }
    }

    private static async Task KillAndWaitAsync(
        Process process,
        List<Exception> cleanupFailures)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process
                    .WaitForExitAsync(CancellationToken.None)
                    .WaitAsync(ProcessCleanupTimeout, CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (IsProcessAlreadyExited(process))
        {
        }
        catch (Exception exception)
        {
            cleanupFailures.Add(exception);
        }
    }

    private static void KillProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception exception) when (IsProcessAlreadyExited(process))
        {
        }
    }

    private static void CloseStandardInput(
        Process process,
        List<Exception> cleanupFailures)
    {
        try
        {
            process.StandardInput.Close();
        }
        catch (Exception exception)
        {
            cleanupFailures.Add(exception);
        }
    }

    private static bool IsProcessFailure(Exception exception)
    {
        return exception is IOException or
            InvalidDataException or
            UnauthorizedAccessException or
            Win32Exception or
            InvalidOperationException;
    }

    private static bool IsProcessAlreadyExited(Process process)
    {
        try
        {
            return process.HasExited;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        catch (Win32Exception)
        {
            return false;
        }
    }

    private static ReadOnlySpan<byte> TrimSecretToolLineFeed(ReadOnlySpan<byte> value)
    {
        return value.Length > 0 && value[^1] == (byte)'\n'
            ? value[..^1]
            : value;
    }

    internal static void ValidateStoreValue(ReadOnlySpan<byte> value)
    {
        if (value.IndexOf((byte)0) >= 0)
        {
            throw new SecretStoreException(
                SecretStoreError.Write,
                "The system credential store does not support null bytes.");
        }

        ValidateUtf8(
            value,
            SecretStoreError.Write,
            "The secret must be valid UTF-8 for the system credential store.");
    }

    private static void ValidateUtf8(
        ReadOnlySpan<byte> value,
        SecretStoreError error,
        string message)
    {
        if (!Utf8.IsValid(value))
        {
            throw new SecretStoreException(error, message);
        }
    }
}

internal sealed class LinuxSecretToolProcessResult : IDisposable
{
    private int _disposed;

    public LinuxSecretToolProcessResult(
        int exitCode,
        byte[] standardOutput,
        byte[] standardError)
    {
        ExitCode = exitCode;
        StandardOutput = standardOutput ?? throw new ArgumentNullException(nameof(standardOutput));
        StandardError = standardError ?? throw new ArgumentNullException(nameof(standardError));
    }

    public int ExitCode { get; }

    public byte[] StandardOutput { get; }

    public byte[] StandardError { get; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        CryptographicOperations.ZeroMemory(StandardOutput);
        CryptographicOperations.ZeroMemory(StandardError);
    }
}
