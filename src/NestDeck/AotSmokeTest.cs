using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using NestDeck.Core.Hosts;
using NestDeck.Mcp;
using NestDeck.Services.Hosts;
using NestDeck.Services.Sessions;
using NestDeck.Sftp;
using NestDeck.Ssh.OhMyPosh;
using NestDeck.Models.Settings;
using NestDeck.Models.Sftp;
using NestDeck.Platform;
using NestDeck.Resources;
using NestDeck.Styles;
using NestDeck.ViewModels.Workspace;
using NestDeck.ViewModels.Sftp;
using NestDeck.Views.Hosts;
using NestDeck.Views.Sftp;
using NestDeck.Views.Workspace;
using TKCode.Terminal.Core;

namespace NestDeck;

internal static class AotSmokeTest
{
    internal static int Run()
    {
        var smokeRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "NestDeck.AotSmoke"));
        var directory = Path.Combine(smokeRoot, Guid.NewGuid().ToString("N"));
        var exitCode = 1;
        try
        {
            Directory.CreateDirectory(directory);
            VerifyTerminal();
            VerifyLocalTerminalAsync().GetAwaiter().GetResult();
            var databasePath = Path.Combine(directory, "remote.db");
            using var hosts = HostLibraryService.CreateDefault(databasePath);
            VerifyPersistenceAsync(hosts, directory).GetAwaiter().GetResult();
            VerifyMcpAsync(databasePath).GetAwaiter().GetResult();
            Program.BuildAvaloniaApp().SetupWithoutStarting();
            VerifyWindow(hosts, databasePath, directory);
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

    private static async Task VerifyLocalTerminalAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var shell = OperatingSystem.IsWindows() ? "CMD" : "sh";
        await using var terminal = await LocalTerminalSession.StartAsync(shell, timeout.Token);
        await terminal.ResizeAsync(96, 30, timeout.Token);
        // The exact marker appears only in command output, never in the echoed input.
        var command = OperatingSystem.IsWindows() ? "echo Nest^DeckOK\rexit\r" : "echo Nest'DeckOK'\rexit\r";
        await terminal.WriteAsync(Encoding.UTF8.GetBytes(command), timeout.Token);
        var output = new StringBuilder();
        var buffer = new byte[2048];
        while (output.Length < 65536)
        {
            var count = await terminal.ReadAsync(buffer, timeout.Token);
            if (count == 0)
            {
                break;
            }

            output.Append(Encoding.UTF8.GetString(buffer, 0, count));
        }

        Check(output.ToString().Contains("NestDeckOK", StringComparison.Ordinal), "Local terminal did not execute input.");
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
            SshOptions = new SshOptions
            {
                DefaultEntry = SshDefaultEntry.Sftp,
                SftpStartupPath = "/tmp",
                Proxy = new SshProxyOptions(SshProxyKind.Socks5, "127.0.0.1", 1080),
                Tunnels = [new(SshTunnelKind.Local, "127.0.0.1", 8080, "localhost", 80, Name: "App")]
            }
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
        Check(restoredSsh is not null && restoredSsh.Tags.SequenceEqual(ssh.Tags) &&
            restoredSsh.SshOptions.Tunnels.SequenceEqual(ssh.SshOptions.Tunnels) &&
            restoredSsh.SshOptions == ssh.SshOptions with { Tunnels = restoredSsh.SshOptions.Tunnels },
            "SSH host options and tags did not round trip.");
        Check(restoredRdp?.RdpOptions == rdp.RdpOptions, "RDP host options did not round trip.");

        var appearance = new AppearanceSettingsStore(Path.Combine(directory, "appearance.json"));
        var preferences = AppearancePreferences.Default(AppearanceTheme.Dark) with
        {
            DensityIndex = 1,
            UiLanguage = AppearancePreferences.EnglishLanguage
        };
        await appearance.SaveAsync(preferences);
        Check(appearance.Load(AppearanceTheme.Light) == preferences, "Appearance settings did not round trip.");
        var themes = OhMyPoshThemeStore.CreateDefault(Path.Combine(directory, "themes"));
        Check(themes.TryLoad("simple") is not null && themes.TryLoad("powerline") is not null,
            "The embedded terminal themes did not load.");
    }

    private static async Task VerifyMcpAsync(string databasePath)
    {
        await using var server = new McpHttpServer(new McpTools(databasePath, _ => Task.FromResult(Array.Empty<McpTab>())));
        await server.ToggleAsync(0);
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        http.DefaultRequestHeaders.Accept.ParseAdd("application/json, text/event-stream");
        var hello = await SendAsync("""
            {"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"smoke","version":"1"}}}
            """);
        Check(hello.GetProperty("serverInfo").GetProperty("name").GetString() == "NestDeck", "Unexpected MCP server.");
        http.DefaultRequestHeaders.Add("MCP-Protocol-Version", "2025-11-25");
        var result = await SendAsync("""
            {"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"list_hosts","arguments":{}}}
            """);
        Check(result.GetProperty("structuredContent").GetProperty("total").GetInt32() == 2, "MCP host inventory failed.");

        async Task<JsonElement> SendAsync(string request)
        {
            using var body = new StringContent(request, Encoding.UTF8, "application/json");
            using var response = await http.PostAsync(server.Endpoint, body, timeout.Token);
            response.EnsureSuccessStatusCode();
            var text = await response.Content.ReadAsStringAsync(timeout.Token);
            var data = text.Split('\n').FirstOrDefault(line => line.StartsWith("data:", StringComparison.Ordinal));
            return JsonElement.Parse(data is null ? text : data[5..]).GetProperty("result");
        }
    }

    private static void VerifyWindow(HostLibraryService hosts, string databasePath, string directory)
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
            VerifyQuickLauncher(window, workspace);
            VerifyPrivateKeyPicker(window, workspace, hosts, directory);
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

    private static void VerifyQuickLauncher(WorkspaceWindow window, WorkspaceViewModel workspace)
    {
        workspace.QuickLauncher.Query = "previous search";
        window.ShowQuickLauncher();
        var launcher = window.LauncherWindow
            ?? throw new InvalidOperationException("The quick launcher did not open.");
        try
        {
            var search = launcher.FindControl<TKCode.Arc.SearchField>("HostSearch")
                ?? throw new InvalidOperationException("The quick launcher search resource is missing.");
            bool HasFocusedEmptySearch()
            {
                var focused = launcher.FocusManager?.GetFocusedElement() as Visual;
                return workspace.QuickLauncher.Query.Length == 0 && search.Text == string.Empty &&
                    focused is not null && (ReferenceEquals(focused, search) ||
                        search.GetVisualDescendants().Any(control => ReferenceEquals(control, focused)));
            }

            PumpUntil(() => workspace.QuickLauncher.IsLoaded && HasFocusedEmptySearch(),
                "Opening the quick launcher did not clear and focus search within ten seconds.");
            Check(!workspace.QuickLauncher.HasError && workspace.QuickLauncher.Results.Count == 2,
                "The quick launcher did not load both persisted hosts.");
            workspace.QuickLauncher.Query = "missing";
            PumpUntil(() => search.Text == "missing", "The quick launcher query did not bind within ten seconds.");
            window.ShowQuickLauncher();
            Check(ReferenceEquals(window.LauncherWindow, launcher), "The repeated launcher entry opened another window.");
            PumpUntil(HasFocusedEmptySearch, "The repeated launcher entry did not clear and focus search within ten seconds.");
            using var bitmap = new RenderTargetBitmap(new PixelSize(600, 430), new Vector(96, 96));
            bitmap.Render(launcher);
            Console.WriteLine("Quick launcher smoke test passed (query reset, focus and rendering)");
        }
        finally
        {
            launcher.Close();
            PumpUntil(() => !launcher.IsVisible && window.LauncherWindow is null,
                "The quick launcher did not close within ten seconds.");
        }
    }

    private static void VerifyPrivateKeyPicker(
        WorkspaceWindow window, WorkspaceViewModel workspace, HostLibraryService hosts, string directory)
    {
        workspace.HostLibrary.NewHostCommand.Execute(null);
        var editor = workspace.HostLibrary.Editor
            ?? throw new InvalidOperationException("The SSH host editor did not open.");
        editor.Name = "AOT private key";
        editor.Address = "127.0.0.1";
        editor.Username = "smoke";
        editor.SshAuthenticationMethod = SshAuthenticationMethod.PrivateKey;
        PumpUntil(() => window.GetVisualDescendants().OfType<TKCode.Arc.Button>().Any(button =>
                button.Name == "ChoosePrivateKeyFileButton" && button.IsEffectivelyVisible),
            "The private-key file picker did not render within ten seconds.");
        var input = window.GetVisualDescendants().OfType<TKCode.Arc.Input>()
            .Single(control => control.Name == "PrivateKeyFileInput");
        var button = window.GetVisualDescendants().OfType<TKCode.Arc.Button>()
            .Single(control => control.Name == "ChoosePrivateKeyFileButton");
        var view = window.GetVisualDescendants().OfType<HostLibraryView>().Single();
        Check(input.IsReadOnly && button.IsEnabled, "The private-key path must be read-only with an enabled file-picker button.");
        var selectedPath = Path.Combine(directory, "private-key");
        File.WriteAllText(selectedPath, string.Empty);
        try
        {
            view.ChoosePrivateKeyFile = _ => Task.FromResult<string?>(selectedPath);
            button.RaiseEvent(new RoutedEventArgs(TKCode.Arc.Button.ClickEvent));
            PumpUntil(() => input.Text == selectedPath && !editor.IsChoosingPrivateKeyFile,
                "The selected private-key path did not bind within ten seconds.");
            Check(editor.PrivateKeyReference == selectedPath && editor.PrivateKeyReferenceError is null,
                "The private-key picker did not apply the selected local path.");
            view.ChoosePrivateKeyFile = _ => Task.FromResult<string?>(null);
            var cancellation = view.PickPrivateKeyFileAsync(button);
            PumpUntil(() => cancellation.IsCompleted, "Cancelling the private-key picker did not finish within ten seconds.");
            cancellation.GetAwaiter().GetResult();
            Check(editor.PrivateKeyReference == selectedPath && input.Text == selectedPath && editor.PrivateKeyReferenceError is null,
                "Cancelling the private-key picker changed the selected path.");
            using var bitmap = new RenderTargetBitmap(new PixelSize(900, 600), new Vector(96, 96));
            bitmap.Render(window);
            var saving = editor.SaveCommand.ExecuteAsync(null);
            PumpUntil(() => saving.IsCompleted, "The private-key host did not save within ten seconds.");
            saving.GetAwaiter().GetResult();
            var listing = hosts.ListAsync();
            PumpUntil(() => listing.IsCompleted, "The saved private-key host did not load within ten seconds.");
            var saved = listing.GetAwaiter().GetResult().Single(host => host.Name == "AOT private key");
            Check(!editor.IsOpen && saved.PrivateKeyReference == selectedPath &&
                saved.SshOptions.AuthenticationMethod == SshAuthenticationMethod.PrivateKey,
                "The selected private-key path and authentication method did not persist.");
            Console.WriteLine("Private-key picker smoke test passed (read-only input, selection, cancellation, rendering and save)");
        }
        finally
        {
            view.ChoosePrivateKeyFile = null;
            editor.CancelCommand.Execute(null);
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
