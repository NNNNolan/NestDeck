using System.Security;
using Microsoft.Win32;

namespace NestDeck.Platform;

public enum LaunchAtLoginState
{
    NotRegistered,
    Enabled,
    DisabledBySystem,
    Unavailable
}

public sealed record LaunchAtLoginStatus(
    LaunchAtLoginState State,
    string? Detail = null);

public interface ILaunchAtLoginService
{
    LaunchAtLoginStatus Read();

    LaunchAtLoginStatus SetEnabled(bool enabled);
}

internal enum StartupApprovalState
{
    NotSet,
    Enabled,
    Disabled,
    Unknown
}

internal readonly record struct StartupEntry(
    bool Exists,
    StartupApprovalState Approval,
    string? Command);

internal interface IStartupEntryStore
{
    StartupEntry Read();

    void Write(string command);

    void Delete();
}

public sealed class LaunchAtLoginService : ILaunchAtLoginService
{
    internal const string HiddenStartupArgument = "--start-hidden";
    private readonly IStartupEntryStore _store;
    private readonly string _executablePath;
    private readonly Func<string, string> _formatCommand;
    private readonly string _expectedCommand;

    internal LaunchAtLoginService(
        IStartupEntryStore store,
        string executablePath,
        Func<string, string> formatCommand)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _executablePath = Path.GetFullPath(executablePath);
        _formatCommand = formatCommand
            ?? throw new ArgumentNullException(nameof(formatCommand));
        _expectedCommand = _formatCommand(_executablePath);
    }

    public static ILaunchAtLoginService CreateDefault()
    {
        var executablePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            return new UnavailableLaunchAtLoginService(
                "The application executable could not be resolved.");
        }

        if (OperatingSystem.IsWindows())
        {
            return new LaunchAtLoginService(
                new WindowsStartupEntryStore(),
                Path.GetFullPath(executablePath),
                FormatWindowsCommand);
        }

        if (OperatingSystem.IsLinux())
        {
            return new LaunchAtLoginService(
                new LinuxStartupEntryStore(GetDefaultLinuxDesktopPath()),
                Path.GetFullPath(executablePath),
                FormatDesktopExec);
        }

        return new UnavailableLaunchAtLoginService(
            "Automatic startup is not supported on this platform.");
    }

    public LaunchAtLoginStatus Read()
    {
        try
        {
            var entry = _store.Read();
            if (!entry.Exists)
            {
                return new LaunchAtLoginStatus(
                    LaunchAtLoginState.NotRegistered);
            }

            if (entry.Approval == StartupApprovalState.Disabled)
            {
                return new LaunchAtLoginStatus(
                    LaunchAtLoginState.DisabledBySystem);
            }

            if (entry.Approval != StartupApprovalState.Enabled)
            {
                return new LaunchAtLoginStatus(
                    LaunchAtLoginState.Unavailable,
                    "The system startup approval state is unknown.");
            }

            if (string.IsNullOrWhiteSpace(entry.Command))
            {
                return new LaunchAtLoginStatus(
                    LaunchAtLoginState.Unavailable,
                    "The startup entry does not contain a command.");
            }

            var comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            var command = entry.Command.Trim();
            if (!string.Equals(command, _expectedCommand, comparison))
            {
                if (!MatchesPreviousCommand(command, comparison))
                {
                    return new LaunchAtLoginStatus(LaunchAtLoginState.NotRegistered);
                }

                // Upgrade only an enabled entry for this executable. Disabled entries returned above.
                _store.Write(_expectedCommand);
                var upgraded = _store.Read();
                if (!upgraded.Exists || !string.Equals(upgraded.Command?.Trim(), _expectedCommand, comparison))
                {
                    return new LaunchAtLoginStatus(LaunchAtLoginState.Unavailable,
                        "The upgraded startup entry could not be read after it was written.");
                }

                return upgraded.Approval switch
                {
                    StartupApprovalState.Disabled => new(LaunchAtLoginState.DisabledBySystem),
                    StartupApprovalState.Enabled => new(LaunchAtLoginState.Enabled),
                    _ => new(LaunchAtLoginState.Unavailable,
                        "The system startup approval state is unknown.")
                };
            }

            return new LaunchAtLoginStatus(LaunchAtLoginState.Enabled);
        }
        catch (Exception exception) when (IsPlatformFailure(exception))
        {
            return Unavailable(exception);
        }
    }

    private bool MatchesPreviousCommand(string command, StringComparison comparison)
    {
        const string suffix = " " + HiddenStartupArgument;
        if (!command.EndsWith(suffix, StringComparison.Ordinal))
        {
            command += suffix;
        }

        if (string.Equals(command, _expectedCommand, comparison))
        {
            return true;
        }

        var name = Path.GetFileName(_executablePath);
        if (name is not ("NestDeck-win-x64.exe" or "NestDeck-win-arm64.exe" or
            "NestDeck-linux-x64" or "NestDeck-linux-arm64"))
        {
            return false;
        }

        var directory = Path.GetDirectoryName(_executablePath)!;
        var previousName = "Remote" + name["NestDeck".Length..];
        var previousPath = Path.Combine(directory, previousName);
        if (string.Equals(command, _formatCommand(previousPath), comparison))
        {
            return true;
        }

        // Only the Linux system packages changed the installation directory.
        return name.StartsWith("NestDeck-linux-", StringComparison.Ordinal) &&
            directory == Path.GetFullPath("/opt/nestdeck") &&
            string.Equals(command, _formatCommand("/opt/remote/" + previousName), comparison);
    }

    public LaunchAtLoginStatus SetEnabled(bool enabled)
    {
        try
        {
            if (!enabled)
            {
                _store.Delete();
                var disabled = Read();
                return disabled.State == LaunchAtLoginState.NotRegistered
                    ? disabled
                    : new LaunchAtLoginStatus(
                        LaunchAtLoginState.Unavailable,
                        "The startup entry remained after it was removed.");
            }

            if (string.IsNullOrWhiteSpace(_executablePath))
            {
                return new LaunchAtLoginStatus(
                    LaunchAtLoginState.Unavailable,
                    "The application executable could not be resolved.");
            }

            _store.Write(_expectedCommand);
            var result = Read();
            return result.State == LaunchAtLoginState.NotRegistered
                ? new LaunchAtLoginStatus(
                    LaunchAtLoginState.Unavailable,
                    "The startup entry could not be read after it was written.")
                : result;
        }
        catch (Exception exception) when (IsPlatformFailure(exception))
        {
            var actual = Read();
            return new LaunchAtLoginStatus(
                actual.State,
                exception.Message);
        }
    }

    internal static string FormatWindowsCommand(string executablePath)
    {
        var fullPath = Path.GetFullPath(executablePath);
        if (fullPath.Contains('"') ||
            fullPath.Contains('\r') ||
            fullPath.Contains('\n') ||
            fullPath.Contains('\0'))
        {
            throw new InvalidDataException(
                "The application path cannot be used in the startup entry.");
        }

        return $"\"{fullPath}\" {HiddenStartupArgument}";
    }

    internal static string FormatDesktopExec(string executablePath)
    {
        var fullPath = Path.GetFullPath(executablePath);
        if (fullPath.Contains('\r') ||
            fullPath.Contains('\n') ||
            fullPath.Contains('\0'))
        {
            throw new InvalidDataException(
                "The application path cannot be used in the startup entry.");
        }

        var escaped = fullPath
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("`", "\\`", StringComparison.Ordinal)
            .Replace("$", "\\$", StringComparison.Ordinal)
            .Replace("%", "%%", StringComparison.Ordinal);
        // Desktop Entry string escapes are decoded before Exec argument quoting.
        var encoded = escaped
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\t", "\\t", StringComparison.Ordinal);
        return $"\"{encoded}\" {HiddenStartupArgument}";
    }

    private static bool IsPlatformFailure(Exception exception)
    {
        return exception is IOException or UnauthorizedAccessException or
            SecurityException or InvalidDataException or ArgumentException or
            NotSupportedException;
    }

    private static LaunchAtLoginStatus Unavailable(Exception exception)
    {
        return new LaunchAtLoginStatus(
            LaunchAtLoginState.Unavailable,
            exception.Message);
    }

    private static string GetDefaultLinuxDesktopPath()
    {
        var configHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (string.IsNullOrWhiteSpace(configHome))
        {
            configHome = Path.Combine(
                Environment.GetFolderPath(
                    Environment.SpecialFolder.UserProfile),
                ".config");
        }

        return Path.Combine(configHome, "autostart", "Remote.desktop");
    }

    private sealed class UnavailableLaunchAtLoginService(string detail)
        : ILaunchAtLoginService
    {
        public LaunchAtLoginStatus Read()
        {
            return new LaunchAtLoginStatus(
                LaunchAtLoginState.Unavailable,
                detail);
        }

        public LaunchAtLoginStatus SetEnabled(bool enabled)
        {
            return Read();
        }
    }
}

