using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Models.Settings;
using NestDeck.Platform;
using NestDeck.Resources;
using NestDeck.Styles;
using NestDeck.ViewModels.Settings;
using NestDeck.Views.Settings;
using TKCode.Arc;

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class StartupSettingsTests
{
    private static readonly string CtrlShiftK =
        string.Join('+', "Ctrl", "Shift", "K");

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
    public async Task Cleanup()
    {
        try
        {
            if (!Strings.Culture.Equals(_originalCulture))
            {
                await UiTestRunner.RunAsync(() =>
                {
                    Strings.UseCulture(_originalCulture);
                    return Task.CompletedTask;
                });
            }
        }
        finally
        {
            if (Directory.Exists(_testDirectory))
            {
                Directory.Delete(_testDirectory, recursive: true);
            }
        }
    }

    [TestMethod]
    public void Shortcut_ParsesCanonicalTextAndRejectsIncompleteValues()
    {
        var shortcut = LauncherShortcut.Parse("control+shift+k");
        Assert.AreEqual(
            LauncherShortcutModifiers.Control |
            LauncherShortcutModifiers.Shift,
            shortcut.Modifiers);
        Assert.AreEqual(LauncherShortcutKey.K, shortcut.PrimaryKey);
        Assert.AreEqual(CtrlShiftK, shortcut.Text);
        Assert.AreEqual(
            LauncherShortcut.PlatformDefault,
            LauncherShortcut.Parse("Alt+M"));

        Assert.ThrowsExactly<InvalidDataException>(
            () => LauncherShortcut.Parse("M"));
        Assert.ThrowsExactly<InvalidDataException>(
            () => LauncherShortcut.Parse("Ctrl+Ctrl+M"));
        Assert.ThrowsExactly<InvalidDataException>(
            () => LauncherShortcut.Parse("Ctrl+Hyper+M"));
        Assert.ThrowsExactly<InvalidDataException>(
            () => LauncherShortcut.Parse("Ctrl+99"));
        Assert.ThrowsExactly<InvalidDataException>(
            () => LauncherShortcut.Parse(string.Empty));
    }

    [TestMethod]
    public void Shortcut_TryCreateFormatsCurrentAvaloniaInput()
    {
        Assert.IsTrue(LauncherShortcut.TryCreate(
            Key.K,
            KeyModifiers.Control | KeyModifiers.Shift,
            out var shortcut));
        Assert.AreEqual(CtrlShiftK, shortcut.Text);
        Assert.IsFalse(LauncherShortcut.TryCreate(
            Key.LeftAlt,
            KeyModifiers.Alt,
            out _));
        Assert.IsFalse(LauncherShortcut.TryCreate(
            Key.K,
            KeyModifiers.None,
            out _));
        Assert.IsFalse(LauncherShortcut.TryCreate(
            (Key)int.MaxValue,
            KeyModifiers.Control,
            out _));
    }

    [TestMethod]
    public async Task AppearanceSettings_PreserveLegacyDefaultAndRoundTripShortcut()
    {
        var path = Path.Combine(_testDirectory, "appearance.json");
        var store = new AppearanceSettingsStore(path);
        File.WriteAllText(
            path,
            """
            {
              "version": 1,
              "theme": "light",
              "transparency": null
            }
            """);

        Assert.IsNull(
            store.Load(AppearanceTheme.Light).QuickLauncherShortcut);

        var saved = new AppearancePreferences(
            AppearancePreferences.CurrentVersion,
            AppearanceTheme.Light,
            QuickLauncherShortcut: "Ctrl+Alt+F8");
        await store.SaveAsync(saved);

        Assert.AreEqual(
            "Ctrl+Alt+F8",
            store.Load(AppearanceTheme.Light).QuickLauncherShortcut);
        using var document = JsonDocument.Parse(
            await File.ReadAllTextAsync(path));
        Assert.AreEqual(
            "Ctrl+Alt+F8",
            document.RootElement
                .GetProperty("quickLauncherShortcut")
                .GetString());
    }

    [TestMethod]
    public void LaunchAtLogin_ReadsAndWritesActualEntryState()
    {
        var entry = new FakeStartupEntryStore();
        var executable = Path.Combine(_testDirectory, "NestDeck.exe");
        var service = new LaunchAtLoginService(
            entry,
            executable,
            LaunchAtLoginService.FormatWindowsCommand);

        Assert.AreEqual(
            LaunchAtLoginState.NotRegistered,
            service.Read().State);

        var enabled = service.SetEnabled(true);
        Assert.AreEqual(LaunchAtLoginState.Enabled, enabled.State);
        Assert.AreEqual(
            $"\"{Path.GetFullPath(executable)}\" --start-hidden",
            entry.WrittenCommand);

        entry.DisabledBySystem = true;
        Assert.AreEqual(
            LaunchAtLoginState.DisabledBySystem,
            service.Read().State);

        var disabled = service.SetEnabled(false);
        Assert.AreEqual(
            LaunchAtLoginState.NotRegistered,
            disabled.State);
        Assert.AreEqual(1, entry.DeleteCount);
    }

    [TestMethod]
    public void LaunchAtLogin_WriteFailureDoesNotPretendSuccess()
    {
        var entry = new FakeStartupEntryStore
        {
            ThrowOnWrite = true
        };
        var service = new LaunchAtLoginService(
            entry,
            Path.Combine(_testDirectory, "NestDeck.exe"),
            LaunchAtLoginService.FormatWindowsCommand);

        var result = service.SetEnabled(true);

        Assert.AreEqual(LaunchAtLoginState.NotRegistered, result.State);
        Assert.IsNotNull(result.Detail);
    }

    [TestMethod]
    public void StartupEntryFormattingQuotesPathsAndEscapesDesktopFields()
    {
        var executable = Path.Combine(
            _testDirectory,
            "NestDeck user",
            "NestDeck.exe");
        var fullPath = Path.GetFullPath(executable);

        Assert.AreEqual(
            $"\"{fullPath}\" --start-hidden",
            LaunchAtLoginService.FormatWindowsCommand(executable));
        Assert.AreEqual(
            $"\"{fullPath.Replace("\\", "\\\\\\\\", StringComparison.Ordinal)}\" --start-hidden",
            LaunchAtLoginService.FormatDesktopExec(executable));
    }

    [TestMethod]
    public void LaunchAtLogin_UpgradesEnabledLegacyEntryAndPreservesDisabledEntry()
    {
        var entry = new FakeStartupEntryStore();
        var executable = Path.Combine(_testDirectory, "NestDeck.exe");
        var legacy = $"\"{Path.GetFullPath(executable)}\"";
        var service = new LaunchAtLoginService(entry, executable, LaunchAtLoginService.FormatWindowsCommand);
        entry.Write(legacy);

        Assert.AreEqual(LaunchAtLoginState.Enabled, service.Read().State);
        Assert.AreEqual(LaunchAtLoginService.FormatWindowsCommand(executable), entry.WrittenCommand);

        entry.Write(legacy);
        entry.DisabledBySystem = true;
        Assert.AreEqual(LaunchAtLoginState.DisabledBySystem, service.Read().State);
        Assert.AreEqual(legacy, entry.WrittenCommand);
    }

    [TestMethod]
    [DataRow("Remote-win-x64.exe", "NestDeck-win-x64.exe", true)]
    [DataRow("Remote-win-arm64.exe", "NestDeck-win-arm64.exe", true)]
    [DataRow("Other/Remote-win-x64.exe", "NestDeck-win-x64.exe", false)]
    [DataRow("Remote-win-arm64.exe", "NestDeck-win-x64.exe", false)]
    [DataRow("Apps 100%/Remote-linux-arm64", "Apps 100%/NestDeck-linux-arm64", true)]
    [DataRow("/opt/remote/Remote-linux-x64", "/opt/nestdeck/NestDeck-linux-x64", true)]
    [DataRow("/opt/remote/Remote-linux-x64", "Apps/NestDeck-linux-x64", false)]
    public void LaunchAtLogin_MigratesOnlyEnabledCommandsForThisInstallation(
        string previous, string current, bool shouldMigrate)
    {
        Func<string, string> format = current.EndsWith(".exe", StringComparison.Ordinal)
            ? LaunchAtLoginService.FormatWindowsCommand
            : LaunchAtLoginService.FormatDesktopExec;
        var executable = Path.GetFullPath(current);
        var legacy = format(previous);
        var entry = new FakeStartupEntryStore { DisabledBySystem = true };
        var service = new LaunchAtLoginService(entry, executable, format);
        entry.Write(legacy);

        Assert.AreEqual(LaunchAtLoginState.DisabledBySystem, service.Read().State);
        Assert.AreEqual(legacy, entry.WrittenCommand);

        entry.DisabledBySystem = false;
        var expected = shouldMigrate ? LaunchAtLoginState.Enabled : LaunchAtLoginState.NotRegistered;
        Assert.AreEqual(expected, service.Read().State);
        Assert.AreEqual(shouldMigrate ? format(executable) : legacy, entry.WrittenCommand);
        entry.ThrowOnWrite = true;
        Assert.AreEqual(expected, service.Read().State);
    }

    [TestMethod]
    public void LaunchAtLogin_LegacyUpgradeFailureReportsActualState()
    {
        var entry = new FakeStartupEntryStore();
        var executable = Path.Combine(_testDirectory, "NestDeck.exe");
        var legacy = $"\"{Path.GetFullPath(executable)}\"";
        entry.Write(legacy);
        entry.ThrowOnWrite = true;
        var service = new LaunchAtLoginService(entry, executable, LaunchAtLoginService.FormatWindowsCommand);

        var status = service.Read();

        Assert.AreEqual(LaunchAtLoginState.Unavailable, status.State);
        Assert.IsNotNull(status.Detail);
        Assert.AreEqual(legacy, entry.WrittenCommand);
    }

    [TestMethod]
    public void LinuxStartupEntry_UpgradesLegacyCommandWithoutEnablingHiddenEntry()
    {
        var entryPath = Path.Combine(_testDirectory, "autostart", "Remote.desktop");
        var executable = Path.Combine(_testDirectory, "NestDeck app");
        var command = LaunchAtLoginService.FormatDesktopExec(executable);
        var legacy = command[..^(" " + LaunchAtLoginService.HiddenStartupArgument).Length];
        var store = new LinuxStartupEntryStore(entryPath);
        store.Write(legacy);
        var service = new LaunchAtLoginService(store, executable, LaunchAtLoginService.FormatDesktopExec);

        Assert.AreEqual(LaunchAtLoginState.Enabled, service.Read().State);
        Assert.AreEqual(command, store.Read().Command);

        store.Write(legacy);
        File.WriteAllLines(entryPath, File.ReadAllLines(entryPath).Select(line =>
            line == "Hidden=false" ? "Hidden=true" : line));
        Assert.AreEqual(LaunchAtLoginState.DisabledBySystem, service.Read().State);
        Assert.AreEqual(legacy, store.Read().Command);
        Assert.AreEqual(StartupApprovalState.Disabled, store.Read().Approval);
    }

    [TestMethod]
    public void LinuxStartupEntry_RoundTripsEncodedExecOnDisk()
    {
        var entryPath = Path.Combine(_testDirectory, "autostart", "Remote.desktop");
        var executable = Path.Combine(
            _testDirectory,
            OperatingSystem.IsWindows()
                ? "NestDeck $name ` 100%.exe"
                : "NestDeck \"$name`\\tool\t100%");
        var directory = _testDirectory.Replace("\\", "\\\\\\\\", StringComparison.Ordinal);
        var separator = OperatingSystem.IsWindows() ? """\\\\""" : "/";
        var expectedName = OperatingSystem.IsWindows()
            ? """NestDeck \\$name \\` 100%%.exe"""
            : """NestDeck \\"\\$name\\`\\\\tool\t100%%""";
        var expectedExec = $"\"{directory}{separator}{expectedName}\" --start-hidden";
        var service = new LaunchAtLoginService(
            new LinuxStartupEntryStore(entryPath), executable, LaunchAtLoginService.FormatDesktopExec);

        Assert.AreEqual(LaunchAtLoginState.NotRegistered, service.Read().State);
        Assert.AreEqual(LaunchAtLoginState.Enabled, service.SetEnabled(true).State);
        Assert.AreEqual(LaunchAtLoginState.Enabled, service.SetEnabled(true).State);
        var written = File.ReadAllLines(entryPath);
        Assert.IsTrue(written.Contains("Exec=" + expectedExec, StringComparer.Ordinal));
        CollectionAssert.AreEqual(new[] { entryPath }, Directory.GetFiles(Path.GetDirectoryName(entryPath)!));

        var reopened = new LaunchAtLoginService(
            new LinuxStartupEntryStore(entryPath), executable, LaunchAtLoginService.FormatDesktopExec);
        Assert.AreEqual(LaunchAtLoginState.Enabled, reopened.Read().State);
        File.WriteAllLines(entryPath, written.Select(line => line == "Hidden=false" ? "Hidden=true" : line));
        Assert.AreEqual(LaunchAtLoginState.DisabledBySystem, reopened.Read().State);
        Assert.AreEqual(LaunchAtLoginState.NotRegistered, reopened.SetEnabled(false).State);
        Assert.IsFalse(File.Exists(entryPath));
    }

    [TestMethod]
    public Task Hotkey_PrepareCommitSwitchesActiveRegistration()
    {
        return UiTestRunner.RunAsync(() =>
        {
            var registrar = new FakeHotkeyRegistrar();
            var window = new Window();
            using var service = new LauncherHotkeyService(registrar, true);
            service.Attach(window);
            service.ApplySaved("Alt+M");

            using var preparation = service.PrepareChange("Ctrl+K");

            Assert.IsTrue(preparation.IsSuccess);
            Assert.IsTrue(registrar.IsRegistered(2, "Ctrl+K"));
            Assert.AreEqual("Alt+M", service.State.Shortcut);

            preparation.Commit();

            Assert.IsTrue(registrar.WasUnregistered(1));
            Assert.IsTrue(registrar.IsRegistered(2, "Ctrl+K"));
            Assert.AreEqual("Ctrl+K", service.State.Shortcut);
            Assert.AreEqual(
                LauncherShortcut.Parse("Ctrl+K"),
                service.ActiveShortcut);
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public Task Hotkey_ConflictKeepsPreviousRegistration()
    {
        return UiTestRunner.RunAsync(() =>
        {
            var registrar = new FakeHotkeyRegistrar
            {
                RejectedShortcut = "Ctrl+K"
            };
            var window = new Window();
            using var service = new LauncherHotkeyService(registrar, true);
            service.Attach(window);
            service.ApplySaved("Alt+M");

            using var preparation = service.PrepareChange("Ctrl+K");

            Assert.IsFalse(preparation.IsSuccess);
            Assert.AreEqual(
                LauncherHotkeyFailure.Conflict,
                preparation.Failure);
            Assert.IsTrue(registrar.IsRegistered(1, "Alt+M"));
            Assert.AreEqual("Alt+M", service.State.Shortcut);
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public Task Hotkey_CaptureKeepsRegistrationAndSuppressesActivation()
    {
        return UiTestRunner.RunAsync(() =>
        {
            var registrar = new FakeHotkeyRegistrar();
            var window = new Window();
            using var service = new LauncherHotkeyService(registrar, true);
            service.Attach(window);
            service.ApplySaved("Alt+M");
            var activated = 0;
            service.Activated += (_, _) => activated++;

            service.BeginCapture();
            Assert.IsTrue(registrar.IsRegistered(1, "Alt+M"));
            Assert.IsFalse(registrar.WasUnregistered(1));
            registrar.Press(1);
            Assert.AreEqual(0, activated);

            service.EndCapture();
            Assert.IsTrue(registrar.IsRegistered(1, "Alt+M"));
            registrar.Press(1);
            Assert.AreEqual(1, activated);
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public Task Hotkey_DisposeMarshalsUnregistrationToRegistrationThread()
    {
        return UiTestRunner.RunAsync(async () =>
        {
            var registrar = new FakeHotkeyRegistrar();
            var window = new Window();
            var service = new LauncherHotkeyService(
                registrar,
                isWindows: true);
            service.Attach(window);
            service.ApplySaved("Alt+M");
            var registrationThreadId =
                registrar.RegistrationThreadId;

            await Task.Run(service.Dispose);

            Assert.IsNotNull(registrationThreadId);
            Assert.AreEqual(
                registrationThreadId,
                registrar.UnregistrationThreadId);
            Assert.IsTrue(registrar.WasUnregistered(1));
        });
    }

    [TestMethod]
    public Task Hotkey_UnregisterFailureKeepsOldRegistrationAndClearsCandidate()
    {
        return UiTestRunner.RunAsync(() =>
        {
            var registrar = new FakeHotkeyRegistrar
            {
                RejectedUnregisterId = 1
            };
            var window = new Window();
            using var service = new LauncherHotkeyService(registrar, true);
            service.Attach(window);
            service.ApplySaved("Alt+M");
            var activated = 0;
            service.Activated += (_, _) => activated++;

            using var preparation = service.PrepareChange("Ctrl+K");
            Assert.IsTrue(preparation.IsSuccess);

            Assert.IsFalse(preparation.Commit());
            Assert.AreEqual(
                LauncherHotkeyFailure.UnregisterFailed,
                preparation.CommitFailure);
            Assert.IsTrue(registrar.IsRegistered(1, "Alt+M"));
            Assert.IsFalse(registrar.IsRegistered(2, "Ctrl+K"));
            Assert.AreEqual(
                LauncherHotkeyFailure.UnregisterFailed,
                service.State.Failure);
            Assert.IsFalse(service.State.IsAvailable);
            Assert.AreEqual(
                LauncherShortcut.Parse("Alt+M"),
                service.ActiveShortcut);
            registrar.Press(1);
            Assert.AreEqual(1, activated);
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public Task Hotkey_UnregisterAndCandidateCleanupFailureKeepsBothRegistrations()
    {
        return UiTestRunner.RunAsync(() =>
        {
            var registrar = new FakeHotkeyRegistrar();
            registrar.RejectedUnregisterIds.Add(1);
            registrar.RejectedUnregisterIds.Add(2);
            var window = new Window();
            using var service = new LauncherHotkeyService(registrar, true);
            service.Attach(window);
            service.ApplySaved("Alt+M");

            using var preparation = service.PrepareChange("Ctrl+K");
            Assert.IsTrue(preparation.IsSuccess);

            Assert.IsFalse(preparation.Commit());
            Assert.AreEqual(
                LauncherHotkeyFailure.UnregisterFailed,
                preparation.CommitFailure);
            Assert.IsTrue(registrar.IsRegistered(1, "Alt+M"));
            Assert.IsTrue(registrar.IsRegistered(2, "Ctrl+K"));
            Assert.AreEqual(
                LauncherHotkeyFailure.UnregisterFailed,
                service.State.Failure);
            StringAssert.Contains(
                service.State.Detail,
                "Candidate cleanup failed");
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public Task ViewModel_SaveShortcutPersistsOnlyAfterRegistrationSucceeds()
    {
        return UiTestRunner.RunAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            Palette.Apply(dark: false);
            var store = new AppearanceSettingsStore(AppearancePath);
            var launch = new FakeLaunchAtLoginService();
            var hotkey = new FakeLauncherHotkeyService();
            var viewModel = new AppearanceSettingsViewModel(
                store,
                launch,
                hotkey);
            viewModel.BeginEdit();

            viewModel.SetShortcutKey(
                Key.K,
                KeyModifiers.Control | KeyModifiers.Shift);
            await viewModel.SaveCommand.ExecuteAsync(null);

            Assert.IsFalse(viewModel.HasError);
            Assert.IsFalse(viewModel.HasShortcutError);
            Assert.AreEqual(CtrlShiftK, hotkey.State.Shortcut);
            Assert.IsTrue(hotkey.CommitCalled);
            Assert.AreEqual(
                CtrlShiftK,
                store.Load(AppearanceTheme.Light).QuickLauncherShortcut);
        });
    }

    [TestMethod]
    public Task ViewModel_ShortcutConflictRestoresSavedFieldsAndKeepsOldHotkey()
    {
        return UiTestRunner.RunAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            Palette.Apply(dark: false);
            var store = new AppearanceSettingsStore(AppearancePath);
            await store.SaveAsync(new AppearancePreferences(
                AppearancePreferences.CurrentVersion,
                AppearanceTheme.Light));
            var launch = new FakeLaunchAtLoginService();
            var hotkey = new FakeLauncherHotkeyService
            {
                PrepareFailure = LauncherHotkeyFailure.Conflict
            };
            var viewModel = new AppearanceSettingsViewModel(
                store,
                launch,
                hotkey);
            viewModel.BeginEdit();
            viewModel.SelectedTheme = "dark";
            viewModel.SetShortcutKey(Key.K, KeyModifiers.Control);

            await viewModel.SaveCommand.ExecuteAsync(null);

            Assert.AreEqual(
                Strings.Get("SettingsShortcutConflict"),
                viewModel.ShortcutStatusText);
            Assert.IsTrue(viewModel.HasShortcutError);
            Assert.AreEqual("light", viewModel.SelectedTheme);
            Assert.AreEqual("Alt+M", viewModel.ShortcutDraft);
            Assert.AreEqual("Alt+M", hotkey.State.Shortcut);
            Assert.AreEqual(
                AppearanceTheme.Light,
                store.Load(AppearanceTheme.Light).Theme);
            Assert.IsFalse(hotkey.CommitCalled);
        });
    }

    [TestMethod]
    public Task ViewModel_SaveFailureCancelsPreparedShortcut()
    {
        return UiTestRunner.RunAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            Palette.Apply(dark: false);
            var store = new AppearanceSettingsStore(AppearancePath);
            await store.SaveAsync(new AppearancePreferences(
                AppearancePreferences.CurrentVersion,
                AppearanceTheme.Light));
            var launch = new FakeLaunchAtLoginService();
            var hotkey = new FakeLauncherHotkeyService();
            var viewModel = new AppearanceSettingsViewModel(
                store,
                launch,
                hotkey);
            viewModel.BeginEdit();
            viewModel.SetShortcutKey(Key.K, KeyModifiers.Control);
            using (var locked = new FileStream(
                       AppearancePath,
                       FileMode.Open,
                       FileAccess.Read,
                       FileShare.None))
            {
                await viewModel.SaveCommand.ExecuteAsync(null);
            }

            Assert.IsTrue(viewModel.HasError);
            Assert.AreEqual(
                Strings.Get("SettingsSaveFailed"),
                viewModel.ErrorMessage);
            Assert.AreEqual("Alt+M", viewModel.ShortcutDraft);
            Assert.AreEqual("Alt+M", hotkey.State.Shortcut);
            Assert.IsTrue(hotkey.CancelCalled);
            Assert.IsFalse(hotkey.CommitCalled);
            Assert.AreEqual(
                AppearanceTheme.Light,
                store.Load(AppearanceTheme.Light).Theme);
        });
    }

    [TestMethod]
    public Task ViewModel_CommitFailureRestoresSavedShortcutAndTheme()
    {
        return UiTestRunner.RunAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            Palette.Apply(dark: false);
            var store = new AppearanceSettingsStore(AppearancePath);
            await store.SaveAsync(new AppearancePreferences(
                AppearancePreferences.CurrentVersion,
                AppearanceTheme.Light));
            var hotkey = new FakeLauncherHotkeyService
            {
                CommitSucceeds = false
            };
            var viewModel = new AppearanceSettingsViewModel(
                store,
                new FakeLaunchAtLoginService(),
                hotkey);
            viewModel.BeginEdit();
            viewModel.SelectedTheme = "dark";
            viewModel.SetShortcutKey(Key.K, KeyModifiers.Control);

            await viewModel.SaveCommand.ExecuteAsync(null);

            Assert.IsTrue(viewModel.HasShortcutError);
            Assert.AreEqual(
                Strings.Get("SettingsShortcutRegistrationFailed"),
                viewModel.ShortcutStatusText);
            Assert.AreEqual("light", viewModel.SelectedTheme);
            Assert.AreEqual("Alt+M", viewModel.ShortcutDraft);
            Assert.IsTrue(hotkey.CommitCalled);
            var saved = store.Load(AppearanceTheme.Light);
            Assert.AreEqual(AppearanceTheme.Light, saved.Theme);
            Assert.IsNull(saved.QuickLauncherShortcut);
        });
    }

    [TestMethod]
    public Task ViewModel_CommitFailureWithRollbackWriteFailureReportsPersistenceUncertain()
    {
        return UiTestRunner.RunAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            Palette.Apply(dark: false);
            var store = new FakeAppearanceSettingsStore(
                new AppearancePreferences(
                    AppearancePreferences.CurrentVersion,
                    AppearanceTheme.Light))
            {
                FailOnSaveNumber = 2
            };
            var hotkey = new FakeLauncherHotkeyService
            {
                CommitSucceeds = false
            };
            var viewModel = new AppearanceSettingsViewModel(
                store,
                new FakeLaunchAtLoginService(),
                hotkey);
            viewModel.BeginEdit();
            viewModel.SelectedTheme = "dark";
            viewModel.SetShortcutKey(Key.K, KeyModifiers.Control);

            await viewModel.SaveCommand.ExecuteAsync(null);

            Assert.AreEqual(2, store.SaveCount);
            Assert.IsTrue(viewModel.HasShortcutError);
            Assert.AreEqual(
                Strings.Get("SettingsShortcutPersistenceUncertain"),
                viewModel.ShortcutStatusText);
            Assert.AreEqual("light", viewModel.SelectedTheme);
            Assert.AreEqual("Alt+M", viewModel.ShortcutDraft);
            Assert.AreEqual("dark", store.LastSaved?.Theme.ToString().ToLowerInvariant());
        });
    }

    [TestMethod]
    public Task ViewModel_LaunchAtLoginWriteFailureShowsErrorAndReadback()
    {
        return UiTestRunner.RunAsync(() =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            var entry = new FakeStartupEntryStore
            {
                ThrowOnWrite = true
            };
            var launch = new LaunchAtLoginService(
                entry,
                Path.Combine(_testDirectory, "NestDeck.exe"),
                LaunchAtLoginService.FormatWindowsCommand);
            var viewModel = new AppearanceSettingsViewModel(
                new AppearanceSettingsStore(AppearancePath),
                launch,
                new FakeLauncherHotkeyService());

            viewModel.IsLaunchAtLoginChecked = true;

            Assert.IsFalse(viewModel.IsLaunchAtLoginChecked);
            Assert.IsTrue(viewModel.HasLaunchAtLoginError);
            Assert.AreEqual(
                Strings.Get("SettingsLaunchAtLoginUpdateFailed"),
                viewModel.LaunchAtLoginStatusText);
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public Task ViewModel_LaunchAtLoginEnabledReadbackWithDetailStillShowsError()
    {
        return UiTestRunner.RunAsync(() =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            var launch = new FakeLaunchAtLoginService
            {
                SetStatus = new LaunchAtLoginStatus(
                    LaunchAtLoginState.Enabled,
                    "write failed after readback")
            };
            var viewModel = new AppearanceSettingsViewModel(
                new AppearanceSettingsStore(AppearancePath),
                launch,
                new FakeLauncherHotkeyService());

            viewModel.IsLaunchAtLoginChecked = true;

            Assert.IsTrue(viewModel.IsLaunchAtLoginChecked);
            Assert.IsTrue(viewModel.HasLaunchAtLoginError);
            Assert.AreEqual(
                Strings.Get("SettingsLaunchAtLoginUpdateFailed"),
                viewModel.LaunchAtLoginStatusText);
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public Task ViewModel_LaunchAtLoginReflectsActualServiceState()
    {
        return UiTestRunner.RunAsync(() =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            var launch = new FakeLaunchAtLoginService();
            var hotkey = new FakeLauncherHotkeyService();
            var viewModel = new AppearanceSettingsViewModel(
                new AppearanceSettingsStore(AppearancePath),
                launch,
                hotkey);

            Assert.IsFalse(viewModel.IsLaunchAtLoginChecked);
            viewModel.IsLaunchAtLoginChecked = true;
            Assert.AreEqual(1, launch.SetCount);
            Assert.IsTrue(launch.LastRequested);
            Assert.IsTrue(viewModel.IsLaunchAtLoginChecked);
            Assert.AreEqual(
                Strings.Get("SettingsLaunchAtLoginEnabled"),
                viewModel.LaunchAtLoginStatusText);

            launch.SetStatus = new LaunchAtLoginStatus(
                LaunchAtLoginState.DisabledBySystem);
            viewModel.IsLaunchAtLoginChecked = false;

            Assert.IsFalse(viewModel.IsLaunchAtLoginChecked);
            Assert.IsTrue(viewModel.HasLaunchAtLoginError);
            Assert.AreEqual(
                Strings.Get("SettingsLaunchAtLoginDisabledBySystem"),
                viewModel.LaunchAtLoginStatusText);
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public Task SettingsView_ShowsStartupControlsAtMinimumSize()
    {
        return UiTestRunner.RunAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            Palette.Apply(dark: false);
            var viewModel = new AppearanceSettingsViewModel(
                new AppearanceSettingsStore(AppearancePath),
                new FakeLaunchAtLoginService(),
                new FakeLauncherHotkeyService());
            var view = new SettingsView
            {
                DataContext = viewModel
            };
            var window = new Window
            {
                Width = 900,
                Height = 600,
                Content = view
            };
            var closed = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            window.Closed += (_, _) => closed.TrySetResult();

            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();

                var page = view.FindControl<SettingsPage>("SettingsPageHost")!;
                Assert.IsTrue(page.Select(view.FindControl<SettingsSection>("ShortcutsSection")!));
                Dispatcher.UIThread.RunJobs();
                var shortcut = FindNamed<Input>(
                    window,
                    "ShortcutInput");
                var reset = FindNamed<TKCode.Arc.Button>(
                    window,
                    "ShortcutResetButton");
                Assert.AreEqual("Alt+M", shortcut.Text);
                Assert.IsTrue(reset.IsEffectivelyVisible);
                Assert.IsTrue(HasText(window, "Quick launcher shortcut"));
                Assert.IsTrue(page.Select(view.FindControl<SettingsSection>("ConnectionSection")!));
                Dispatcher.UIThread.RunJobs();
                var launch = FindNamed<Switch>(
                    window,
                    "LaunchAtLoginSwitch");
                Assert.IsTrue(launch.IsEffectivelyVisible);
                Assert.IsTrue(HasText(window, "Startup and appearance"));
                Assert.IsTrue(HasText(window, "Start when I sign in"));
            }
            finally
            {
                window.Close();
                await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
        });
    }

    private string AppearancePath =>
        Path.Combine(_testDirectory, "appearance.json");

    private static bool HasText(Visual root, string text)
    {
        return root.GetVisualDescendants()
            .OfType<TextBlock>()
            .Any(block =>
                block.IsEffectivelyVisible &&
                block.Text == text);
    }

    private static T FindNamed<T>(Visual root, string name)
        where T : Control
    {
        return root.GetVisualDescendants()
            .OfType<T>()
            .Single(control => control.Name == name);
    }

    private sealed class FakeStartupEntryStore : IStartupEntryStore
    {
        public bool ThrowOnWrite { get; set; }

        public bool DisabledBySystem { get; set; }

        public string? WrittenCommand { get; private set; }

        public int DeleteCount { get; private set; }

        public StartupEntry Read()
        {
            return WrittenCommand is null
                ? new StartupEntry(
                    false,
                    StartupApprovalState.NotSet,
                    null)
                : new StartupEntry(
                    true,
                    DisabledBySystem
                        ? StartupApprovalState.Disabled
                        : StartupApprovalState.Enabled,
                    WrittenCommand);
        }

        public void Write(string command)
        {
            if (ThrowOnWrite)
            {
                throw new UnauthorizedAccessException("write denied");
            }

            WrittenCommand = command;
        }

        public void Delete()
        {
            DeleteCount++;
            WrittenCommand = null;
        }
    }

    private sealed class FakeAppearanceSettingsStore
        : IAppearanceSettingsStore
    {
        public FakeAppearanceSettingsStore(
            AppearancePreferences saved)
        {
            LastSaved = saved;
        }

        public int SaveCount { get; private set; }

        public int FailOnSaveNumber { get; set; }

        public AppearancePreferences? LastSaved { get; private set; }

        public AppearancePreferences Load(AppearanceTheme fallbackTheme)
        {
            return LastSaved!;
        }

        public Task SaveAsync(
            AppearancePreferences preferences,
            CancellationToken cancellationToken = default)
        {
            SaveCount++;
            if (SaveCount == FailOnSaveNumber)
            {
                throw new IOException("rollback write denied");
            }

            LastSaved = preferences;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeLaunchAtLoginService
        : ILaunchAtLoginService
    {
        public LaunchAtLoginStatus ReadStatus { get; set; } = new(
            LaunchAtLoginState.NotRegistered);

        public LaunchAtLoginStatus SetStatus { get; set; } = new(
            LaunchAtLoginState.Enabled);

        public int SetCount { get; private set; }

        public bool LastRequested { get; private set; }

        public LaunchAtLoginStatus Read()
        {
            return ReadStatus;
        }

        public LaunchAtLoginStatus SetEnabled(bool enabled)
        {
            SetCount++;
            LastRequested = enabled;
            ReadStatus = SetStatus.State == LaunchAtLoginState.Enabled &&
                !enabled
                ? new LaunchAtLoginStatus(LaunchAtLoginState.NotRegistered)
                : SetStatus;
            return ReadStatus;
        }
    }

    private sealed class FakeLauncherHotkeyService
        : ILauncherHotkeyService
    {
        public bool IsGlobal => true;

        public LauncherHotkeyState State { get; private set; } = new(
            true,
            LauncherShortcut.PlatformDefault.Text);

        public LauncherShortcut? ActiveShortcut { get; private set; } =
            LauncherShortcut.PlatformDefault;

        public LauncherHotkeyFailure PrepareFailure { get; set; }

        public bool CommitCalled { get; private set; }

        public bool CancelCalled { get; private set; }

        public bool CommitSucceeds { get; set; } = true;

        public event EventHandler? Activated
        {
            add { }
            remove { }
        }

        public event EventHandler? StateChanged;

        public void Attach(Window window)
        {
        }

        public void ApplySaved(string shortcut)
        {
            var parsed = LauncherShortcut.Parse(shortcut);
            State = new LauncherHotkeyState(
                true,
                parsed.Text);
            ActiveShortcut = parsed;
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        public bool MatchesForegroundShortcut(
            Key key,
            KeyModifiers modifiers,
            bool isComposing)
        {
            return LauncherShortcut.Parse(State.Shortcut)
                .Matches(key, modifiers, isComposing);
        }

        public LauncherHotkeyPreparation PrepareChange(string shortcut)
        {
            if (PrepareFailure != LauncherHotkeyFailure.None)
            {
                return new LauncherHotkeyPreparation(
                    static () => { },
                    static () => { },
                    PrepareFailure);
            }

            var parsed = LauncherShortcut.Parse(shortcut);
            return new LauncherHotkeyPreparation(
                () =>
                {
                    CommitCalled = true;
                    if (!CommitSucceeds)
                    {
                        State = new LauncherHotkeyState(
                            false,
                            LauncherShortcut.PlatformDefault.Text,
                            LauncherHotkeyFailure.UnregisterFailed);
                        StateChanged?.Invoke(this, EventArgs.Empty);
                        return LauncherHotkeyFailure.UnregisterFailed;
                    }

                    State = new LauncherHotkeyState(true, parsed.Text);
                    ActiveShortcut = parsed;
                    StateChanged?.Invoke(this, EventArgs.Empty);
                    return LauncherHotkeyFailure.None;
                },
                () => CancelCalled = true);
        }

        public void BeginCapture()
        {
        }

        public void EndCapture()
        {
        }

        public void Dispose()
        {
        }
    }
}
