using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

namespace NestDeck.Platform;

/// <summary>
/// Owns the single Windows notification-area icon for the workspace window.
/// The icon handle is borrowed from the workspace window and is never destroyed here.
/// </summary>
internal sealed class ShellTrayIcon : IDisposable
{
    private const uint NimAdd = 0;
    private const uint NimModify = 1;
    private const uint NimDelete = 2;
    private const uint NimSetVersion = 4;
    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;
    private const uint NifShowTip = 0x00000080;
    private const uint NotifyIconVersion4 = 4;
    private const uint NinKeySelect = 0x0401;
    private const uint WmContextMenu = 0x007B;
    private const uint WmLeftButtonDoubleClick = 0x0203;
    private const uint WmGetIcon = 0x007F;
    private const int IconSmall = 0;
    private const int IconSmall2 = 2;
    private const int IconBig = 1;

    private readonly Window _window;
    private readonly nint _windowHandle;
    private readonly uint _iconId;
    private readonly uint _callbackMessage;
    private readonly Action _activate;
    private readonly Action _contextMenuRequested;
    private readonly uint _taskbarCreatedMessage;
    private nint _iconHandle;
    private string _toolTip;
    private bool _hookInstalled;
    private bool _registered;
    private int _disposed;

    internal ShellTrayIcon(
        Window window,
        nint windowHandle,
        uint iconId,
        uint callbackMessage,
        string toolTip,
        Action activate,
        Action contextMenuRequested)
    {
        _window = window ?? throw new ArgumentNullException(nameof(window));
        _windowHandle = windowHandle != 0
            ? windowHandle
            : throw new ArgumentOutOfRangeException(nameof(windowHandle));
        _iconId = iconId;
        _callbackMessage = callbackMessage;
        _toolTip = toolTip ??
            throw new ArgumentNullException(nameof(toolTip));
        _activate = activate ??
            throw new ArgumentNullException(nameof(activate));
        _contextMenuRequested = contextMenuRequested ??
            throw new ArgumentNullException(nameof(contextMenuRequested));
        _taskbarCreatedMessage =
            RegisterWindowMessageW("TaskbarCreated");
        if (_taskbarCreatedMessage == 0)
        {
            throw new Win32Exception(
                Marshal.GetLastPInvokeError(),
                "The TaskbarCreated message could not be registered.");
        }
    }

    internal event Action<bool, Exception?>? AvailabilityChanged;

    internal bool IsRegistered => _registered;

    internal void Show()
    {
        ObjectDisposedException.ThrowIf(
            Volatile.Read(ref _disposed) != 0,
            this);
        if (_registered)
        {
            return;
        }

        Win32Properties.AddWndProcHookCallback(
            _window,
            OnWindowMessage);
        _hookInstalled = true;
        try
        {
            AddIcon();
            _window.Screens.Changed += OnScreensChanged;
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal void SetToolTip(string toolTip)
    {
        ArgumentNullException.ThrowIfNull(toolTip);
        _toolTip = toolTip;
        if (!_registered)
        {
            return;
        }

        var data = CreateData(NifTip | NifShowTip);
        if (!Shell_NotifyIconW(NimModify, ref data))
        {
            throw new Win32Exception(
                Marshal.GetLastPInvokeError(),
                "The tray tooltip could not be updated.");
        }
    }

    internal static bool TryGetIconRect(
        nint windowHandle,
        uint iconId,
        out PixelRect rect)
    {
        rect = default;
        if (windowHandle == 0)
        {
            return false;
        }

        var identifier = new NOTIFYICONIDENTIFIER
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONIDENTIFIER>(),
            hWnd = windowHandle,
            uID = iconId
        };
        if (Shell_NotifyIconGetRect(ref identifier, out var nativeRect) != 0 ||
            nativeRect.Right <= nativeRect.Left ||
            nativeRect.Bottom <= nativeRect.Top)
        {
            return false;
        }

        rect = new PixelRect(
            nativeRect.Left,
            nativeRect.Top,
            nativeRect.Right - nativeRect.Left,
            nativeRect.Bottom - nativeRect.Top);
        return true;
    }

    internal static bool TryGetCursorRect(out PixelRect rect)
    {
        if (GetCursorPos(out var point))
        {
            rect = new PixelRect(point.X, point.Y, 1, 1);
            return true;
        }

        rect = default;
        return false;
    }

    internal static bool IsActivationNotification(uint notification) =>
        notification is NinKeySelect or WmLeftButtonDoubleClick;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        DeleteIcon();

        if (_hookInstalled)
        {
            _window.Screens.Changed -= OnScreensChanged;
            var handle = _window.TryGetPlatformHandle();
            if (handle is
                {
                    HandleDescriptor: "HWND",
                    Handle: var current
                } &&
                current == _windowHandle)
            {
                Win32Properties.RemoveWndProcHookCallback(
                    _window,
                    OnWindowMessage);
            }

            _hookInstalled = false;
        }
    }

    private void AddIcon()
    {
        _iconHandle = GetWindowIconHandle();
        var data = CreateData(
            NifMessage | NifIcon | NifTip | NifShowTip);
        if (!Shell_NotifyIconW(NimAdd, ref data))
        {
            throw new Win32Exception(
                Marshal.GetLastPInvokeError(),
                "The tray icon could not be added.");
        }

        _registered = true;
        SetVersion();
        RefreshIcon();
    }

