using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform;
using Avalonia.Threading;
using Remote.UI.Models.Settings;

namespace Remote.UI.Platform;

public enum LauncherHotkeyFailure
{
    None,
    Conflict,
    RegistrationFailed,
    UnregisterFailed,
    NotAttached
}

public sealed record LauncherHotkeyState(
    bool IsAvailable,
    string Shortcut,
    LauncherHotkeyFailure Failure = LauncherHotkeyFailure.None,
    string? Detail = null);

public sealed class LauncherHotkeyPreparation : IDisposable
{
    private readonly Func<LauncherHotkeyFailure> _commit;
    private readonly Action _cancel;
    private bool _completed;

    internal LauncherHotkeyPreparation(
        Action commit,
        Action cancel,
        LauncherHotkeyFailure failure = LauncherHotkeyFailure.None,
        string? detail = null)
        : this(
            () =>
            {
                commit();
                return LauncherHotkeyFailure.None;
            },
            cancel,
            failure,
            detail)
    {
    }

    internal LauncherHotkeyPreparation(
        Func<LauncherHotkeyFailure> commit,
        Action cancel,
        LauncherHotkeyFailure failure = LauncherHotkeyFailure.None,
        string? detail = null)
    {
        _commit = commit;
        _cancel = cancel;
        Failure = failure;
        Detail = detail;
        CommitFailure = failure;
    }

    public bool IsSuccess => Failure == LauncherHotkeyFailure.None;

    public LauncherHotkeyFailure Failure { get; }

    public string? Detail { get; }

    public LauncherHotkeyFailure CommitFailure { get; private set; }

    public bool Commit()
    {
        if (_completed)
        {
            return CommitFailure == LauncherHotkeyFailure.None;
        }

        _completed = true;
        if (IsSuccess)
        {
            CommitFailure = _commit();
        }

        return CommitFailure == LauncherHotkeyFailure.None;
    }

    public void Cancel()
    {
        if (_completed)
        {
            return;
        }

        _completed = true;
        _cancel();
    }

    public void Dispose()
    {
        Cancel();
    }
}

public interface ILauncherHotkeyService : IDisposable
{
    bool IsGlobal { get; }

    LauncherHotkeyState State { get; }

    LauncherShortcut? ActiveShortcut { get; }

    event EventHandler? Activated;

    event EventHandler? StateChanged;

    void Attach(Window window);

    void ApplySaved(string shortcut);

    LauncherHotkeyPreparation PrepareChange(string shortcut);

    bool MatchesForegroundShortcut(
        Key key,
        KeyModifiers modifiers,
        bool isComposing);

    void BeginCapture();

    void EndCapture();
}

internal interface IHotkeyRegistrar : IDisposable
{
    void Attach(Window window, Action<int> pressed);

    bool TryRegister(
        int id,
        LauncherShortcut shortcut,
        out int errorCode);

    bool TryUnregister(int id, out int errorCode);
}

public sealed class LauncherHotkeyService : ILauncherHotkeyService
{
    private const int ActiveId = 1;
    private const int CandidateId = 2;
    private const uint HotkeyMessage = 0x0312;
    private const uint NoRepeat = 0x4000;

    private readonly bool _isWindows;
    private IHotkeyRegistrar? _registrar;
    private Window? _window;
    private int _activeId;
    private LauncherShortcut? _activeShortcut;
    private int _candidateId;
    private bool _candidateRegistered;
    private bool _capturing;
    private bool _disposed;
    private LauncherHotkeyState _state = new(
        false,
        LauncherShortcut.PlatformDefault.Text);

    internal LauncherHotkeyService(
        IHotkeyRegistrar? registrar,
        bool isWindows)
    {
        _registrar = registrar;
        _isWindows = isWindows;
    }

    public static ILauncherHotkeyService CreateDefault()
    {
        return OperatingSystem.IsWindows()
            ? new LauncherHotkeyService(
                new WindowsHotkeyRegistrar(),
                isWindows: true)
            : new LauncherHotkeyService(
                registrar: null,
                isWindows: false);
    }

    public bool IsGlobal => _isWindows;

    public LauncherHotkeyState State => _state;

    public LauncherShortcut? ActiveShortcut => _activeShortcut;