internal sealed class WindowsStartupEntryStore : IStartupEntryStore
{
    private const string RunKeyPath =
        @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ApprovedKeyPath =
        @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string ValueName = "Remote";

    public StartupEntry Read()
    {
        using var runKey = Registry.CurrentUser.OpenSubKey(
            RunKeyPath,
            writable: false);
        var command = runKey?.GetValue(ValueName) as string;
        if (command is null)
        {
            return new StartupEntry(
                false,
                StartupApprovalState.NotSet,
                null);
        }

        using var approvedKey = Registry.CurrentUser.OpenSubKey(
            ApprovedKeyPath,
            writable: false);
        var approved = approvedKey?.GetValue(ValueName);
        var approval = approved switch
        {
            null => StartupApprovalState.Enabled,
            byte[] { Length: >= 12 } data when data[0] == 0x02 =>
                StartupApprovalState.Enabled,
            byte[] { Length: >= 12 } data when data[0] == 0x03 =>
                StartupApprovalState.Disabled,
            _ => StartupApprovalState.Unknown
        };
        return new StartupEntry(true, approval, command);
    }

    public void Write(string command)
    {
        using var runKey = Registry.CurrentUser.CreateSubKey(
            RunKeyPath,
            writable: true)
            ?? throw new UnauthorizedAccessException(
                "The current user startup registry key is unavailable.");
        runKey.SetValue(
            ValueName,
            command,
            RegistryValueKind.String);
    }

