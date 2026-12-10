using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Remote.UI.Platform;

internal delegate bool KeyboardGrabInterceptor(
    uint virtualKey,
    ushort scanCode,
    bool extended,
    bool isUp);

internal sealed class KeyboardGrabFailureEventArgs(string message) : EventArgs
{
    public string Message { get; } = message;
}

internal interface IKeyboardGrab : IDisposable
{
    bool IsSupported { get; }

    bool IsInstalled { get; }

    bool IsEngaged { get; }

    string? LastError { get; }

    event EventHandler<KeyboardGrabFailureEventArgs>? Faulted;

    KeyboardGrabInterceptor? Interceptor { get; set; }

    bool TryAttach(IntPtr windowHandle, out string? error);

    bool TrySetEngaged(bool engaged, out string? error);

    bool TryDispose(out string? error);
}

internal static class KeyboardGrab
{
    public static IKeyboardGrab CreateDefault()
    {
        return OperatingSystem.IsWindows()
            ? new WindowsKeyboardGrab()
            : new UnsupportedKeyboardGrab();
    }
}

internal sealed class UnsupportedKeyboardGrab : IKeyboardGrab
{
    private string? _lastError;

    public bool IsSupported => false;

    public bool IsInstalled => false;

    public bool IsEngaged => false;

    public string? LastError => _lastError;

    public event EventHandler<KeyboardGrabFailureEventArgs>? Faulted;

    public KeyboardGrabInterceptor? Interceptor { get; set; }

    public bool TryAttach(IntPtr windowHandle, out string? error)
    {
        error = _lastError = "Keyboard capture is only available on Windows.";
        return false;
    }

    public bool TrySetEngaged(bool engaged, out string? error)
    {
        error = _lastError = "Keyboard capture is only available on Windows.";
        return false;
    }

    public void Dispose()
    {
        _lastError = null;
    }

    public bool TryDispose(out string? error)
    {
        _lastError = null;
        error = null;
        return true;
    }
}

[SupportedOSPlatform("windows")]
internal sealed class WindowsKeyboardGrab : IKeyboardGrab
{
    private const int WhKeyboardLowLevel = 13;
    private const int HcAction = 0;
    private const uint LowLevelKeyExtended = 0x01;
    private const uint LowLevelKeyInjected = 0x10;
    private const uint LowLevelKeyUp = 0x80;
    private static readonly IntPtr SuppressKey = new(1);
    private static readonly HashSet<WindowsKeyboardGrab> PendingCleanup = [];

    private readonly LowLevelKeyboardProc _callback;
    private IntPtr _hookHandle;
    private IntPtr _windowHandle;
    private bool _engaged;
    private bool _disposed;

    public WindowsKeyboardGrab()
    {
        _callback = OnKeyboardEvent;
    }

    public bool IsSupported => true;

    public bool IsInstalled => _hookHandle != IntPtr.Zero;

    public bool IsEngaged => _engaged;

    public string? LastError { get; private set; }

    public event EventHandler<KeyboardGrabFailureEventArgs>? Faulted;

    public KeyboardGrabInterceptor? Interceptor { get; set; }

    public bool TryAttach(IntPtr windowHandle, out string? error)
    {
        if (_disposed)
        {
            return Fail(
                "The keyboard hook has already been disposed.",
                out error);
        }

        if (windowHandle == IntPtr.Zero)
        {
            return Fail(
                "The workspace window has no native handle.",
                out error);
        }

        _windowHandle = windowHandle;
        Succeed(out error);
        return true;
    }

    public bool TrySetEngaged(bool engaged, out string? error)
    {
        if (_disposed)
        {
            return Fail(
                "The keyboard hook has already been disposed.",
                out error);
        }

        if (!engaged)
        {
            _engaged = false;
            return TryUninstallHook(out error);
        }

        if (_windowHandle == IntPtr.Zero)
        {
            _engaged = false;
            return Fail(
                "The workspace window has no native handle.",
                out error);
        }

        if (_hookHandle != IntPtr.Zero)
        {
            _engaged = true;
            Succeed(out error);
            return true;
        }

        var moduleHandle = GetModuleHandle(null);
        _hookHandle = SetWindowsHookEx(
            WhKeyboardLowLevel,
            _callback,
            moduleHandle,
            0);
        if (_hookHandle == IntPtr.Zero)
        {
            _engaged = false;
            return Fail(
                CreateWin32Error(
                    "The low-level keyboard hook could not be installed."),
                out error);
        }

        _engaged = true;
        Succeed(out error);
        return true;
    }