    public event EventHandler? Activated;

    public event EventHandler? StateChanged;

    public void Attach(Window window)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(window);
        if (_window is not null)
        {
            throw new InvalidOperationException(
                "The launcher hotkey service is already attached.");
        }

        _window = window;
        if (!_isWindows)
        {
            return;
        }

        _registrar?.Attach(window, OnHotkeyMessage);
    }

    public void ApplySaved(string shortcut)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var parsed = ParseShortcut(shortcut);
        if (!_isWindows)
        {
            _activeShortcut = parsed;
            SetState(new LauncherHotkeyState(true, parsed.Text));
            return;
        }

        if (_window is null)
        {
            SetState(new LauncherHotkeyState(
                false,
                parsed.Text,
                LauncherHotkeyFailure.NotAttached));
            return;
        }

        if (_capturing || _candidateRegistered)
        {
            throw new InvalidOperationException(
                "The launcher hotkey cannot be replaced while it is in use.");
        }

        if (_activeShortcut == parsed && _activeId != 0)
        {
            SetState(new LauncherHotkeyState(true, parsed.Text));
            return;
        }

        var registerId = _activeId == 0 ? ActiveId : CandidateId;
        if (!TryRegister(registerId, parsed, out var errorCode))
        {
            SetState(FailureState(parsed, errorCode));
            return;
        }

        _candidateId = registerId;
        _candidateRegistered = true;
        if (_activeId != 0 &&
            !TryUnregisterRegistration(_activeId, out errorCode))
        {
            var previous = _activeShortcut ?? parsed;
            if (!TryClearPendingCandidate(out var cleanupError))
            {
                SetState(UnregisterFailureState(
                    previous,
                    errorCode,
                    cleanupError));
                return;
            }

            SetState(UnregisterFailureState(previous, errorCode));
            return;
        }

        _activeId = registerId;
        _activeShortcut = parsed;
        _candidateRegistered = false;
        SetState(new LauncherHotkeyState(true, parsed.Text));
    }

    public LauncherHotkeyPreparation PrepareChange(string shortcut)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        LauncherShortcut parsed;
        try
        {
            parsed = ParseShortcut(shortcut);
        }
        catch (InvalidDataException exception)
        {
            return new LauncherHotkeyPreparation(
                static () => { },
                static () => { },
                LauncherHotkeyFailure.RegistrationFailed,
                exception.Message);
        }

        if (_activeShortcut == parsed &&
            !_state.IsAvailable &&
            string.Equals(
                _state.Shortcut,
                parsed.Text,
                StringComparison.Ordinal))
        {
            return new LauncherHotkeyPreparation(
                static () => { },
                static () => { });
        }

        if (!_isWindows)
        {
            return new LauncherHotkeyPreparation(
                () =>
                {
                    _activeShortcut = parsed;
                    SetState(new LauncherHotkeyState(true, parsed.Text));
                },
                static () => { });
        }

        if (_window is null)
        {
            return new LauncherHotkeyPreparation(
                static () => { },
                static () => { },
                LauncherHotkeyFailure.NotAttached);
        }

        if (_capturing)
        {
            return new LauncherHotkeyPreparation(
                static () => { },
                static () => { },
                LauncherHotkeyFailure.RegistrationFailed,
                "Another launcher hotkey change is already in progress.");
        }

        if (_candidateRegistered &&
            !TryClearPendingCandidate(out var cleanupError))
        {
            return new LauncherHotkeyPreparation(
                static () => { },
                static () => { },
                LauncherHotkeyFailure.UnregisterFailed,
                FormatErrorDetail(cleanupError));
        }

        if (_activeShortcut == parsed && _activeId != 0)
        {
            return new LauncherHotkeyPreparation(
                () =>
                {
                    SetState(new LauncherHotkeyState(true, parsed.Text));
                },
                static () => { });
        }

        var candidateId = _activeId == ActiveId ? CandidateId : ActiveId;
        if (!TryRegister(candidateId, parsed, out var errorCode))
        {
            return new LauncherHotkeyPreparation(
                static () => { },
                static () => { },
                errorCode == 1409
                    ? LauncherHotkeyFailure.Conflict
                    : LauncherHotkeyFailure.RegistrationFailed,
                FormatErrorDetail(errorCode));
        }

        _candidateId = candidateId;
        _candidateRegistered = true;
        return new LauncherHotkeyPreparation(
            () =>
            {
                var shortcut = _activeShortcut ?? parsed;
                if (_activeId != 0 &&
                    !TryUnregisterRegistration(
                        _activeId,
                        out var unregisterError))
                {
                    var previous = shortcut;
                    if (!TryClearPendingCandidate(out var cleanupError))
                    {
                        SetState(UnregisterFailureState(
                            previous,
                            unregisterError,
                            cleanupError));
                        return LauncherHotkeyFailure.UnregisterFailed;
                    }

                    SetState(UnregisterFailureState(
                        previous,
                        unregisterError));
                    return LauncherHotkeyFailure.UnregisterFailed;
                }

                _activeId = _candidateId;
                _activeShortcut = parsed;
                _candidateRegistered = false;
                SetState(new LauncherHotkeyState(true, parsed.Text));
                return LauncherHotkeyFailure.None;
            },
            () =>
            {
                if (_candidateRegistered &&
                    !TryClearPendingCandidate(out var unregisterError))
                {
                    SetState(UnregisterFailureState(
                        _activeShortcut ?? parsed,
                        unregisterError));
                }
            });
    }

    public void BeginCapture()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _capturing = true;
    }

    public void EndCapture()
    {
        _capturing = false;
    }

    public void Dispose()
    {
        if (_window is { } window &&
            !window.Dispatcher.CheckAccess())
        {
            window.Dispatcher.Invoke(DisposeCore);
            return;
        }

        DisposeCore();
    }

    private void DisposeCore()
    {
        if (_registrar is null &&
            _window is null &&
            _activeId == 0 &&
            !_candidateRegistered)
        {
            return;
        }

        _disposed = true;
        var cleanupFailed = false;
        var cleanupError = 0;
        if (_candidateRegistered &&
            !TryClearPendingCandidate(out cleanupError))
        {
            cleanupFailed = true;
        }

        if (_activeId != 0 &&
            !TryUnregisterRegistration(_activeId, out cleanupError))
        {
            cleanupFailed = true;
        }

        if (cleanupFailed)
        {
            SetState(UnregisterFailureState(
                _activeShortcut ??
                    LauncherShortcut.PlatformDefault,
                cleanupError));
            return;
        }

        _registrar?.Dispose();
        _registrar = null;
        _window = null;
        _activeId = 0;
        _activeShortcut = null;
        _state = new LauncherHotkeyState(
            false,
            LauncherShortcut.PlatformDefault.Text,
            LauncherHotkeyFailure.NotAttached);
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnHotkeyMessage(int id)
    {
        if (!_disposed &&
            !_capturing &&
            id == _activeId &&
            _activeShortcut is not null)
        {
            Activated?.Invoke(this, EventArgs.Empty);
        }
    }

    public bool MatchesForegroundShortcut(
        Key key,
        KeyModifiers modifiers,
        bool isComposing)
    {
        if (_isWindows ||
            _disposed ||
            _capturing ||
            _activeShortcut is not { } shortcut)
        {
            return false;
        }

        return shortcut.Matches(key, modifiers, isComposing);
    }

    private bool TryClearPendingCandidate(out int errorCode)
    {
        if (!_candidateRegistered)
        {
            errorCode = 0;
            return true;
        }

        return TryUnregisterRegistration(_candidateId, out errorCode);
    }

    private bool TryUnregisterRegistration(int id, out int errorCode)
    {
        if (_registrar is null)
        {
            errorCode = -1;
            return false;
        }

        if (!_registrar.TryUnregister(id, out errorCode))
        {
            return false;
        }

        if (id == _activeId)
        {
            _activeId = 0;
        }

        if (_candidateRegistered && id == _candidateId)
        {
            _candidateRegistered = false;
        }

        return true;
    }

    private bool TryRegister(
        int id,
        LauncherShortcut shortcut,
        out int errorCode)
    {
        if (_registrar is null)
        {
            errorCode = -1;
            return false;
        }

        return _registrar.TryRegister(id, shortcut, out errorCode);
    }

    private void SetState(LauncherHotkeyState state)
    {
        _state = state;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private static LauncherShortcut ParseShortcut(string shortcut)
    {
        return LauncherShortcut.Parse(shortcut);
    }

    private static LauncherHotkeyState FailureState(
        LauncherShortcut shortcut,
        int errorCode)
    {
        return new LauncherHotkeyState(
            false,
            shortcut.Text,
            errorCode == 1409
                ? LauncherHotkeyFailure.Conflict
                : LauncherHotkeyFailure.RegistrationFailed,
            FormatErrorDetail(errorCode));
    }

    private static LauncherHotkeyState UnregisterFailureState(
        LauncherShortcut shortcut,
        int errorCode,
        int? candidateCleanupError = null)
    {
        return new LauncherHotkeyState(
            false,
            shortcut.Text,
            LauncherHotkeyFailure.UnregisterFailed,
            candidateCleanupError is null
                ? FormatErrorDetail(errorCode)
                : FormatCombinedUnregisterDetail(
                    errorCode,
                    candidateCleanupError.Value));
    }

    private static string FormatCombinedUnregisterDetail(
        int activeErrorCode,
        int candidateErrorCode)
    {
        return
            $"Active unregister failed ({FormatErrorDetail(activeErrorCode) ?? "unknown error"}). " +
            $"Candidate cleanup failed ({FormatErrorDetail(candidateErrorCode) ?? "unknown error"}).";
    }

    private static string? FormatErrorDetail(int errorCode)
    {
        return errorCode switch
        {
            0 => "Windows did not return an error code.",
            1409 => null,
            -1 => "The hotkey registrar is unavailable.",
            -2 => "The main window handle is unavailable.",
            -3 => "Windows did not report an unregistration error.",
            _ => $"Windows {errorCode}"
        };
    }

    private sealed class WindowsHotkeyRegistrar : IHotkeyRegistrar
    {
        private Window? _window;
        private Action<int>? _pressed;

        public void Attach(Window window, Action<int> pressed)
        {
            if (_window is not null)
            {
                throw new InvalidOperationException(
                    "The Windows hotkey registrar is already attached.");
            }

            _window = window;
            _pressed = pressed;
            Win32Properties.AddWndProcHookCallback(window, OnWindowMessage);
        }

        public bool TryRegister(
            int id,
            LauncherShortcut shortcut,
            out int errorCode)
        {
            var handle = GetWindowHandle();
            if (handle == 0)
            {
                errorCode = -2;
                return false;
            }

            if (RegisterHotKey(
                    handle,
                    id,
                    shortcut.WindowsModifiers | NoRepeat,
                    shortcut.VirtualKey))
            {
                errorCode = 0;
                return true;
            }

            errorCode = Marshal.GetLastPInvokeError();
            return false;
        }

        public bool TryUnregister(int id, out int errorCode)
        {
            var handle = GetWindowHandle();
            if (handle == 0)
            {
                errorCode = -2;
                return false;
            }

            if (UnregisterHotKey(handle, id))
            {
                errorCode = 0;
                return true;
            }

            errorCode = Marshal.GetLastPInvokeError();
            if (errorCode == 0)
            {
                errorCode = -3;
            }

            return false;
        }

        public void Dispose()
        {
            if (_window is not null)
            {
                Win32Properties.RemoveWndProcHookCallback(
                    _window,
                    OnWindowMessage);
            }

            _window = null;
            _pressed = null;
        }

        private nint OnWindowMessage(
            nint hwnd,
            uint message,
            nint wParam,
            nint lParam,
            ref bool handled)
        {
            if (message == HotkeyMessage)
            {
                _pressed?.Invoke(wParam.ToInt32());
            }

            return 0;
        }

        private nint GetWindowHandle()
        {
            return _window?.TryGetPlatformHandle() is
            {
                HandleDescriptor: "HWND",
                Handle: var handle
            }
                ? handle
                : 0;
        }
    }

    [DllImport(
        "user32.dll",
        SetLastError = true,
        ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(
        nint window,
        int id,
        uint modifiers,
        uint virtualKey);

    [DllImport(
        "user32.dll",
        SetLastError = true,
        ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(
        nint window,
        int id);
}
