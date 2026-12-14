using System.Diagnostics;
using Remote.UI.Models.Sftp;
using Remote.UI.Resources;

namespace Remote.UI.Platform;

internal sealed class SftpEditor(string settingsPath)
{
    internal static SftpEditor Default { get; } =
        new(Path.Combine(ApplicationDataPaths.Resolve().DataDirectory, "sftp-editor.txt"));

    internal string? EditorPath => File.Exists(settingsPath) ? File.ReadAllText(settingsPath) : null;

    internal void SetPath(string? path)
    {
        if (path is null)
        {
            if (File.Exists(settingsPath))
            {
                File.Delete(settingsPath);
            }
            return;
        }

        Validate(path);
        Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
        File.WriteAllText(settingsPath, path);
    }

    internal ProcessStartInfo StartInfo(string path, bool systemDefault = false, string? application = null)
    {
        var start = new ProcessStartInfo
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(path))!
        };
        start.Environment.Remove("ELECTRON_RUN_AS_NODE");
        start.Environment.Remove("VSCODE_DEV");
        start.Environment["ELECTRON_NO_ATTACH_CONSOLE"] = "1";
        var editor = systemDefault ? null : application ?? EditorPath;
        if (editor is not null)
        {
            Validate(editor);
            if (OperatingSystem.IsMacOS() && Directory.Exists(editor))
            {
                start.FileName = "/usr/bin/open";
                start.ArgumentList.Add("-a");
                start.ArgumentList.Add(editor);
            }
            else
            {
                start.FileName = editor;
            }
        }
        else if (OperatingSystem.IsMacOS())
        {
            start.FileName = "/usr/bin/open";
        }
        else
        {
            if (OperatingSystem.IsWindows())
            {
                return new ProcessStartInfo
                {
                    FileName = path,
                    UseShellExecute = true,
                    WorkingDirectory = start.WorkingDirectory,
                };
            }
            start.FileName = "xdg-open";
        }
        start.ArgumentList.Add(path);
        return start;
    }

    internal void Open(string path, string? application)
    {
        var start = StartInfo(path, application: application);
        using var editor = Process.Start(start);
        if (editor is null && !start.UseShellExecute)
        {
            throw new IOException(Strings.Get("SftpEditFailed"));
        }
    }

    internal void OpenSystem(string path)
    {
        using var editor = Process.Start(StartInfo(path, systemDefault: true));
    }

    private static void Validate(string path)
    {
        if (!Path.IsPathFullyQualified(path) ||
            !(File.Exists(path) || OperatingSystem.IsMacOS() && path.EndsWith(".app", StringComparison.OrdinalIgnoreCase) &&
                Directory.Exists(path)) ||
            OperatingSystem.IsWindows() && !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException($"{SftpText.ChooseEditor}\n{path}");
        }
    }
}
