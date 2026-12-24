namespace NestDeck.Platform;

internal sealed record LocalShell(string Name, string Executable, params string[] Arguments)
{
    // A profile stores a shell name. Only executables discovered on this machine can be launched.
    public static IReadOnlyList<LocalShell> Installed()
    {
        if (OperatingSystem.IsWindows())
        {
            var programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var system = Environment.SystemDirectory;
            LocalShell[] candidates =
            [
                new("PowerShell 7", Path.Combine(programs, "PowerShell", "7", "pwsh.exe"), "-NoLogo"),
                new("Windows PowerShell", Path.Combine(system, "WindowsPowerShell", "v1.0", "powershell.exe"), "-NoLogo"),
                new("CMD", Path.Combine(system, "cmd.exe"), "/d"),
                new("WSL", Path.Combine(system, "wsl.exe")),
                new("Git Bash", Path.Combine(programs, "Git", "bin", "bash.exe"), "--login", "-i")
            ];
            return candidates.Where(shell => Path.IsPathFullyQualified(shell.Executable) && File.Exists(shell.Executable))
                .ToArray();
        }

        string[] names = ["bash", "zsh", "fish", "pwsh", "sh"];
        string[] directories = ["/bin", "/usr/bin", "/usr/local/bin", "/opt/homebrew/bin"];
        var loginShell = Path.GetFileName(Environment.GetEnvironmentVariable("SHELL"))
            ?? (OperatingSystem.IsMacOS() ? "zsh" : "bash");
        var installed = new List<LocalShell>();
        foreach (var name in names.OrderByDescending(name => name == loginShell))
        {
            foreach (var directory in directories)
            {
                var path = Path.Combine(directory, name);
                if (File.Exists(path) && (File.GetUnixFileMode(path) &
                    (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0)
                {
                    installed.Add(new LocalShell(name, path));
                    break;
                }
            }
        }

        return installed;
    }
}