    public void Dispose()
    {
        _ = TryDispose(out _);
    }

    public bool TryDispose(out string? error)
    {
        if (_disposed)
        {
            Succeed(out error);
            return true;
        }

        _engaged = false;
        if (!TryUninstallHook(out error))
        {
            return false;
        }

        _disposed = true;
        return true;
    }

    internal bool TryProcessKeyboardEvent(
        uint virtualKey,
        uint scanCode,
        uint hookFlags)
    {
        if ((hookFlags & LowLevelKeyInjected) != 0 ||
            scanCode is 0 or > byte.MaxValue ||
            Interceptor is not { } interceptor)
        {
            return false;
        }

        try
        {
            return interceptor(
                virtualKey,
                (ushort)scanCode,
                (hookFlags & LowLevelKeyExtended) != 0,
                (hookFlags & LowLevelKeyUp) != 0);
        }
        catch (Exception exception)
        {
            ReportFailure(
                "A captured key could not be processed. " +
                DescribeException(exception));
            return false;
        }
    }

    private bool TryUninstallHook(out string? error)
    {
        if (_hookHandle == IntPtr.Zero)
        {
            Succeed(out error);
            return true;
        }

        if (!UnhookWindowsHookEx(_hookHandle))
        {
            var message = CreateWin32Error(
                "The low-level keyboard hook could not be released.");
            RetainForCleanup(this);
            return Fail(message, out error);
        }

        _hookHandle = IntPtr.Zero;
        ReleaseCleanupRetention(this);
        Succeed(out error);
        return true;
    }

    private IntPtr OnKeyboardEvent(
        int nCode,
        IntPtr wParam,
        IntPtr lParam)
    {
        try
        {
            if (nCode != HcAction ||
                !_engaged ||
                _windowHandle == IntPtr.Zero ||
                GetForegroundWindow() != _windowHandle)
            {
                return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
            }

            var virtualKey = (uint)Marshal.ReadInt32(lParam, 0);
            var scanCode = (uint)Marshal.ReadInt32(lParam, 4);
            var hookFlags = (uint)Marshal.ReadInt32(lParam, 8);
            var suppress = TryProcessKeyboardEvent(
                virtualKey,
                scanCode,
                hookFlags);
            return suppress
                ? SuppressKey
                : CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
        }
        catch (Exception exception)
        {
            ReportFailure(
                "Keyboard capture failed while processing input. " +
                DescribeException(exception));
            return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
        }
    }

    private void ReportFailure(string message)
    {
        LastError = message;
        var handler = Faulted;
        if (handler is null)
        {
            return;
        }

        try
        {
            handler(
                this,
                new KeyboardGrabFailureEventArgs(message));
        }
        catch (Exception exception)
        {
            Trace.TraceError(
                "Keyboard capture failure notification failed. {0}",
                DescribeException(exception));
        }
    }

    private bool Fail(string message, out string? error)
    {
        LastError = error = message;
        return false;
    }

    private void Succeed(out string? error)
    {
        LastError = null;
        error = null;
    }

    private static string DescribeException(Exception exception)
    {
        return $"{exception.GetType().Name}: {exception.Message}";
    }

    private static void RetainForCleanup(WindowsKeyboardGrab grab)
    {
        lock (PendingCleanup)
        {
            PendingCleanup.Add(grab);
        }
    }

    private static void ReleaseCleanupRetention(WindowsKeyboardGrab grab)
    {
        lock (PendingCleanup)
        {
            PendingCleanup.Remove(grab);
        }
    }

    private static string CreateWin32Error(string message)
    {
        return $"{message} {new Win32Exception(Marshal.GetLastWin32Error()).Message}";
    }

    private delegate IntPtr LowLevelKeyboardProc(
        int nCode,
        IntPtr wParam,
        IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(
        int idHook,
        LowLevelKeyboardProc lpfn,
        IntPtr hMod,
        uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(
        IntPtr hhk,
        int nCode,
        IntPtr wParam,
        IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);
}