    private void SetVersion()
    {
        var data = CreateData(0);
        data.uVersion = NotifyIconVersion4;
        if (!Shell_NotifyIconW(NimSetVersion, ref data))
        {
            throw new Win32Exception(
                Marshal.GetLastPInvokeError(),
                "The tray icon version could not be set.");
        }
    }

    private NOTIFYICONDATAW CreateData(uint flags)
    {
        return new NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
            hWnd = _windowHandle,
            uID = _iconId,
            uFlags = flags,
            uCallbackMessage = _callbackMessage,
            hIcon = _iconHandle,
            szTip = _toolTip,
            szInfo = string.Empty,
            szInfoTitle = string.Empty
        };
    }

    private void OnScreensChanged(object? sender, EventArgs args)
    {
        if (_registered)
        {
            RefreshIcon();
        }
    }

    private void RefreshIcon()
    {
        try
        {
            var icon = GetWindowIconHandle();
            if (icon == _iconHandle)
            {
                return;
            }

            var data = CreateData(NifIcon);
            data.hIcon = icon;
            if (!Shell_NotifyIconW(NimModify, ref data))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }

            _iconHandle = icon;
        }
        catch (Exception exception)
        {
            Trace.TraceWarning("The tray icon could not be resized. {0}", exception);
        }
    }

    private nint GetWindowIconHandle()
    {
        // The tray may be on a different monitor from the workspace. Its bounds exist only after NIM_ADD.
        var screens = _window.Screens;
        var screen = _registered && TryGetIconRect(_windowHandle, _iconId, out var rect)
            ? screens.ScreenFromBounds(rect)
            : null;
        var scaling = (screen ?? screens.Primary)?.Scaling ?? _window.DesktopScaling;
        var dpi = (int)Math.Round(96 * scaling);
        var icon = SendMessageW(_windowHandle, WmGetIcon, IconSmall2, dpi);
        if (icon == 0)
        {
            icon = SendMessageW(_windowHandle, WmGetIcon, IconSmall, dpi);
        }

        if (icon == 0)
        {
            icon = SendMessageW(_windowHandle, WmGetIcon, IconBig, dpi);
        }

        return icon != 0
            ? icon
            : throw new InvalidOperationException(
                "The workspace window did not provide an icon for the system tray.");
    }

    private nint OnWindowMessage(
        nint windowHandle,
        uint message,
        nint wParam,
        nint lParam,
        ref bool handled)
    {
        if (windowHandle != _windowHandle)
        {
            return 0;
        }

        if (message == _callbackMessage)
        {
            var value = lParam.ToInt64();
            var notification = (uint)(value & 0xFFFF);
            var iconId = (uint)((value >> 16) & 0xFFFF);
            if (iconId != _iconId)
            {
                handled = true;
                return 0;
            }

            if (IsActivationNotification(notification))
            {
                _activate();
            }
            else if (notification == WmContextMenu)
            {
                Dispatcher.UIThread.Post(
                    _contextMenuRequested,
                    DispatcherPriority.Input);
            }

            handled = true;
            return 0;
        }

        if (message != _taskbarCreatedMessage)
        {
            return 0;
        }

        ReRegister();
        handled = true;
        return 0;
    }

    private void ReRegister()
    {
        DeleteIcon();
        try
        {
            AddIcon();
            AvailabilityChanged?.Invoke(true, null);
        }
        catch (Exception exception)
        {
            DeleteIcon();
            AvailabilityChanged?.Invoke(false, exception);
        }
    }

    private void DeleteIcon()
    {
        if (!_registered)
        {
            return;
        }

        var data = CreateData(0);
        if (!Shell_NotifyIconW(NimDelete, ref data))
        {
            Trace.TraceWarning(
                "The tray icon could not be removed. Windows error {0}.",
                Marshal.GetLastPInvokeError());
        }

        _registered = false;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public nint hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public nint hIcon;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;

        public uint dwState;
        public uint dwStateMask;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;

        public uint uVersion;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;

        public uint dwInfoFlags;
        public Guid guidItem;
        public nint hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NOTIFYICONIDENTIFIER
    {
        public uint cbSize;
        public nint hWnd;
        public uint uID;
        public Guid guidItem;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport(
        "shell32.dll",
        CharSet = CharSet.Unicode,
        ExactSpelling = true,
        SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIconW(
        uint message,
        ref NOTIFYICONDATAW data);

    [DllImport(
        "shell32.dll",
        CharSet = CharSet.Unicode,
        ExactSpelling = true)]
    private static extern int Shell_NotifyIconGetRect(
        ref NOTIFYICONIDENTIFIER identifier,
        out RECT iconLocation);

    [DllImport(
        "user32.dll",
        CharSet = CharSet.Unicode,
        ExactSpelling = true,
        SetLastError = true)]
    private static extern uint RegisterWindowMessageW(string message);

    [DllImport(
        "user32.dll",
        CharSet = CharSet.Unicode,
        ExactSpelling = true)]
    private static extern nint SendMessageW(
        nint windowHandle,
        uint message,
        nint wParam,
        nint lParam);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT point);
}
