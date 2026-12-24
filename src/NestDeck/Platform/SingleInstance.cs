using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace NestDeck.Platform;

internal sealed class SingleInstance : IDisposable
{
    private const byte Activate = 1;
    private const int ConnectAttemptMs = 150;
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(2);
    private const PipeOptions LocalPipeOptions = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;

    private readonly CancellationTokenSource _stopping = new();
    private readonly string _pipeName;
    private Task? _listener;

    private SingleInstance(string pipeName)
    {
        _pipeName = pipeName;
    }

    internal static string UserEndpoint()
    {
        var identity = Environment.UserName;
        if (OperatingSystem.IsWindows())
        {
            using var user = WindowsIdentity.GetCurrent();
            identity = user.User?.Value ?? throw new InvalidOperationException("The current user SID is unavailable.");
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(identity));
        // Older versions share this profile and must use the same mutex and activation pipe.
        return "Remote.UI-" + Convert.ToHexString(hash.AsSpan(0, 16));
    }

    internal static int Run(string endpoint, Func<SingleInstance, int> startDesktop, bool activateExisting = true)
    {
        // Keep ownership on the desktop thread until the application has finished shutting down.
        using var owner = new Mutex(false, endpoint, new NamedWaitHandleOptions
        {
            CurrentUserOnly = true,
            CurrentSessionOnly = false,
        });
        using var timeout = new CancellationTokenSource(StartupTimeout);
        var pipeName = OperatingSystem.IsWindows() ? endpoint : Path.Combine("/tmp", endpoint);

        while (!timeout.IsCancellationRequested)
        {
            if (TryAcquire(owner))
            {
                try
                {
                    using var instance = new SingleInstance(pipeName);
                    return startDesktop(instance);
                }
                finally
                {
                    owner.ReleaseMutex();
                }
            }

            if (!activateExisting || TryNotifyAsync(pipeName, timeout.Token).GetAwaiter().GetResult())
            {
                return 0;
            }
        }

        Trace.TraceError("The existing NestDeck window did not accept the activation request.");
        return 1;
    }

    private static bool TryAcquire(Mutex owner)
    {
        try
        {
            return owner.WaitOne(0);
        }
        catch (AbandonedMutexException)
        {
            return true;
        }
    }

    internal void StartListening(Func<CancellationToken, Task<bool>> restoreWindow)
    {
        var pipe = new NamedPipeServerStream(_pipeName, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, LocalPipeOptions);
        _listener = ListenAsync(pipe, restoreWindow);
    }

    private async Task ListenAsync(NamedPipeServerStream pipe, Func<CancellationToken, Task<bool>> restoreWindow)
    {
        using (pipe)
        {
            var stopping = _stopping.Token;
            var message = new byte[1];
            try
            {
                while (!stopping.IsCancellationRequested)
                {
                    await pipe.WaitForConnectionAsync(stopping).ConfigureAwait(false);
                    try
                    {
                        using var request = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                        request.CancelAfter(RequestTimeout);
                        var token = request.Token;
                        if (await pipe.ReadAsync(message, token).ConfigureAwait(false) == 1 &&
                            message[0] == Activate && await restoreWindow(token).ConfigureAwait(false))
                        {
                            await pipe.WriteAsync(message, token).ConfigureAwait(false);
                            // Disconnecting a Windows pipe can discard a reply the client has yet to read.
                            await pipe.ReadAsync(message, token).ConfigureAwait(false);
                        }
                    }
                    catch (IOException exception)
                    {
                        Trace.TraceWarning("The NestDeck activation client disconnected. {0}", exception.Message);
                    }
                    catch (OperationCanceledException) when (!stopping.IsCancellationRequested)
                    {
                        Trace.TraceWarning("The NestDeck activation request timed out.");
                    }
                    finally
                    {
                        pipe.Disconnect();
                    }
                }
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                Trace.TraceError("The NestDeck activation listener stopped. {0}", exception);
            }
        }
    }

    private static async Task<bool> TryNotifyAsync(string pipeName, CancellationToken token)
    {
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, LocalPipeOptions);
        try
        {
            await pipe.ConnectAsync(ConnectAttemptMs, token).ConfigureAwait(false);
            await pipe.WriteAsync(new byte[] { Activate }, token).ConfigureAwait(false);
            var response = new byte[1];
            return await pipe.ReadAsync(response, token).ConfigureAwait(false) == 1 && response[0] == Activate;
        }
        catch (TimeoutException)
        {
            return false;
        }
        catch (IOException)
        {
            // The owner may have closed its activation pipe before releasing the mutex.
            return false;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return false;
        }
    }

    public void Dispose()
    {
        _stopping.Cancel();
        _listener?.GetAwaiter().GetResult();
        _stopping.Dispose();
    }
}
