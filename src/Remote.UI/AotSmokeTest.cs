using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using Remote.Core.Hosts;
using Remote.Services.Hosts;
using Remote.Services.Sessions;
using Remote.Sftp;
using Remote.Ssh.OhMyPosh;
using Remote.UI.Models.Settings;
using Remote.UI.Models.Sftp;
using Remote.UI.Platform;
using Remote.UI.Resources;
using Remote.UI.Styles;
using Remote.UI.ViewModels.Workspace;
using Remote.UI.ViewModels.Sftp;
using Remote.UI.Views.Sftp;
using Remote.UI.Views.Workspace;
using TKCode.Terminal.Core;

namespace Remote.UI;

internal static class AotSmokeTest
{
    internal static int Run()
    {
        var smokeRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "Remote.AotSmoke"));
        var directory = Path.Combine(smokeRoot, Guid.NewGuid().ToString("N"));
        var exitCode = 1;
        try
        {
            Directory.CreateDirectory(directory);
            VerifyTerminal();
            var databasePath = Path.Combine(directory, "remote.db");
            using var hosts = HostLibraryService.CreateDefault(databasePath);
            VerifyPersistenceAsync(hosts, directory).GetAwaiter().GetResult();
            Program.BuildAvaloniaApp().SetupWithoutStarting();
            VerifyWindow(hosts, databasePath);
            VerifySftp(hosts, databasePath, directory);
            exitCode = 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"AOT smoke test failed{Environment.NewLine}{exception}");
        }
        finally
        {
            try
            {
                SqliteConnection.ClearAllPools();
                if (Directory.Exists(directory))
                {
                    if (!Path.GetFullPath(directory).StartsWith(smokeRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException("The smoke directory is outside its temporary root.");
                    }

                    Directory.Delete(directory, recursive: true);
                }
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine($"AOT smoke cleanup failed{Environment.NewLine}{exception}");
                exitCode = 1;
            }
        }

        if (exitCode == 0)
        {
            Console.WriteLine("AOT smoke test passed");
        }

        return exitCode;
    }

    private static void VerifyTerminal()
    {
        Check(!string.IsNullOrWhiteSpace(GhosttyRuntime.Version), "The Ghostty runtime version is unavailable.");
        using var terminal = TerminalCore.Create(new TerminalCoreOptions(new TerminalSize(80, 24, 8, 16)));
        terminal.Write("AOT"u8);
        var (column, row) = terminal.Cursor;
        Check(column == 3 && row == 0 && terminal.CaptureFrame(force: true) is not null,
            "The native terminal did not parse and capture its input.");
    }

    private static async Task VerifyPersistenceAsync(HostLibraryService hosts, string directory)
    {
        var ssh = await hosts.CreateAsync(new HostProfile
        {
            Name = "AOT SSH",
            Address = "127.0.0.1",
            Username = "smoke",
            Protocol = ConnectionProtocol.Ssh,
            Tags = ["aot"],
            SshOptions = new SshOptions { DefaultEntry = SshDefaultEntry.Sftp, SftpStartupPath = "/tmp" }
        });
        var rdp = await hosts.CreateAsync(new HostProfile
        {
            Name = "AOT RDP",
            Address = "127.0.0.1",
            Username = "smoke",
            Protocol = ConnectionProtocol.Rdp,
            RdpOptions = new RdpOptions { Domain = "AOT", DesktopWidth = 1280, DesktopHeight = 720 }
        });
        var restoredSsh = await hosts.GetAsync(ssh.Id);
        var restoredRdp = await hosts.GetAsync(rdp.Id);
        Check(restoredSsh is not null && restoredSsh.SshOptions == ssh.SshOptions && restoredSsh.Tags.SequenceEqual(ssh.Tags),
            "SSH host options and tags did not round trip.");
        Check(restoredRdp?.RdpOptions == rdp.RdpOptions, "RDP host options did not round trip.");

        var appearance = new AppearanceSettingsStore(Path.Combine(directory, "appearance.json"));
        var preferences = AppearancePreferences.Default(AppearanceTheme.Dark) with
        {
            Transparency = 70,
            UiLanguage = AppearancePreferences.EnglishLanguage
        };
        await appearance.SaveAsync(preferences);
        Check(appearance.Load(AppearanceTheme.Light) == preferences, "Appearance settings did not round trip.");
        var closeBehavior = new CloseBehaviorStore(Path.Combine(directory, "close-behavior.json"));
        closeBehavior.Save(true);
        Check(closeBehavior.Load() == true, "Close behavior did not round trip.");
        var themes = OhMyPoshThemeStore.CreateDefault(Path.Combine(directory, "themes"));
        Check(themes.TryLoad("simple") is not null && themes.TryLoad("powerline") is not null,
            "The embedded terminal themes did not load.");
    }

    private static void VerifyWindow(HostLibraryService hosts, string databasePath)
    {
        Palette.Apply(dark: false);
        using var connections = SshConnectionFactory.CreateDefault(databasePath);
        var workspace = new WorkspaceViewModel(hosts, connections);
        WorkspaceWindow? window = null;
        try
        {
            var initialization = workspace.HostLibrary.InitializeAsync();
            window = new WorkspaceWindow(workspace) { Width = 900, Height = 600 };
            var content = window.FindControl<Grid>("WorkspaceContent")
                ?? throw new InvalidOperationException("The workspace content resource is missing.");
            window.Show();
            PumpUntil(() => initialization.IsCompleted && content.Bounds.Width > 0 && content.Bounds.Height > 0,
                "The workspace did not initialize and lay out within ten seconds.");
            initialization.GetAwaiter().GetResult();
            Check(!workspace.HostLibrary.HasError && workspace.HostLibrary.Hosts.Count == 2,
                "The workspace host library did not load both persisted hosts.");
            Check(window.Title == Strings.Get("AppTitle"), "The localized window title did not bind.");
        }
        finally
        {
            window?.CloseForApplicationExit();
            var disposal = workspace.DisposeAsync().AsTask();
            PumpUntil(() => disposal.IsCompleted && window?.IsVisible != true,
                "The workspace did not close and dispose within ten seconds.");
            disposal.GetAwaiter().GetResult();
        }
    }

    private static void VerifySftp(HostLibraryService hosts, string databasePath, string directory)
    {
        Console.WriteLine("Verifying SFTP Material Symbols and directory rendering");
        foreach (var symbol in Enum.GetValues<SftpFileSymbol>())
        {
            var geometry = SftpFileSymbols.GetGeometry(symbol);
            Check(geometry.Bounds.Width > 0 && geometry.Bounds.Height > 0, $"The {symbol} file geometry is empty.");
            var icon = SftpFileSymbols.CreateIcon(symbol);
            icon.Measure(new Size(16, 16));
            icon.Arrange(new Rect(0, 0, 16, 16));
            var paths = icon.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>().ToArray();
            Check(paths.Length == 2 && paths.All(path => path.Data is not null),
                $"The {symbol} file icon did not load both geometry layers.");
        }

        var localDirectory = Path.Combine(directory, "sftp");
        var childDirectory = Path.Combine(localDirectory, "folder");
        Directory.CreateDirectory(childDirectory);
        foreach (var name in new[] { "settings.json", "config.yaml", "README.md", "release.tar.gz", "Program.cs", "photo.png", "server.bin" })
        {
            File.WriteAllText(Path.Combine(localDirectory, name), "AOT SFTP fixture");
        }
        File.WriteAllText(Path.Combine(childDirectory, "child.json"), "{}");
        File.WriteAllText(Path.Combine(childDirectory, "child.md"), "AOT child directory");

        using var connections = SshConnectionFactory.CreateDefault(databasePath);
        var browser = new SftpBrowserViewModel(hosts, new LocalFileSystem(), connections, localDirectory);
        var view = new SftpBrowserView { DataContext = browser };
        var window = new Window { Width = 900, Height = 600, Content = view };
        try
        {
            var initialization = browser.InitializeAsync();
            window.Show();
            PumpUntil(() => initialization.IsCompleted && view.Bounds.Width > 0 && view.Bounds.Height > 0,
                "The SFTP view did not initialize and lay out within ten seconds.");
            initialization.GetAwaiter().GetResult();
            var pane = browser.Panes[0];
            Check(pane.IsReady && pane.VisibleFiles.Count == 8, "The SFTP fixture directory did not load all file types.");
            DrawSftpFileList(window, view, pane);

            var navigation = pane.NavigateAsync(childDirectory);
            PumpUntil(() => navigation.IsCompleted && pane.IsReady && pane.VisibleFiles.Count == 2,
                "The SFTP child directory did not load within ten seconds.");
            navigation.GetAwaiter().GetResult();
            Check(pane.CurrentPath == childDirectory, "The SFTP pane did not navigate into the fixture folder.");
            DrawSftpFileList(window, view, pane);
            Console.WriteLine("SFTP smoke test passed (8 symbols, file list rendering and child directory navigation)");
        }
        finally
        {
            window.Close();
            view.DataContext = null;
            var disposal = browser.DisposeAsync().AsTask();
            PumpUntil(() => disposal.IsCompleted && !window.IsVisible, "The SFTP view did not close and dispose within ten seconds.");
            disposal.GetAwaiter().GetResult();
        }
    }

    private static void DrawSftpFileList(Window window, SftpBrowserView view, SftpPaneViewModel pane)
    {
        bool HasRenderedFileCells() =>
            view.GetVisualDescendants().OfType<SftpPaneView>().Any(control => control.IsEffectivelyVisible) &&
            view.GetVisualDescendants().OfType<TextBlock>().Count(text =>
                text.IsEffectivelyVisible && pane.VisibleFiles.Any(file => file.Name == text.Text)) >= pane.VisibleFiles.Count &&
            view.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>().Count(path =>
                path.IsEffectivelyVisible && path.Classes.Contains("file-type-primary") && path.Data is not null) >= pane.VisibleFiles.Count;

        PumpUntil(HasRenderedFileCells, "The SFTP table did not create its real file-name cells and Material Symbols within ten seconds.");
        using var bitmap = new RenderTargetBitmap(new PixelSize(900, 600), new Vector(96, 96));
        bitmap.Render(window);
        Check(HasRenderedFileCells(), "The SFTP file-name cells disappeared during native rendering.");
    }

    private static void PumpUntil(Func<bool> completed, string timeoutMessage)
    {
        if (completed())
        {
            return;
        }

        var elapsed = Stopwatch.StartNew();
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(50) };
        timer.Tick += (_, _) =>
        {
            if (completed() || elapsed.Elapsed >= TimeSpan.FromSeconds(10))
            {
                frame.Continue = false;
            }
        };
        timer.Start();
        try
        {
            Dispatcher.UIThread.PushFrame(frame);
        }
        finally
        {
            timer.Stop();
        }

        Check(completed(), timeoutMessage);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
