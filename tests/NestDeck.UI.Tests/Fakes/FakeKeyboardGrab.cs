using NestDeck.Platform;

namespace NestDeck.UI.Tests;

internal sealed class FakeKeyboardGrab : IKeyboardGrab
{
    public bool IsSupported { get; set; } = true;

    public bool IsInstalled { get; private set; }

    public bool IsEngaged { get; private set; }

    public string? LastError { get; private set; }

    public event EventHandler<KeyboardGrabFailureEventArgs>? Faulted;

    public KeyboardGrabInterceptor? Interceptor { get; set; }

    public bool AttachSucceeds { get; set; } = true;

    public bool EngageSucceeds { get; set; } = true;

    public bool ReleaseSucceeds { get; set; } = true;

    public string AttachError { get; set; } = "attach failed";

    public string EngageError { get; set; } = "engage failed";

    public string ReleaseError { get; set; } = "release failed";

    public IntPtr WindowHandle { get; private set; }

    public int AttachCount { get; private set; }

    public int EngageCount { get; private set; }

    public int ReleaseCount { get; private set; }

    public int DisposeCount { get; private set; }

    public bool TryAttach(IntPtr windowHandle, out string? error)
    {
        AttachCount++;
        WindowHandle = windowHandle;
        if (!AttachSucceeds)
        {
            error = AttachError;
            LastError = error;
            return false;
        }

        error = null;
        return true;
    }

    public bool TrySetEngaged(bool engaged, out string? error)
    {
        if (engaged)
        {
            EngageCount++;
            if (!EngageSucceeds)
            {
                IsEngaged = false;
                error = EngageError;
                LastError = error;
                return false;
            }

            IsInstalled = true;
            IsEngaged = true;
        }
        else
        {
            ReleaseCount++;
            IsEngaged = false;
            if (!ReleaseSucceeds)
            {
                error = ReleaseError;
                LastError = error;
                return false;
            }

            IsInstalled = false;
        }

        error = null;
        return true;
    }

    public void ReportFailure(string message)
    {
        LastError = message;
        Faulted?.Invoke(
            this,
            new KeyboardGrabFailureEventArgs(message));
    }

    public bool TryDispose(out string? error)
    {
        DisposeCount++;
        IsEngaged = false;
        if (!ReleaseSucceeds)
        {
            error = ReleaseError;
            LastError = error;
            return false;
        }

        IsInstalled = false;
        LastError = null;
        error = null;
        return true;
    }

    public bool Intercept(
        uint virtualKey,
        ushort scanCode,
        bool extended,
        bool isUp)
    {
        return Interceptor?.Invoke(
            virtualKey,
            scanCode,
            extended,
            isUp) == true;
    }

    public void Dispose()
    {
        _ = TryDispose(out _);
    }
}
