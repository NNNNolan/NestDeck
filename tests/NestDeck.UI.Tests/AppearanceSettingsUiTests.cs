using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Connections;
using NestDeck.Core.Events;
using NestDeck.Core.Hosts;
using NestDeck.Core.Security;
using NestDeck.Data.Hosts;
using NestDeck.Services.Hosts;
using NestDeck.Ssh.OhMyPosh;
using NestDeck.Models.Settings;
using NestDeck.Platform;
using NestDeck.Resources;
using NestDeck.Styles;
using NestDeck.ViewModels.Sessions;
using NestDeck.ViewModels.Settings;
using NestDeck.ViewModels.Workspace;
using NestDeck.Views.Settings;
using NestDeck.Views.Workspace;
using TKCode.Arc;
using DesignTokens = TKCode.Arc.DesignTokens;
using MouseButton = Avalonia.Input.MouseButton;
using TKCode.Terminal.Core;

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class AppearanceSettingsUiTests
{
    private const double PrototypeWidth = 1440;
    private const double PrototypeHeight = 900;
    private const double MinimumWidth = 900;
    private const double MinimumHeight = 600;

    private string _testDirectory = null!;
    private CultureInfo _originalCulture = null!;

    [TestInitialize]
    public void Initialize()
    {
        _originalCulture = Strings.Culture;
        _testDirectory = Path.Combine(
            Path.GetTempPath(),
            "NestDeck.UI.Tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_testDirectory);
    }

    [TestCleanup]
    public void Cleanup()
    {
        Strings.UseCulture(_originalCulture);
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_testDirectory))
        {
            Directory.Delete(_testDirectory, recursive: true);
        }
    }

    [TestMethod]
    public void Load_MissingFile_ReturnsRequestedThemeAndDefaultLayout()
    {
        var store = new AppearanceSettingsStore(AppearancePath);

        var preferences = store.Load(AppearanceTheme.Dark);

        Assert.AreEqual(
            new AppearancePreferences(
                AppearancePreferences.CurrentVersion,
                AppearanceTheme.Dark),
            preferences);
    }

    [TestMethod]
    public async Task Save_RoundTripsThemeAndLanguage()
    {
        var store = new AppearanceSettingsStore(AppearancePath);
        var expected = new AppearancePreferences(
            AppearancePreferences.CurrentVersion,
            AppearanceTheme.Dark,
            AppearancePreferences.SimplifiedChineseLanguage);

        await store.SaveAsync(expected);

        Assert.AreEqual(expected, store.Load(AppearanceTheme.Light));
        var json = await File.ReadAllTextAsync(AppearancePath);
        StringAssert.Contains(json, "\"theme\": \"dark\"");
        Assert.IsFalse(json.Contains("transparency", StringComparison.OrdinalIgnoreCase));
        StringAssert.Contains(json, "\"uiLanguage\": \"zh-Hans\"");
    }

    [TestMethod]
    public void Load_LegacyFileUsesSystemLanguageAndDefaultFonts()
    {
        var store = new AppearanceSettingsStore(AppearancePath);
        File.WriteAllText(
            AppearancePath,
            """
            {
              "version": 1,
              "theme": "light",
              "transparency": null
            }
            """);

        var preferences = store.Load(AppearanceTheme.Dark);

        Assert.AreEqual(
            AppearancePreferences.SystemLanguage,
            preferences.UiLanguage);
        Assert.IsNull(preferences.UiFontFamily);
        Assert.IsNull(preferences.TerminalFontFamily);
        Assert.AreEqual(AppearancePreferences.DefaultUiFontSize, preferences.UiFontSize);
        Assert.AreEqual(AppearancePreferences.DefaultTerminalFontSize, preferences.TerminalFontSize);
        Assert.AreEqual(AppearancePreferences.DefaultLogRetentionDays, preferences.LogRetentionDays);
        Assert.AreEqual(7, preferences.LogRetentionDays);
        Assert.IsFalse(preferences.RememberWindowPosition);
        Assert.IsFalse(preferences.ShareRdpDrives);
        Assert.IsNull(preferences.RdpSharedFolders);
    }

    [TestMethod]
    public Task SharedFolders_UsesPlatformControlsAndSavedSettings()
    {
        return UiTestRunner.RunAsync(async () =>
        {
            Palette.Apply(dark: false);
            var store = new AppearanceSettingsStore(AppearancePath);
            var settings = new AppearanceSettingsViewModel(store);
            settings.BeginEdit();
            var view = new SettingsView { DataContext = settings };
            var window = new ArcWindow { Width = 900, Height = 800, Content = view };
            Palette.AttachWindow(window);
            try
            {
                window.Show();
                view.FindControl<SettingsPage>("SettingsPageHost")!.Select(view.FindControl<SettingsSection>("FilesSection")!);
                Dispatcher.UIThread.RunJobs();
                var toggle = view.FindControl<TKCode.Arc.Switch>("ShareRdpDrivesSwitch")!;
                Assert.IsTrue(toggle.IsEffectivelyVisible);
                Assert.IsFalse(toggle.IsChecked == true);
                Assert.AreEqual(OperatingSystem.IsWindows(),
                    view.FindControl<TextBlock>("WindowsDriveSharingHint")!.IsEffectivelyVisible);
                Assert.AreEqual(!OperatingSystem.IsWindows(),
                    view.FindControl<TKCode.Arc.Button>("AddSharedFolderButton")!.IsEffectivelyVisible);
                toggle.IsChecked = true;
                if (!OperatingSystem.IsWindows())
                {
                    await settings.SaveCommand.ExecuteAsync(null);
                    Assert.IsTrue(settings.HasError);
                    settings.AddSharedFolders([Path.GetTempPath(), Path.GetTempPath()]);
                }

                await settings.SaveCommand.ExecuteAsync(null);
                Assert.IsFalse(settings.HasError, settings.ErrorMessage);
                Assert.IsTrue(store.Load(AppearanceTheme.Light).ShareRdpDrives);
                Assert.IsFalse(settings.HasChanges);
                settings.ShareRdpDrives = false;
                settings.CancelCommand.Execute(null);
                Assert.IsTrue(settings.ShareRdpDrives);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [TestMethod]
    public Task SharedFolders_SelectionDeduplicatesAndRestoresOnDiscard()
    {
        return UiTestRunner.RunAsync(async () =>
        {
            var store = new AppearanceSettingsStore(AppearancePath);
            var settings = new AppearanceSettingsViewModel(store);
            settings.BeginEdit();
            var path = Path.TrimEndingDirectorySeparator(Path.GetTempPath());
            settings.AddSharedFolders([path, Path.GetTempPath()]);
            Assert.AreEqual(path, settings.RdpSharedFolders.Single());
            await settings.SaveCommand.ExecuteAsync(null);
            Assert.AreEqual(path, store.Load(AppearanceTheme.Light).RdpSharedFolders!.Single());
            settings.RemoveSharedFolder(path);
            Assert.IsTrue(settings.HasChanges);
            Assert.AreEqual(0, settings.RdpSharedFolders.Count);
            settings.CancelCommand.Execute(null);
            Assert.AreEqual(path, settings.RdpSharedFolders.Single());
            Assert.IsFalse(settings.HasChanges);
        });
    }

    [TestMethod]
    public Task Settings_SaveAndRevertLayoutAndConnectionDefaults()
    {
        return UiTestRunner.RunAsync(async () =>
        {
            var store = new AppearanceSettingsStore(AppearancePath);
            var appearance = new AppearanceSettingsViewModel(store);
            appearance.BeginEdit();
            appearance.DensityIndex = 1;
            appearance.CornerIndex = 2;
            appearance.FollowSystemTheme = true;
            appearance.DefaultProtocolIndex = 1;
            appearance.WindowPositionIndex = 1;
            appearance.InitialLocalDirectory = Path.GetTempPath();
            Assert.IsTrue(appearance.HasChanges);
            await appearance.SaveCommand.ExecuteAsync(null);
            Assert.IsFalse(appearance.HasError, appearance.ErrorMessage);
            var saved = store.Load(AppearanceTheme.Light);
            Assert.AreEqual(1, saved.DensityIndex);
            Assert.AreEqual(2, saved.CornerIndex);
            Assert.IsTrue(saved.FollowSystemTheme);
            Assert.AreEqual(1, saved.DefaultProtocolIndex);
            Assert.IsTrue(saved.RememberWindowPosition);
            appearance.WindowPositionIndex = 0;
            Assert.AreEqual(Path.GetTempPath(), saved.InitialLocalDirectory);
            appearance.DensityIndex = 0;
            appearance.CornerIndex = 0;
            appearance.InitialLocalDirectory = "relative";
            appearance.CancelCommand.Execute(null);
            Assert.AreEqual(1, appearance.DensityIndex);
            Assert.AreEqual(2, appearance.CornerIndex);
            Assert.AreEqual(1, appearance.WindowPositionIndex);
            Assert.AreEqual(Path.GetTempPath(), appearance.InitialLocalDirectory);
            Assert.IsFalse(appearance.HasChanges);
            Palette.Apply(dark: false);
        });
    }

    [TestMethod]
    public Task SettingsPage_NavigationBackgroundRendersSolid()
    {
        return UiTestRunner.RunAsync(() =>
        {
            Palette.Apply(dark: false);
            var store = new AppearanceSettingsStore(AppearancePath);
            var viewModel = new AppearanceSettingsViewModel(store);
            viewModel.BeginEdit();
            var view = new SettingsView { DataContext = viewModel };
            var window = new ArcWindow
            {
                Width = 900,
                Height = 800,
                Content = view,
            };
            Palette.AttachWindow(window);
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var page =
                    view.FindControl<SettingsPage>("SettingsPageHost")!;
                AssertSettingsNavigationIsSolid(page);
            }
            finally
            {
                window.Close();
                Palette.Apply(dark: false);
            }

            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public Task SshPromptTheme_PowerlinePreviewUsesSegmentColors()
    {
        return UiTestRunner.RunAsync(async () =>
        {
            Palette.Apply(dark: false);
            var store = new AppearanceSettingsStore(AppearancePath);
            var viewModel = new AppearanceSettingsViewModel(store);
            viewModel.BeginEdit();
            var view = new SettingsView { DataContext = viewModel };
            var window = new ArcWindow { Width = 900, Height = 800, Content = view };
            Palette.AttachWindow(window);
            try
            {
                window.Show();
                view.FindControl<SettingsPage>("SettingsPageHost")!.Select(view.FindControl<SettingsSection>("TerminalSection")!);
                Dispatcher.UIThread.RunJobs();
                var plain = view.FindControl<TextBlock>("SshPromptTextPreview")!;
                var powerline = view.FindControl<TextBlock>("SshPromptPowerlinePreview")!;
                Assert.IsTrue(plain.IsVisible);
                Assert.IsFalse(powerline.IsVisible);

                viewModel.SelectedSshPromptTheme = AppearancePreferences.PowerlinePromptTheme;
                Dispatcher.UIThread.RunJobs();
                Assert.IsFalse(plain.IsVisible);
                Assert.IsTrue(powerline.IsVisible);
                var segments = powerline.Inlines!.OfType<Run>()
                    .Where(run => run.Text?.Trim() is "dev-box" or "/work/demo" or "1");
                CollectionAssert.AreEqual(
                    new[] { Color.Parse("#176D64"), Color.Parse("#355568"), Color.Parse("#9C384D") },
                    segments.Select(run => ((ISolidColorBrush)run.Background!).Color).ToArray());

                await viewModel.SaveCommand.ExecuteAsync(null);
                Assert.IsFalse(viewModel.HasError, viewModel.ErrorMessage);
                Assert.AreEqual(AppearancePreferences.PowerlinePromptTheme, store.Load(AppearanceTheme.Light).SshPromptTheme);
            }
            finally
            {
                window.Close();
                Palette.Apply(dark: false);
            }
        });
    }

    [TestMethod]
    public Task SshPromptTheme_SavesBuiltInAndDownloadedChoicesWhenSavedHotkeyIsOccupied()
    {
        return UiTestRunner.RunAsync(async () =>
        {
            var services = new ServiceCollection();
            services.AddNestDeckApplication(Path.Combine(_testDirectory, "remote.db"));
            services.AddSingleton<ISecretStore>(_ => new UiMemorySecretStore());
            services.AddSingleton<ILauncherHotkeyService>(_ => new LauncherHotkeyService(
                new FakeHotkeyRegistrar { RejectedShortcut = LauncherShortcut.PlatformDefault.Text }, isWindows: true));
            await using var provider = services.BuildServiceProvider();
            var appearanceStore = provider.GetRequiredService<AppearanceSettingsStore>();
            await appearanceStore.SaveAsync(AppearancePreferences.Default(AppearanceTheme.Dark) with
            {
                SshPromptTheme = AppearancePreferences.PowerlinePromptTheme,
                TranslatePublicDescriptions = true
            });
            var cache = provider.GetRequiredService<OhMyPoshThemeStore>().CacheDirectory;
            Directory.CreateDirectory(cache);
            await File.WriteAllTextAsync(
                Path.Combine(cache, "catppuccin_mocha.omp.json"),
                """
                {
                  "palette": {
                    "blue": "#89B4FA"
                  },
                  "blocks": [
                    {
                      "segments": [
                        {
                          "type": "text",
                          "style": "plain",
                          "foreground": "p:blue",
                          "template": "catppuccin {{ .Path }} "
                        }
                      ]
                    }
                  ]
                }
                """);
            var viewModel = provider.GetRequiredService<AppearanceSettingsViewModel>();
            viewModel.BeginEdit();
            var view = new SettingsView { DataContext = viewModel };
            var window = new ArcWindow
            {
                Width = 900,
                Height = 800,
                Content = view,
            };
            Palette.AttachWindow(window);
            try
            {
                window.Show();
                view.FindControl<SettingsPage>("SettingsPageHost")!.Select(view.FindControl<SettingsSection>("TerminalSection")!);
                Dispatcher.UIThread.RunJobs();
                var hotkey = provider.GetRequiredService<ILauncherHotkeyService>();
                hotkey.Attach(window);
                hotkey.ApplySaved(viewModel.LauncherShortcutText);
                Assert.AreEqual(LauncherHotkeyFailure.Conflict, hotkey.State.Failure);
                var select =
                    view.FindControl<Select>("SshPromptThemeSelect")!;
                var section = view.FindControl<SettingsSection>("TerminalSection")!;
                var save = view.GetVisualDescendants().OfType<TKCode.Arc.Button>()
                    .Single(button => button.Name == "PART_SaveButton");
                var downloadedKey =
                    OhMyPoshThemeStore.DownloadKey("catppuccin_mocha");

                CollectionAssert.AreEqual(
                    new[]
                    {
                        AppearancePreferences.NativePromptTheme,
                        AppearancePreferences.SimplePromptTheme,
                        AppearancePreferences.PowerlinePromptTheme,
                        downloadedKey,
                    },
                    select.ItemsSource!.Cast<string>().ToArray());

                Assert.IsFalse(section.IsDirty);
                Assert.AreEqual(AppearancePreferences.PowerlinePromptTheme, select.SelectedItem);
                PickTheme(AppearancePreferences.SimplePromptTheme);
                Assert.IsTrue(section.IsDirty);
                Assert.IsTrue(save.IsEffectivelyVisible && save.IsEffectivelyEnabled);
                PickTheme(AppearancePreferences.PowerlinePromptTheme);
                Assert.IsFalse(section.IsDirty);

                PickTheme(AppearancePreferences.SimplePromptTheme);
                await SaveAndReopen(AppearancePreferences.SimplePromptTheme);
                PickTheme(AppearancePreferences.NativePromptTheme);
                await SaveAndReopen(AppearancePreferences.NativePromptTheme);
                PickTheme(downloadedKey);

                Assert.AreEqual(
                    downloadedKey,
                    viewModel.SelectedSshPromptTheme);
                Assert.AreEqual(
                    "catppuccin /work/demo",
                    viewModel.SshPromptPreview);
                await SaveAndReopen(downloadedKey);

                async Task SaveAndReopen(string key)
                {
                    Click(save, new Point(save.Bounds.Width / 2, save.Bounds.Height / 2));
                    await WaitUntilAsync(() => !viewModel.IsSaving && !section.IsDirty, "Theme save did not finish.");
                    Assert.IsFalse(viewModel.HasError, viewModel.ErrorMessage);
                    Assert.AreEqual(key, select.SelectedItem, "The selector reverted after Save.");
                    Assert.AreEqual(key, appearanceStore.Load(AppearanceTheme.Light).SshPromptTheme);
                    Assert.AreEqual(LauncherHotkeyFailure.Conflict, hotkey.State.Failure);
                    viewModel.LeavePreview();
                    viewModel.BeginEdit();
                    Dispatcher.UIThread.RunJobs();
                    Assert.AreEqual(key, select.SelectedItem, "Reopening settings lost the saved theme.");
                }

                void PickTheme(string key)
                {
                    select.BringIntoView();
                    Dispatcher.UIThread.RunJobs();
                    Click(select, new Point(select.Bounds.Width / 2, select.Bounds.Height / 2));
                    Assert.IsTrue(select.IsOpen, "Clicking the SSH theme selector did not open its menu.");
                    var options = window.GetVisualDescendants().OfType<Control>()
                        .Single(control => control.GetType().Name == "SelectOptionView" && control.IsEffectivelyVisible);
                    var index = Array.IndexOf(select.ItemsSource!.Cast<string>().ToArray(), key);
                    // Arc draws the option rows itself. Hit the same bounds used by its pointer handler.
                    var rect = (Rect)options.GetType().GetMethod("OptionRect",
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic |
                        System.Reflection.BindingFlags.Instance)!.Invoke(options, [index])!;
                    Click(options, rect.Center);
                    Assert.IsFalse(select.IsOpen);
                    Assert.AreEqual(key, select.SelectedItem);
                    Assert.AreEqual(key, viewModel.SelectedSshPromptTheme);
                }

                void Click(Control control, Point position)
                {
                    var point = control.TranslatePoint(position, window);
                    Assert.IsNotNull(point);
                    window.MouseMove(point.Value);
                    window.MouseDown(point.Value, MouseButton.Left);
                    window.MouseUp(point.Value, MouseButton.Left);
                    Dispatcher.UIThread.RunJobs();
                }
            }
            finally
            {
                window.Close();
                Palette.Apply(dark: false);
            }
        });
    }

    [TestMethod]
    public void SshPromptTheme_DownloadedPreviewUsesRenderedThemeText()
    {
        var theme = OhMyPoshTheme.Parse(
            "download:test",
            """
            {
              "blocks": [
                {
                  "type": "prompt",
                  "segments": [
                    {
                      "type": "text",
                      "style": "plain",
                      "foreground": "#123456",
                      "template": "download {{ .HostName }} "
                    },
                    {
                      "type": "path",
                      "style": "plain",
                      "foreground": "#654321",
                      "template": "{{ .Path }} "
                    },
                    {
                      "type": "status",
                      "style": "plain",
                      "foreground": "#ABCDEF",
                      "template": "[{{ .Code }}]"
                    }
                  ]
                }
              ]
            }
            """u8);

        var preview = AppearanceSettingsViewModel.RenderSshPromptPreview(theme);

        Assert.AreEqual("download dev-box /work/demo [1]", preview);
        Assert.IsFalse(preview.Contains('\u001b'));
    }

    [TestMethod]
    public Task SshPromptTheme_WorkspaceSavePropagatesPaletteToTerminalCells()
    {
        return UiTestRunner.RunAsync(async () =>
        {
            Palette.Apply(dark: false);
            var cache = Path.Combine(_testDirectory, "prompt-themes");
            Directory.CreateDirectory(cache);
            await File.WriteAllTextAsync(
                Path.Combine(cache, "official.omp.json"),
                """
                {
                  "palette": {
                    "os": "#ACB0BE",
                    "closer": "p:os",
                    "pink": "#F5BDE6",
                    "lavender": "#B7BDF8",
                    "blue": "#8AADF4",
                    "wight": "#FFFFFF",
                    "text": "#494D64"
                  },
                  "blocks": [
                    {
                      "segments": [
                        {
                          "type": "text",
                          "style": "plain",
                          "foreground": "p:blue",
                          "background": "p:wight",
                          "template": "local {{ .HostName }} "
                        },
                        {
                          "type": "path",
                          "style": "powerline",
                          "powerline_symbol": ">",
                          "foreground": "p:lavender",
                          "background": "p:closer",
                          "template": "{{ .Path }} "
                        }
                      ]
                    }
                  ]
                }
                """);

            var appearance = new AppearanceSettingsViewModel(
                new AppearanceSettingsStore(AppearancePath),
                new OhMyPoshThemeStore(
                    Path.Combine(
                        AppContext.BaseDirectory,
                        "Assets",
                        "OhMyPosh"),
                    cache));
            using var hostStore = new SqliteHostStore(
                Path.Combine(_testDirectory, "remote.db"));
            using var secretStore = new UiMemorySecretStore();
            using var hostLibrary = new HostLibraryService(
                hostStore,
                secretStore);
            var factory = new UiSshConnectionFactory();
            var channel = new FakeSshTerminalChannel();
            factory.EnqueueConnection(new FakeSshSessionConnection(channel));
            var workspace = new WorkspaceViewModel(
                hostLibrary,
                factory,
                appearanceSettings: appearance);
            var host = await hostLibrary.CreateAsync(new HostProfile
            {
                Name = "dev-box",
                Address = "192.0.2.91",
                Port = 22,
                Username = "operator",
                Protocol = ConnectionProtocol.Ssh,
                Tags = [],
                Notes = string.Empty
            });

            try
            {
                await workspace.ConnectHostAsync(host);
                var session = (SshSessionTabViewModel)workspace.SelectedSession!;
                var pane = session.Panes.Single();
                var themeKey = OhMyPoshThemeStore.DownloadKey("official");

                const string remotePrompt = "operator@dev-box:~/a/very/long/working/directory$ ";
                const string draft = "echo hello";
                channel.EmitOutput(
                    "\u001b]7;file://dev-box/work/demo\a" +
                    "\u001b]133;D;1\a\u001b]133;A\a" + remotePrompt +
                    "\u001b]133;B\a" + draft + "\u001b[3D");
                await WaitUntilAsync(() => pane.Snapshot?.Cursor.Column == remotePrompt.Length + draft.Length - 3,
                    "The native prompt and mid-command caret did not reach the terminal.");
                var record = pane.GetInlineTaskCommandRecordId();
                Assert.IsNotNull(record);
                var writesBeforePrompt = channel.Writes.Count;
                appearance.BeginEdit();
                appearance.SelectedSshPromptTheme = themeKey;
                await appearance.SaveCommand.ExecuteAsync(null);

                Assert.IsFalse(appearance.HasError, appearance.ErrorMessage);
                Assert.AreEqual(
                    themeKey,
                    new AppearanceSettingsStore(AppearancePath)
                        .Load(AppearanceTheme.Light)
                        .SshPromptTheme);
                await WaitUntilAsync(
                    () => pane.Snapshot is { } snapshot &&
                          FindRowContaining(snapshot, "local dev-box") >= 0,
                    "The workspace prompt theme did not reach the terminal cells.");

                var frame = pane.Snapshot!;
                var rowIndex = FindRowContaining(frame, "local dev-box");
                var row = frame.Rows[rowIndex];
                var rowText = RowText(row);
                StringAssert.Contains(rowText, "/work/demo");
                Assert.IsFalse(
                    rowText.Contains(
                        "operator@dev-box:~/demo$",
                        StringComparison.Ordinal));

                var localColumn = rowText.IndexOf(
                    "local dev-box",
                    StringComparison.Ordinal);
                var localStyle = StyleAt(row, localColumn);
                Assert.AreEqual(
                    new TerminalRgb(0x8A, 0xAD, 0xF4),
                    localStyle.Foreground.ToRgb());
                Assert.AreEqual(
                    new TerminalRgb(0xFF, 0xFF, 0xFF),
                    localStyle.Background.ToRgb());

                var pathColumn = rowText.IndexOf(
                    "/work/demo",
                    StringComparison.Ordinal);
                var pathStyle = StyleAt(row, pathColumn);
                Assert.AreEqual(
                    new TerminalRgb(0xB7, 0xBD, 0xF8),
                    pathStyle.Foreground.ToRgb());
                Assert.AreEqual(
                    new TerminalRgb(0xAC, 0xB0, 0xBE),
                    pathStyle.Background.ToRgb());
                StringAssert.Contains(rowText, ">" + draft);
                Assert.AreEqual(rowText.IndexOf(draft, StringComparison.Ordinal) + draft.Length - 3,
                    frame.Cursor.Column);

                // Readline redraws from the carriage return using the original PS1's cell count.
                channel.EmitOutput($"\r\u001b[{remotePrompt.Length}Cprintf ok\u001b[K");
                await WaitUntilAsync(() => FindRowContaining(pane.Snapshot!, ">printf ok") >= 0,
                    "A shell redraw used the wrong input origin.");

                appearance.BeginEdit();
                appearance.SelectedSshPromptTheme = AppearancePreferences.SimplePromptTheme;
                await appearance.SaveCommand.ExecuteAsync(null);
                var simple = pane.Snapshot!;
                StringAssert.StartsWith(RowText(simple.Rows[simple.Cursor.Row]), "dev-box /work/demo [1] $ printf ok");
                Assert.AreEqual("dev-box /work/demo [1] $ printf ok".Length, simple.Cursor.Column);
                appearance.BeginEdit();
                appearance.SelectedSshPromptTheme = AppearancePreferences.NativePromptTheme;
                await appearance.SaveCommand.ExecuteAsync(null);
                var native = pane.Snapshot!;
                StringAssert.StartsWith(RowText(native.Rows[native.Cursor.Row]), remotePrompt + "printf ok");
                Assert.AreEqual(remotePrompt.Length + "printf ok".Length, native.Cursor.Column);
                Assert.AreEqual(record, pane.GetInlineTaskCommandRecordId());
                Assert.AreEqual(writesBeforePrompt, channel.Writes.Count);
                Assert.AreEqual(1, factory.ConnectCount);
            }
            finally
            {
                await workspace.DisposeAsync();
                Palette.Apply(dark: false);
            }
        });
    }

    [TestMethod]
    [DataRow("$ ")]
    [DataRow("root@long-production-host:/srv/old/project# ")]
    public Task SshPromptTheme_PowerlineDraftFollowsFinalSeparator(string remotePrompt) =>
        UiTestRunner.RunAsync(async () =>
        {
            var channel = new FakeSshTerminalChannel();
            await using var session = CreatePromptSession(channel);
            await session.ConnectAsync();
            var pane = session.Panes.Single();
            const string label = " 1 \uE0B0 /root \uE0B0 ";
            channel.EmitOutput("\u001b]7;file:///root\a\u001b]133;A\a" + remotePrompt + "\u001b]133;B\u001b");
            await WaitUntilAsync(() => pane.GetShellWorkingDirectory() == "/root", "No OSC 7.");
            session.SetPromptTheme(AppearancePreferences.PowerlinePromptTheme);
            StringAssert.StartsWith(RowText(pane.Snapshot!.Rows[0]), remotePrompt);
            channel.EmitOutput("\\");
            await WaitUntilAsync(() => pane.CanCompleteInput && pane.Snapshot!.Cursor.Column == label.Length,
                "The end of the split input boundary did not publish the themed prompt.");
            var frame = pane.Snapshot!;
            StringAssert.StartsWith(RowText(frame.Rows[frame.Cursor.Row]), label);
            Assert.AreEqual(label.Length, frame.Cursor.Column);

            pane.TrackCompletionText("do");
            channel.EmitOutput("do");
            await WaitUntilAsync(() => pane.GetInlineCompletionDraft() == "do", "The input anchor lost the echoed draft.");
            Assert.IsTrue(pane.TryWriteInlineTaskNote("查看容器用量"));
            frame = pane.Snapshot!;
            var row = frame.Cursor.Row;
            StringAssert.StartsWith(RowText(frame.Rows[row]), label + "do");
            Assert.AreEqual(label.Length + 2, frame.Cursor.Column);
            pane.SelectText(new(label.Length, row), new(label.Length + 1, row));
            Assert.AreEqual("do", pane.GetSelectedText());
            Assert.AreEqual(new CellSpan(row, label.Length, label.Length + 1), pane.Snapshot!.Selection.Single());
            pane.ClearSelection();
            var pathStart = label.IndexOf("/root", StringComparison.Ordinal);
            pane.SelectText(new(pathStart, row), new(pathStart + 4, row));
            Assert.AreEqual("/root", pane.GetSelectedText());
            Assert.AreEqual(new CellSpan(row, pathStart, pathStart + 4), pane.Snapshot!.Selection.Single());
            pane.ClearSelection();
            Assert.AreEqual("do", pane.GetInlineCompletionDraft());
            pane.Resize(new TerminalSize(88, 18, 8, 16));
            frame = pane.Snapshot!;
            StringAssert.StartsWith(RowText(frame.Rows[frame.Cursor.Row]), label + "do");
            Assert.AreEqual(label.Length + 2, frame.Cursor.Column);
            Assert.AreEqual("do", pane.GetInlineCompletionDraft());

            // The alternate screen can use the same physical row/column as the prompt.
            channel.EmitOutput("\u001b[?1049h\u001b[Heditor");
            await WaitUntilAsync(() => pane.IsAlternateScreenActive, "No alternate screen.");
            session.SetPromptTheme(AppearancePreferences.SimplePromptTheme);
            pane.Resize(new TerminalSize(90, 20, 8, 16));
            StringAssert.StartsWith(RowText(pane.Snapshot!.Rows[0]), "editor");
            channel.EmitOutput("\u001b[?1049l");
            await WaitUntilAsync(() => !pane.IsAlternateScreenActive, "The main buffer was not restored.");
            frame = pane.Snapshot!;
            StringAssert.StartsWith(RowText(frame.Rows[frame.Cursor.Row]), "1 /root $ do");
            Assert.AreEqual(0, channel.Writes.Count);
        });

    [TestMethod]
    public Task SshPromptTheme_NarrowRowRetainsWideInputAndShellWrap() =>
        UiTestRunner.RunAsync(async () =>
        {
            var channel = new FakeSshTerminalChannel();
            await using var session = CreatePromptSession(channel);
            await session.ConnectAsync();
            var pane = session.Panes.Single();
            pane.Resize(new TerminalSize(18, 6, 8, 16));
            session.SetPromptTheme(AppearancePreferences.PowerlinePromptTheme);
            channel.EmitOutput("\u001b]7;file:///%E7%95%8C\a\u001b]133;A\a$ \u001b]133;B\a");
            await WaitUntilAsync(() => pane.CanCompleteInput, "The narrow prompt is missing.");
            Assert.AreEqual(" 1 \uE0B0 /界 \uE0B0 ".Length + 1, pane.Snapshot!.Cursor.Column);
            channel.EmitOutput("printf 12345678界Z");
            await WaitUntilAsync(() => pane.Snapshot!.Cursor.Row == 1, "The wide input did not wrap.");
            var frame = pane.Snapshot!;
            var record = pane.GetInlineTaskCommandRecordId();
            Assert.IsNotNull(record);
            StringAssert.StartsWith(RowText(frame.Rows[0]), "\uE0B0 printf");
            var text = string.Concat(frame.Rows.Take(2).SelectMany(row =>
                row.Cells.Select((cell, x) => TCell.Semantic(cell) == SemanticContent.Input ? row.TextAt(x) : null)));
            Assert.AreEqual("printf 12345678界Z", text);
            Assert.AreEqual(3, frame.Cursor.Column);

            channel.EmitOutput("\r\n\u001b]133;C\aOK\r\n\u001b]133;D;0\a");
            await WaitUntilAsync(() => pane.ReadCompletedInlineTaskCommand(record.Value, 1024) is not null,
                "The command record did not finish.");
            var result = pane.ReadCompletedInlineTaskCommand(record.Value, 1024)!;
            StringAssert.Contains(result.Output, "OK");
            Assert.AreEqual(0, result.ExitCode);
        });

    [TestMethod]
    public Task SshPromptTheme_PreservesNativePromptsWithoutReliableBoundaries() =>
        UiTestRunner.RunAsync(async () =>
        {
            var channel = new FakeSshTerminalChannel();
            await using var session = CreatePromptSession(channel);
            await session.ConnectAsync();
            var pane = session.Panes.Single();
            session.SetPromptTheme(AppearancePreferences.SimplePromptTheme);
            channel.EmitOutput("\u001b]133;A\ano directory$ \u001b]133;B\a\r\n" +
                "\u001b]7;file:///root\a\u001b]133;A\afirst line\r\nsecond line$ \u001b]133;B\a\r\n" +
                "\u001b]133;A\aPassword: \u001b]133;B\a\r\n" +
                "\u001b]133;A\aunfinished$ \u001b]133;C\aoutput");
            await WaitUntilAsync(() => FindRowContaining(pane.Snapshot!, "output") >= 0, "Missing shell output.");
            var frame = pane.Snapshot!;
            Assert.AreEqual(0, FindRowContaining(frame, "no directory$"));
            Assert.AreEqual(1, FindRowContaining(frame, "first line"));
            Assert.AreEqual(2, FindRowContaining(frame, "second line$"));
            Assert.AreEqual(3, FindRowContaining(frame, "Password:"));
            Assert.AreEqual(4, FindRowContaining(frame, "unfinished$ output"));
            Assert.AreEqual(-1, FindRowContaining(frame, "1 /root"));
        });

    private SshSessionTabViewModel CreatePromptSession(FakeSshTerminalChannel channel)
    {
        var factory = new UiSshConnectionFactory();
        factory.EnqueueConnection(new FakeSshSessionConnection(channel));
        var store = new OhMyPoshThemeStore(Path.Combine(AppContext.BaseDirectory, "Assets", "OhMyPosh"), _testDirectory);
        return new SshSessionTabViewModel(new HostProfile
        {
            Id = Guid.NewGuid(), Name = "1", Address = "192.0.2.91", Port = 22,
            Username = "root", Protocol = ConnectionProtocol.Ssh
        }, factory, promptThemes: store);
    }

    [TestMethod]
    public Task Fonts_PreviewCancelAndSaveKeepMissingFontSelectionWithFallback()
    {
        return UiTestRunner.RunAsync(async () =>
        {
            const string missingFont = "NestDeck Test Removed Monospace";
            Palette.Apply(dark: false);
            var store = new AppearanceSettingsStore(AppearancePath);
            var uiFont = AppearanceFonts.Current.Choices(saved: null, terminal: false)
                .First(font => font.Name is not null && font.Family != AppearanceFonts.Current.DefaultUi);
            var preferences = AppearancePreferences.Default(AppearanceTheme.Light) with
            {
                UiFontFamily = uiFont.Name,
                UiFontSize = 16,
                TerminalFontFamily = missingFont,
                TerminalFontSize = 19,
            };
            await store.SaveAsync(preferences);
            var viewModel = new AppearanceSettingsViewModel(store);
            viewModel.BeginEdit();
            var view = new SettingsView { DataContext = viewModel };
            var window = new ArcWindow { Width = 900, Height = 800, Content = view };
            Palette.AttachWindow(window);
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var uiPreview = view.FindControl<TextBlock>("UiFontPreview")!;
                var terminalPreview = view.FindControl<TextBlock>("TerminalFontPreview")!;
                var missing = viewModel.SelectedTerminalFont!;
                Assert.IsTrue(missing.IsMissing);
                StringAssert.Contains(missing.MissingText!, missingFont);
                StringAssert.Contains(missing.MissingText!, missing.Family.Name);
                Assert.AreEqual(missing.Family, terminalPreview.FontFamily);
                Assert.AreEqual(uiFont.Family, uiPreview.FontFamily);
                Assert.AreEqual(preferences.UiFontFamily, window.FontFamily.Name);
                Assert.AreEqual(16d, window.FontSize);

                viewModel.UiFontSize = 20;
                viewModel.TerminalFontSize = 22;
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(20d, uiPreview.FontSize);
                Assert.AreEqual(22d, terminalPreview.FontSize);
                Assert.AreEqual(16d, window.FontSize);

                viewModel.CancelCommand.Execute(null);
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(16d, uiPreview.FontSize);
                Assert.AreEqual(19d, terminalPreview.FontSize);
                Assert.AreEqual(preferences, store.Load(AppearanceTheme.Light));

                viewModel.UiFontSize = 18;
                viewModel.TerminalFontSize = 20;
                await viewModel.SaveCommand.ExecuteAsync(null);
                Dispatcher.UIThread.RunJobs();
                Assert.IsFalse(viewModel.HasError, viewModel.ErrorMessage);
                Assert.AreEqual(18d, window.FontSize);
                Assert.AreEqual(
                    preferences with { UiFontSize = 18, TerminalFontSize = 20 },
                    store.Load(AppearanceTheme.Light));
            }
            finally
            {
                window.Close();
                Palette.Apply(dark: false);
            }
        });
    }

    [TestMethod]
    public async Task Save_NormalizesMissingLanguageToSystem()
    {
        var store = new AppearanceSettingsStore(AppearancePath);
        File.WriteAllText(
            AppearancePath,
            """
            {
              "version": 1,
              "theme": "light",
              "transparency": null
            }
            """);

        await store.SaveAsync(store.Load(AppearanceTheme.Light));

        var json = await File.ReadAllTextAsync(AppearancePath);
        StringAssert.Contains(json, "\"uiLanguage\": \"system\"");
    }

    [DataTestMethod]
    [DataRow("fr-FR")]
    [DataRow("EN")]
    [DataRow("zh-hans")]
    public void Load_InvalidLanguage_IsRejected(string uiLanguage)
    {
        var store = new AppearanceSettingsStore(AppearancePath);
        File.WriteAllText(
            AppearancePath,
            """
            {
              "version": 1,
              "theme": "light",
              "transparency": null,
              "uiLanguage": "__UI_LANGUAGE__"
            }
            """.Replace(
                "__UI_LANGUAGE__",
                uiLanguage,
                StringComparison.Ordinal));

        Assert.ThrowsExactly<InvalidDataException>(
            () => store.Load(AppearanceTheme.Light));
    }

    [TestMethod]
    public void Load_ExplicitNullLanguage_IsRejected()
    {
        var store = new AppearanceSettingsStore(AppearancePath);
        File.WriteAllText(
            AppearancePath,
            """
            {
              "version": 1,
              "theme": "light",
              "transparency": null,
              "uiLanguage": null
            }
            """);

        Assert.ThrowsExactly<InvalidDataException>(
            () => store.Load(AppearanceTheme.Light));
    }

    [TestMethod]
    public void Load_InvalidValues_AreRejected()
    {
        var store = new AppearanceSettingsStore(AppearancePath);
        File.WriteAllText(
            AppearancePath,
            """
            {
              "version": 2,
              "theme": "light",
              "transparency": null
            }
            """);

        Assert.ThrowsExactly<InvalidDataException>(
            () => store.Load(AppearanceTheme.Light));

        File.WriteAllText(
            AppearancePath,
            """
            {
              "version": 1,
              "theme": "light",
              "densityIndex": 3
            }
            """);

        Assert.ThrowsExactly<InvalidDataException>(
            () => store.Load(AppearanceTheme.Light));

        File.WriteAllText(
            AppearancePath,
            """
            {
              "version": 1,
              "theme": "light",
              "transparency": null,
              "logRetentionDays": 0
            }
            """);

        Assert.ThrowsExactly<InvalidDataException>(
            () => store.Load(AppearanceTheme.Light));

        File.WriteAllText(
            AppearancePath,
            """
            {
              "version": 1,
              "theme": "light",
              "transparency": null,
              "logRetentionDays": 3651
            }
            """);

        Assert.ThrowsExactly<InvalidDataException>(
            () => store.Load(AppearanceTheme.Light));
    }

    [TestMethod]
    public Task Save_ThemePreservesLanguage()
    {
        return UiTestRunner.RunAsync(async () =>
        {
            Palette.Apply(dark: false);
            var store = new AppearanceSettingsStore(AppearancePath);
            await store.SaveAsync(
                new AppearancePreferences(
                    AppearancePreferences.CurrentVersion,
                    AppearanceTheme.Light,
                    AppearancePreferences.SimplifiedChineseLanguage));
            var viewModel = new AppearanceSettingsViewModel(store);
            viewModel.BeginEdit();
            viewModel.SelectedTheme = "dark";

            await viewModel.SaveCommand.ExecuteAsync(null);

            Assert.IsFalse(viewModel.HasError);
            var saved = store.Load(AppearanceTheme.Light);
            Assert.AreEqual(AppearanceTheme.Dark, saved.Theme);
            Assert.AreEqual(
                AppearancePreferences.SimplifiedChineseLanguage,
                saved.UiLanguage);
            var json = await File.ReadAllTextAsync(AppearancePath);
            StringAssert.Contains(
                json,
                "\"uiLanguage\": \"zh-Hans\"");
        });
    }

    [TestMethod]
    public Task LogRetention_DefaultsToSevenAndSavePurgesConfiguredDays()
    {
        return UiTestRunner.RunAsync(async () =>
        {
            Palette.Apply(dark: false);
            var store = new AppearanceSettingsStore(AppearancePath);
            var purgeDays = new List<int>();
            var viewModel = new AppearanceSettingsViewModel(
                store,
                new RecordingEventLogService(purgeDays));
            viewModel.BeginEdit();
            var view = new SettingsView { DataContext = viewModel };
            var window = new ArcWindow
            {
                Width = 900,
                Height = 800,
                Content = view
            };
            Palette.AttachWindow(window);
            try
            {
                window.Show();
                view.FindControl<SettingsPage>("SettingsPageHost")!.Select(view.FindControl<SettingsSection>("SecuritySection")!);
                Dispatcher.UIThread.RunJobs();
                var field = view.FindControl<NumberField>(
                    "LogRetentionDaysField")!;
                Assert.AreEqual(7m, field.Value);
                Assert.AreEqual(1m, field.Minimum);
                Assert.AreEqual(3650m, field.Maximum);
                Assert.AreEqual(7m, viewModel.LogRetentionDays);

                await viewModel.PurgeExpiredLogsAsync();
                field.Value = 30m;
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(30m, viewModel.LogRetentionDays);

                await viewModel.SaveCommand.ExecuteAsync(null);
                Dispatcher.UIThread.RunJobs();

                Assert.IsFalse(viewModel.HasError, viewModel.ErrorMessage);
                Assert.AreEqual(
                    30,
                    store.Load(AppearanceTheme.Light).LogRetentionDays);
                CollectionAssert.AreEqual(new[] { 7, 30 }, purgeDays);

                viewModel.LogRetentionDays = 60m;
                viewModel.CancelCommand.Execute(null);
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(30m, field.Value);
            }
            finally
            {
                window.Close();
                Palette.Apply(dark: false);
            }
        });
    }

    [TestMethod]
    public Task LogRetention_CleanupFailureIsReportedWithoutRejectingSave()
    {
        return UiTestRunner.RunAsync(async () =>
        {
            Palette.Apply(dark: false);
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            var store = new AppearanceSettingsStore(AppearancePath);
            var viewModel = new AppearanceSettingsViewModel(
                store,
                new RecordingEventLogService([], failPurge: true));
            viewModel.BeginEdit();
            viewModel.LogRetentionDays = 14m;

            await viewModel.SaveCommand.ExecuteAsync(null);

            Assert.IsTrue(viewModel.HasError);
            Assert.AreEqual(
                Strings.Get("SettingsLogRetentionCleanupFailed"),
                viewModel.ErrorMessage);
            Assert.AreEqual(
                14,
                store.Load(AppearanceTheme.Light).LogRetentionDays);
            Assert.IsFalse(viewModel.HasChanges);
        });
    }

    [TestMethod]
    public Task Save_LanguageSelectionAppliesImmediatelyAndReadsSystemOnlyWhenSelected()
    {
        return UiTestRunner.RunAsync(async () =>
        {
            Palette.Apply(dark: false);
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            var store = new AppearanceSettingsStore(AppearancePath);
            await store.SaveAsync(
                new AppearancePreferences(
                    AppearancePreferences.CurrentVersion,
                    AppearanceTheme.Light,
                    AppearancePreferences.EnglishLanguage));
            var systemLanguageReads = 0;
            var viewModel = new AppearanceSettingsViewModel(
                store,
                () =>
                {
                    systemLanguageReads++;
                    return "en-US";
                });
            viewModel.BeginEdit();

            viewModel.SelectedLanguage =
                AppearancePreferences.SimplifiedChineseLanguage;
            await viewModel.SaveCommand.ExecuteAsync(null);

            Assert.IsFalse(viewModel.HasError);
            Assert.AreEqual(0, systemLanguageReads);
            Assert.AreEqual("zh-Hans", Strings.Culture.Name);
            Assert.AreEqual(
                AppearancePreferences.SimplifiedChineseLanguage,
                store.Load(AppearanceTheme.Light).UiLanguage);

            viewModel.SelectedLanguage =
                AppearancePreferences.SystemLanguage;
            await viewModel.SaveCommand.ExecuteAsync(null);

            Assert.IsFalse(viewModel.HasError);
            Assert.AreEqual(1, systemLanguageReads);
            Assert.AreEqual("en", Strings.Culture.Name);
            Assert.AreEqual(
                AppearancePreferences.SystemLanguage,
                store.Load(AppearanceTheme.Light).UiLanguage);

            viewModel.SelectedTheme = "dark";
            await viewModel.SaveCommand.ExecuteAsync(null);

            Assert.IsFalse(viewModel.HasError);
            Assert.AreEqual(1, systemLanguageReads);
            Assert.AreEqual("en", Strings.Culture.Name);
        });
    }

    [TestMethod]
    public Task Save_FailureRestoresLanguagePreference()
    {
        return UiTestRunner.RunAsync(async () =>
        {
            Palette.Apply(dark: false);
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            var store = new AppearanceSettingsStore(AppearancePath);
            await store.SaveAsync(
                new AppearancePreferences(
                    AppearancePreferences.CurrentVersion,
                    AppearanceTheme.Light,
                    AppearancePreferences.EnglishLanguage));
            var viewModel = new AppearanceSettingsViewModel(store);
            viewModel.BeginEdit();
            viewModel.SelectedLanguage =
                AppearancePreferences.SimplifiedChineseLanguage;

            using (new FileStream(
                       AppearancePath,
                       FileMode.Open,
                       FileAccess.Read,
                       FileShare.None))
            {
                await viewModel.SaveCommand.ExecuteAsync(null);
            }

            Assert.IsTrue(viewModel.HasError);
            Assert.AreEqual(
                AppearancePreferences.EnglishLanguage,
                viewModel.SelectedLanguage);
            Assert.AreEqual("en", Strings.Culture.Name);
            Assert.AreEqual(
                AppearancePreferences.EnglishLanguage,
                store.Load(AppearanceTheme.Light).UiLanguage);
        });
    }

    [TestMethod]
    public Task StartupLanguage_AppliesSavedLanguageWithoutLifecycleReentry()
    {
        return UiTestRunner.RunAsync(async () =>
        {
            Palette.Apply(dark: false);
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            var store = new AppearanceSettingsStore(AppearancePath);
            await store.SaveAsync(
                new AppearancePreferences(
                    AppearancePreferences.CurrentVersion,
                    AppearanceTheme.Light,
                    AppearancePreferences.SimplifiedChineseLanguage));
            var viewModel = new AppearanceSettingsViewModel(store);
            var systemLanguageRead = false;

            viewModel.ApplyStartupLanguage(() =>
            {
                systemLanguageRead = true;
                return "en-US";
            });

            Assert.AreEqual("zh-Hans", Strings.Culture.Name);
            Assert.IsFalse(systemLanguageRead);

            viewModel.ApplySaved();
            viewModel.BeginEdit();
            viewModel.LeavePreview();
            await viewModel.SaveCommand.ExecuteAsync(null);

            Assert.AreEqual("zh-Hans", Strings.Culture.Name);
            Assert.IsFalse(systemLanguageRead);
        });
    }

    [TestMethod]
    public Task MalformedSettings_ErrorMessageUsesAppliedStartupCulture()
    {
        return UiTestRunner.RunAsync(() =>
        {
            Palette.Apply(dark: false);
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            File.WriteAllText(AppearancePath, "{ invalid json");
            var viewModel = new AppearanceSettingsViewModel(
                new AppearanceSettingsStore(AppearancePath));

            viewModel.ApplyStartupLanguage(() => "zh-CN");

            var chinese = Strings.Get(
                "SettingsLoadFailed",
                CultureInfo.GetCultureInfo("zh-Hans"));
            var english = Strings.Get(
                "SettingsLoadFailed",
                CultureInfo.GetCultureInfo("en"));
            Assert.AreEqual("zh-Hans", Strings.Culture.Name);
            Assert.IsTrue(viewModel.HasError);
            Assert.AreEqual(chinese, viewModel.ErrorMessage);
            Assert.AreNotEqual(english, viewModel.ErrorMessage);
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public void Load_LockedFile_DoesNotBecomeAMissingFileDefault()
    {
        var store = new AppearanceSettingsStore(AppearancePath);
        File.WriteAllText(
            AppearancePath,
            """
            {
              "version": 1,
              "theme": "light",
              "transparency": null
            }
            """);
        using var locked = new FileStream(
            AppearancePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.None);

        try
        {
            _ = store.Load(AppearanceTheme.Dark);
            Assert.Fail("A locked settings file must not use the missing-file default.");
        }
        catch (IOException)
        {
        }
    }

    [TestMethod]
    public async Task Save_Failure_PreservesLastValidFile()
    {
        var store = new AppearanceSettingsStore(AppearancePath);
        var original = new AppearancePreferences(
            AppearancePreferences.CurrentVersion,
            AppearanceTheme.Light);
        await store.SaveAsync(original);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => store.SaveAsync(
                new AppearancePreferences(
                    AppearancePreferences.CurrentVersion,
                    AppearanceTheme.Dark),
                cancellation.Token));

        Assert.AreEqual(original, store.Load(AppearanceTheme.Light));
        Assert.AreEqual(
            0,
            Directory.GetFiles(
                _testDirectory,
                ".appearance.json.*.tmp").Length);
    }

    [TestMethod]
    public Task Save_Failure_RestoresSavedFieldsAndPalette()
    {
        return UiTestRunner.RunAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            Palette.Apply(dark: false);
            var store = new AppearanceSettingsStore(AppearancePath);
            await store.SaveAsync(
                new AppearancePreferences(
                    AppearancePreferences.CurrentVersion,
                    AppearanceTheme.Light));
            var viewModel = new AppearanceSettingsViewModel(store);
            viewModel.BeginEdit();
            viewModel.SelectedTheme = "dark";
            viewModel.DensityIndex = 1;
            using (var locked = new FileStream(
                       AppearancePath,
                       FileMode.Open,
                       FileAccess.Read,
                       FileShare.None))
            {
                await viewModel.SaveCommand.ExecuteAsync(null);

                Assert.AreEqual(
                    Strings.Get("SettingsSaveFailed"),
                    viewModel.ErrorMessage);
                Assert.AreEqual("light", viewModel.SelectedTheme);
                Assert.AreEqual(0, viewModel.DensityIndex);
                Assert.IsFalse(Palette.IsDark);
            }

            var saved = store.Load(AppearanceTheme.Light);
            Assert.AreEqual(AppearanceTheme.Light, saved.Theme);
            Assert.AreEqual(0, saved.DensityIndex);
            Assert.AreEqual(
                0,
                Directory.GetFiles(
                    _testDirectory,
                    ".appearance.json.*.tmp").Length);
        });
    }

    [TestMethod]
    public Task LegacyTransparency_IsIgnoredAndRemovedOnNextSave()
    {
        return UiTestRunner.RunAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            Palette.Apply(dark: false);
            await File.WriteAllTextAsync(AppearancePath,
                """{"version":1,"theme":"dark","transparency":95,"uiLanguage":"en"}""");
            var restored = new AppearanceSettingsViewModel(new AppearanceSettingsStore(AppearancePath));
            restored.ApplySaved();
            var window = new ArcWindow();
            Palette.AttachWindow(window, workspace: true);
            try
            {
                Assert.IsFalse(restored.HasError, restored.ErrorMessage);
                Assert.IsTrue(Palette.IsDark);
                Assert.AreEqual("en", restored.SelectedLanguage);
                Assert.AreEqual(1d, window.Opacity);
                Assert.AreEqual(WindowTransparencyLevel.None, window.TransparencyLevelHint.Single());
                restored.SelectedTheme = "light";
                await restored.SaveCommand.ExecuteAsync(null);
                Assert.IsFalse(restored.HasError, restored.ErrorMessage);
                Assert.AreEqual(1d, window.Opacity);
                var json = await File.ReadAllTextAsync(AppearancePath);
                Assert.IsFalse(json.Contains("transparency", StringComparison.OrdinalIgnoreCase));
            }
            finally
            {
                window.Close();
            }
        });
    }

    [TestMethod]
    public Task Palette_DefaultsToOpaqueAndKeepsSurfacesSolid()
    {
        return UiTestRunner.RunAsync(() =>
        {
            Palette.Apply(dark: false);
            Assert.AreEqual(byte.MaxValue, ResourceColor("Surface").A);
            Assert.AreEqual(byte.MaxValue, ResourceColor("Canvas").A);
            Palette.Apply(dark: true);
            Assert.AreEqual(byte.MaxValue, ResourceColor("Surface").A);
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public Task Settings_LoadErrorClearsAfterSuccessfulSave()
    {
        return UiTestRunner.RunAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            Palette.Apply(dark: false);
            File.WriteAllText(AppearancePath, "{ invalid json");
            var viewModel = new AppearanceSettingsViewModel(
                new AppearanceSettingsStore(AppearancePath));
            Assert.IsTrue(viewModel.HasError);
            Assert.AreEqual(
                Strings.Get("SettingsLoadFailed"),
                viewModel.ErrorMessage);
            Assert.IsFalse(
                viewModel.ErrorMessage!.Contains(
                    _testDirectory,
                    StringComparison.Ordinal));

            viewModel.SelectedTheme = "dark";
            viewModel.CornerIndex = 2;
            await viewModel.SaveCommand.ExecuteAsync(null);

            Assert.IsFalse(viewModel.HasError);
            Assert.IsNull(viewModel.ErrorMessage);
            var saved = new AppearanceSettingsStore(AppearancePath)
                .Load(AppearanceTheme.Light);
            Assert.AreEqual(AppearanceTheme.Dark, saved.Theme);
            Assert.AreEqual(2, saved.CornerIndex);
        });
    }

    [DataTestMethod]
    [DataRow(false, "light")]
    [DataRow(true, "dark")]
    public async Task WorkspaceSettings_RendersAndPreservesSession(
        bool dark,
        string themeName)
    {
        var screenshotDirectory = Path.Combine(
            FindRepositoryRoot(),
            "artifacts",
            "verify",
            "r13-appearance",
            "screenshots");
        var languageScreenshotDirectory = Path.Combine(
            FindRepositoryRoot(),
            "artifacts",
            "verify",
            "r15-language",
            "screenshots");
        var surfaceScreenshotDirectory = Path.Combine(
            FindRepositoryRoot(),
            "artifacts",
            "verify",
            "current-request-20261209",
            "settings-surface");
        Directory.CreateDirectory(screenshotDirectory);
        Directory.CreateDirectory(languageScreenshotDirectory);
        Directory.CreateDirectory(surfaceScreenshotDirectory);

        await UiTestRunner.RunAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
            Palette.Apply(dark);
            var appearance = new AppearanceSettingsViewModel(
                new AppearanceSettingsStore(AppearancePath));
            using var hostStore = new SqliteHostStore(
                Path.Combine(_testDirectory, "remote.db"));
            using var secretStore = new UiMemorySecretStore();
            using var hostLibrary = new HostLibraryService(
                hostStore,
                secretStore);
            var workspace = new WorkspaceViewModel(
                hostLibrary,
                new UiSshConnectionFactory(),
                appearanceSettings: appearance);
            var host = new HostProfile
            {
                Name = "appearance-test",
                Address = "192.0.2.90",
                Port = 22,
                Username = "operator",
                Protocol = ConnectionProtocol.Ssh,
                Tags = [],
                Notes = string.Empty
            };
            var session = new SshSessionTabViewModel(
                host,
                new UiSshConnectionFactory());
            workspace.AddSession(session);
            workspace.SelectedSession = session;
            var sessionId = session.SessionId;
            var window = new WorkspaceWindow(workspace)
            {
                Width = PrototypeWidth,
                Height = PrototypeHeight
            };
            var closed = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            window.Closed += (_, _) => closed.TrySetResult();

            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                workspace.ShowSettingsCommand.Execute(null);
                await WaitUntilAsync(
                    () => workspace.IsSettingsVisible &&
                          window.GetVisualDescendants()
                              .OfType<SettingsView>()
                              .Any(view => view.IsEffectivelyVisible),
                    "The settings page did not render.");
                await WaitUntilAsync(
                    () => window.GetVisualDescendants()
                        .OfType<RadioCards>()
                        .Any(control => control.Name == "ThemeChoices") &&
                          window.GetVisualDescendants()
                              .OfType<SettingsPage>()
                              .Any(control =>
                              control.Name == "SettingsPageHost"),
                    "The appearance controls did not render.");

                var settingsView = window.GetVisualDescendants()
                    .OfType<SettingsView>()
                    .Single(view => view.IsEffectivelyVisible);
                var themeChoices = FindNamed<RadioCards>(
                    window,
                    "ThemeChoices");
                var settingsPage = FindNamed<SettingsPage>(
                    window,
                    "SettingsPageHost");
                Assert.IsNull(settingsView.FindControl<TKCode.Arc.Slider>("TransparencySlider"));
                var languageChoices = FindNamed<RadioCards>(
                    window,
                    "LanguageChoices");
                Assert.AreEqual("设置", TitleOf(window));
                Assert.IsTrue(HasText(window, "外观"));
                Assert.IsTrue(HasText(window, "界面语言"));
                Assert.IsTrue(HasText(window, "跟随系统"));
                Assert.IsTrue(HasText(window, "简体中文"));
                Assert.IsTrue(HasText(window, "主题颜色"));
                Assert.IsFalse(HasText(window, "整体透明度"));
                Assert.AreEqual(
                    AppearancePreferences.SystemLanguage,
                    languageChoices.SelectedValue);
                Assert.AreEqual(
                    dark ? "dark" : "light",
                    themeChoices.SelectedValue);
                Assert.IsTrue(themeChoices.MinColumnWidth >= 160d);
                AssertLabelFits(themeChoices, "浅色");
                AssertLabelFits(themeChoices, "深色");
                Assert.AreEqual(1d, window.Opacity);
                Assert.AreEqual(WindowTransparencyLevel.None, window.TransparencyLevelHint.Single());
                Assert.AreEqual(
                    "appearance",
                    settingsPage.SelectedValue);
                Assert.AreEqual(
                    new CornerRadius(),
                    settingsPage.CornerRadius);
                AssertSettingsNavigationIsSolid(settingsPage);
                var navItems = settingsPage.GetVisualDescendants()
                    .OfType<SettingsPageNavItem>()
                    .ToArray();
                Assert.AreEqual(9, navItems.Length);
                Assert.IsTrue(navItems.All(item =>
                    item.IsEffectivelyVisible &&
                    item.Bounds.Width > 0.5));

                appearance.CornerIndex = 2;
                workspace.ShowSettingsCommand.Execute(null);
                Assert.AreEqual(2, appearance.CornerIndex);
                appearance.CornerIndex = 1;

                CaptureScreenshot(
                    window,
                    screenshotDirectory,
                    $"settings-{themeName}.png",
                    PrototypeWidth,
                    PrototypeHeight);
                CaptureScreenshot(
                    window,
                    surfaceScreenshotDirectory,
                    $"settings-surface-{themeName}.png",
                    PrototypeWidth,
                    PrototypeHeight);

                window.Width = MinimumWidth;
                window.Height = MinimumHeight;
                await WaitUntilAsync(
                    () =>
                        Math.Abs(
                            window.ClientSize.Width -
                            MinimumWidth) <= 0.5 &&
                        Math.Abs(
                            window.ClientSize.Height -
                            MinimumHeight) <= 0.5,
                    "The settings page did not reach 900x600.");
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(settingsView.IsEffectivelyVisible);
                Assert.IsTrue(themeChoices.IsEffectivelyVisible);
                AssertLabelFits(themeChoices, "浅色");
                AssertLabelFits(themeChoices, "深色");
                Assert.AreEqual(1d, window.Opacity);
                CaptureScreenshot(
                    window,
                    screenshotDirectory,
                    $"settings-minimum-{themeName}.png",
                    MinimumWidth,
                    MinimumHeight);

                appearance.SelectedLanguage =
                    AppearancePreferences.EnglishLanguage;
                await appearance.SaveCommand.ExecuteAsync(null);
                await WaitUntilAsync(
                    () => TitleOf(window) == "Settings" &&
                          HasText(window, "Language") &&
                          HasText(window, "Follow system") &&
                          HasText(window, "简体中文") &&
                          HasText(window, "Theme"),
                    "The settings page did not switch to English.");
                Dispatcher.UIThread.RunJobs();
                Assert.IsFalse(appearance.HasError);
                Assert.AreEqual("en", Strings.Culture.Name);
                Assert.AreEqual(
                    "en",
                    languageChoices.SelectedValue);
                AssertLabelFits(themeChoices, "Light");
                AssertLabelFits(themeChoices, "Dark");
                Assert.AreSame(session, workspace.Sessions.Single());
                Assert.AreEqual(
                    sessionId,
                    workspace.Sessions.Single().SessionId);
                CaptureScreenshot(
                    window,
                    languageScreenshotDirectory,
                    $"settings-english-minimum-{themeName}.png",
                    MinimumWidth,
                    MinimumHeight);

                appearance.DensityIndex = 1;
                await appearance.SaveCommand.ExecuteAsync(null);
                Assert.IsFalse(appearance.HasError);
                Assert.AreEqual(
                    1,
                    new AppearanceSettingsStore(AppearancePath)
                        .Load(AppearanceTheme.Light)
                        .DensityIndex);

                appearance.DensityIndex = 0;
                workspace.ShowHostsCommand.Execute(null);
                Dispatcher.UIThread.RunJobs();
                Assert.IsFalse(workspace.IsSettingsVisible);
                Assert.AreEqual(1, appearance.DensityIndex);

                workspace.SelectedSession = session;
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(workspace.IsSessionVisible);
                Assert.AreSame(session, workspace.Sessions.Single());
                Assert.AreEqual(sessionId, workspace.Sessions.Single().SessionId);
            }
            finally
            {
                await workspace.DisposeAsync();
                window.Close();
                await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    private string AppearancePath =>
        Path.Combine(_testDirectory, "appearance.json");

    private sealed class RecordingEventLogService(
        List<int> purgeDays,
        bool failPurge = false) : IEventLogService
    {
        public event EventHandler<EventLogWriteFailedEventArgs>? WriteFailed
        {
            add { }
            remove { }
        }

        public Task<IReadOnlyList<EventLogEntry>> QueryAsync(
            EventLogQuery query,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<IReadOnlyList<EventLogEntry>>([]);
        }

        public ValueTask<EventLogWriteResult> RecordAsync(
            EventLogDraft draft,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(EventLogWriteResult.Recorded);
        }

        public Task<int> PurgeExpiredAsync(
            int retentionDays,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            purgeDays.Add(retentionDays);
            if (failPurge)
            {
                throw new EventLogException(
                    EventLogError.StorageUnavailable,
                    "Event log cleanup failed.");
            }

            return Task.FromResult(0);
        }
    }

    private static Color ResourceColor(string key)
    {
        var brush = (ISolidColorBrush)Application.Current!
            .Resources[key]!;
        return brush.Color;
    }

    private static void AssertSettingsNavigationIsSolid(SettingsPage page)
    {
        var navigationKey = DesignTokens.SettingsPageTokens.Key(
            DesignTokens.SettingsPageTokenKind.NavBackground);
        Assert.AreEqual(
            ((ISolidColorBrush)Application.Current!.Resources["Panel"]!).Color,
            ((ISolidColorBrush)Application.Current.Resources[navigationKey]!).Color);

        var navigation = page.GetVisualDescendants()
            .OfType<Panel>()
            .Single(panel => panel.Name == "PART_NavHost");
        Assert.IsTrue(navigation.IsEffectivelyVisible);
        var widthKey = DesignTokens.SettingsPageTokens.Key(DesignTokens.SettingsPageTokenKind.NavWidth);
        Assert.AreEqual(216d, Application.Current.Resources[widthKey]);
        Assert.AreEqual(191d, navigation.Bounds.Width, 1d);
    }

    private static string? TitleOf(Visual root)
    {
        return FindNamed<SettingsPage>(
            root,
            "SettingsPageHost").Title;
    }

    private static bool HasText(Visual root, string text)
    {
        return root.GetVisualDescendants()
            .OfType<TextBlock>()
            .Any(block =>
                block.IsEffectivelyVisible &&
                block.Text == text);
    }

    private static void AssertLabelFits(Visual root, string label)
    {
        var blocks = root.GetVisualDescendants()
            .OfType<TextBlock>()
            .Where(block =>
                block.IsEffectivelyVisible &&
                block.Text == label)
            .ToArray();
        Assert.IsTrue(blocks.Length > 0, $"The label '{label}' is missing.");
        foreach (var block in blocks)
        {
            var typeface = new Typeface(
                block.FontFamily,
                block.FontStyle,
                block.FontWeight);
            var required = new FormattedText(
                label,
                CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                typeface,
                block.FontSize,
                block.Foreground ?? Brushes.Black).Width;
            Assert.IsTrue(
                block.Bounds.Width + 0.5 >= required,
                $"The label '{label}' is clipped to {block.Bounds.Width:0.##}px, but needs {required:0.##}px.");
        }
    }

    private static int FindRowContaining(FrameSnapshot snapshot, string text)
    {
        for (var index = 0; index < snapshot.Rows.Length; index++)
        {
            if (RowText(snapshot.Rows[index]).Contains(
                    text,
                    StringComparison.Ordinal))
            {
                return index;
            }
        }

        return -1;
    }

    private static string RowText(RowSnapshot row) =>
        string.Concat(row.Cells.Select(
            (_, column) => row.TextAt(column) ?? " "));

    private static ResolvedStyle StyleAt(RowSnapshot row, int column) =>
        row.Styles[TCell.StyleIndex(row.Cells[column])];

    private static T FindNamed<T>(Visual root, string name)
        where T : Control
    {
        return root.GetVisualDescendants()
            .OfType<T>()
            .Single(control => control.Name == name);
    }

    private static void CaptureScreenshot(
        Window window,
        string directory,
        string fileName,
        double expectedWidth,
        double expectedHeight)
    {
        Dispatcher.UIThread.RunJobs();
        using var frame = window.CaptureRenderedFrame();
        Assert.IsNotNull(
            frame,
            $"No rendered frame was captured for {fileName}.");
        Assert.AreEqual(
            (int)Math.Round(expectedWidth),
            frame.PixelSize.Width,
            $"{fileName} width");
        Assert.AreEqual(
            (int)Math.Round(expectedHeight),
            frame.PixelSize.Height,
            $"{fileName} height");

        var path = Path.Combine(directory, fileName);
        frame.Save(path);
        Assert.IsTrue(new FileInfo(path).Length > 1_024);
    }

    private static async Task WaitUntilAsync(
        Func<bool> condition,
        string failureMessage)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTimeOffset.UtcNow >= deadline)
            {
                Assert.Fail(failureMessage);
            }

            await Task.Delay(25);
        }
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            if (File.Exists(
                    Path.Combine(directory.FullName, "NestDeck.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new DirectoryNotFoundException(
            "Could not locate the repository root.");
    }
}
