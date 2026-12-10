using Avalonia.Controls;
using Remote.UI.Models.Settings;
using Remote.UI.Platform;

namespace Remote.UI.Tests;

internal sealed class FakeHotkeyRegistrar : IHotkeyRegistrar
{
    private readonly Dictionary<int, string> _registered = [];
    private readonly HashSet<int> _unregistered = [];
    private Action<int>? _pressed;

    public string? RejectedShortcut { get; set; }

    public int? RejectedUnregisterId { get; set; }

    public HashSet<int> RejectedUnregisterIds { get; } = [];

    public int? RegistrationThreadId { get; private set; }

    public int? UnregistrationThreadId { get; private set; }

    public void Attach(Window window, Action<int> pressed)
    {
        _pressed = pressed;
    }

    public bool TryRegister(
        int id,
        LauncherShortcut shortcut,
        out int errorCode)
    {
        if (string.Equals(
                shortcut.Text,
                RejectedShortcut,
                StringComparison.Ordinal))
        {
            errorCode = 1409;
            return false;
        }

        _registered[id] = shortcut.Text;
        _unregistered.Remove(id);
        RegistrationThreadId = Environment.CurrentManagedThreadId;
        errorCode = 0;
        return true;
    }

    public bool TryUnregister(int id, out int errorCode)
    {
        if (id == RejectedUnregisterId ||
            RejectedUnregisterIds.Contains(id))
        {
            errorCode = 5;
            return false;
        }

        _registered.Remove(id);
        _unregistered.Add(id);
        UnregistrationThreadId = Environment.CurrentManagedThreadId;
        errorCode = 0;
        return true;
    }

    public bool IsRegistered(int id, string shortcut)
    {
        return _registered.TryGetValue(id, out var value) &&
            string.Equals(value, shortcut, StringComparison.Ordinal);
    }

    public bool WasUnregistered(int id)
    {
        return _unregistered.Contains(id);
    }

    public void Press(int id)
    {
        _pressed?.Invoke(id);
    }

    public void Dispose()
    {
    }
}