    public void Delete()
    {
        using var runKey = Registry.CurrentUser.OpenSubKey(
            RunKeyPath,
            writable: true);
        runKey?.DeleteValue(ValueName, throwOnMissingValue: false);
    }
}

internal sealed class LinuxStartupEntryStore(string filePath)
    : IStartupEntryStore
{
    public StartupEntry Read()
    {
        if (!File.Exists(filePath))
        {
            return new StartupEntry(
                false,
                StartupApprovalState.NotSet,
                null);
        }

        string? command = null;
        var disabled = false;
        var inDesktopEntry = false;
        foreach (var line in File.ReadLines(filePath))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith('['))
            {
                inDesktopEntry = string.Equals(
                    trimmed,
                    "[Desktop Entry]",
                    StringComparison.Ordinal);
                continue;
            }

            if (!inDesktopEntry ||
                trimmed.StartsWith('#') ||
                !trimmed.Contains('='))
            {
                continue;
            }

            var separator = trimmed.IndexOf('=');
            var key = trimmed[..separator].Trim();
            var value = trimmed[(separator + 1)..].Trim();
            switch (key)
            {
                case "Exec":
                    command = value;
                    break;
                case "Hidden":
                    disabled |= ParseBoolean(key, value);
                    break;
                case "X-GNOME-Autostart-enabled":
                    disabled |= !ParseBoolean(key, value);
                    break;
            }
        }

        return new StartupEntry(
            true,
            disabled
                ? StartupApprovalState.Disabled
                : StartupApprovalState.Enabled,
            command);
    }

    public void Write(string command)
    {
        var directory = Path.GetDirectoryName(filePath)
            ?? throw new InvalidDataException(
                "The startup entry path has no directory.");
        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Combine(
            directory,
            $".{Path.GetFileName(filePath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(
                temporaryPath,
                $"""
                [Desktop Entry]
                Type=Application
                Name=NestDeck
                Exec={command}
                Terminal=false
                Hidden=false
                X-GNOME-Autostart-enabled=true

                """);
            File.Move(temporaryPath, filePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    public void Delete()
    {
        File.Delete(filePath);
    }

    private static bool ParseBoolean(string key, string value)
    {
        return value.ToLowerInvariant() switch
        {
            "true" => true,
            "false" => false,
            _ => throw new InvalidDataException(
                $"Startup entry value '{key}' must be true or false.")
        };
    }
}
