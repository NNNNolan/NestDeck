using System.Globalization;
using Avalonia.Interactivity;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Hosts;
using NestDeck.Core.Security;
using NestDeck.ViewModels.Sessions;
using NestDeck.Platform;
using NestDeck.Resources;
using NestDeck.ViewModels.Settings;
using NestDeck.ViewModels.Workspace;
using NestDeck.Views.Settings;
using NestDeck.Views.Workspace;
using Arc = TKCode.Arc;

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class CloseBehaviorUiTests
{
    private CultureInfo _originalCulture = null!;

    [TestInitialize]
    public void Initialize()
    {
        _originalCulture = Strings.Culture;
    }

    [TestCleanup]
    public async Task Cleanup()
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

    [TestMethod]
    public async Task NoTabs_Hide_RestoresSameWorkspaceAndOwnedChild()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive(
                "The tray lifecycle is only available on Windows.");
        }

        await RunWorkspaceAsync(async (window, viewModel) =>
        {
            using var tray = new TrayIconService(
                window,
                () => true);
            window.Show();
            Dispatcher.UIThread.RunJobs();
            tray.Start();
            await tray.Initialized;

            window.WindowState = WindowState.Maximized;
            var child = new Window
            {
                Title = "Owned tray child"
            };
            child.Show(window);
            Dispatcher.UIThread.RunJobs();
            var closed = false;
            var childClosed = false;
            var childClosingCount = 0;
            window.Closed += (_, _) => closed = true;
            child.Closed += (_, _) => childClosed = true;
            child.Closing += (_, _) => childClosingCount++;

            window.Close();
            await WaitUntilAsync(
                () => !window.IsVisible,
                "Closing without tabs did not hide the workspace.");

            Assert.IsFalse(closed);
            Assert.IsFalse(child.IsVisible);
            Assert.IsFalse(childClosed);
            Assert.AreEqual(
                0,
                childClosingCount,
                "Hiding must not close owned windows.");
            Assert.AreSame(viewModel, window.DataContext);

            Assert.IsTrue(tray.RestoreMainWindow());
            await WaitUntilAsync(
                () => window.IsVisible && child.IsVisible,
                "The workspace or its owned child was not restored.");
            Assert.AreEqual(WindowState.Maximized, window.WindowState);
            Assert.AreSame(viewModel, window.DataContext);

            window.CloseForApplicationExit();
            await WaitUntilAsync(
                () => closed && childClosed,
                "The workspace or its restored child did not exit.");
        });
    }

    [TestMethod]
    public async Task Exit_WithUpdateButtonsBound_DisposesApplicationServicesBeforeClosing()
    {
        await RunWorkspaceAsync(async (window, workspace) =>
        {
            window.Show();
            workspace.ShowSettingsCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            var settings = window.GetVisualDescendants().OfType<SettingsView>().Single();
            settings.FindControl<Arc.SettingsPage>("SettingsPageHost")!
                .Select(settings.FindControl<Arc.SettingsSection>("AboutSection")!);
            await WaitUntilAsync(() => settings.FindControl<Arc.Button>("AboutCheckUpdatesButton")!.IsEffectivelyVisible,
                "Update commands were not attached.");

            window.CloseForApplicationExit();
            await WaitUntilAsync(() => workspace.HasCloseError || !window.IsVisible, "Exit did not finish.");
            Assert.IsFalse(workspace.HasCloseError, workspace.CloseError);
            Assert.IsFalse(workspace.Appearance!.Updates.CanCheckUpdates);
        });
    }

    [TestMethod]
    public async Task CloseWithoutTray_ExitsInsteadOfHiding()
    {
        await RunWorkspaceAsync(async (window, _) =>
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var closed = false;
            window.Closed += (_, _) => closed = true;

            window.Close();

            await WaitUntilAsync(
                () => closed,
                "A window without a tray did not exit.");
        });
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task CloseWithTabs_HidesAndHonorsChoice(bool closeAll)
    {
        await RunWorkspaceAsync(async (window, viewModel) =>
        {
            using var tray = new TrayIconService(window, () => true);
            window.Show();
            Dispatcher.UIThread.RunJobs();
            tray.Start();
            await tray.Initialized;
            AddTab(viewModel);
            AddTab(viewModel);
            var original = viewModel.Tabs.ToArray();

            window.Close();
            await WaitUntilAsync(() => VisibleDialogCount(window) == 1, "Missing close prompt.");
            var label = Strings.Get(closeAll ? "CloseConfirmAll" : "CloseConfirmKeep");
            var button = window.GetVisualDescendants().OfType<Arc.Button>()
                .Single(item => item.IsEffectivelyVisible && item.Content?.ToString() == label);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitUntilAsync(() => !window.IsVisible, "The workspace did not hide.");
            Assert.IsTrue(tray.RestoreMainWindow());
            CollectionAssert.AreEqual(closeAll ? [] : original, viewModel.Tabs.ToArray());
        });
    }

    private static void AddTab(WorkspaceViewModel workspace)
    {
        var host = new HostProfile
        {
            Id = Guid.NewGuid(), Name = "Test", Protocol = ConnectionProtocol.Ssh,
            Address = "192.0.2.1", Username = "operator", Port = 22,
        };
        workspace.AddSession(new SshSessionTabViewModel(host, new UiSshConnectionFactory()));
    }

    [TestMethod]
    public async Task TrayExit_ClosesHiddenWorkspace()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive(
                "The tray lifecycle is only available on Windows.");
        }

        await RunWorkspaceAsync(async (window, _) =>
        {
            using var tray = new TrayIconService(window, () => true);
            window.Show();
            Dispatcher.UIThread.RunJobs();
            tray.Start();
            await tray.Initialized;

            Assert.IsTrue(tray.TryHideMainWindow());
            await WaitUntilAsync(
                () => !window.IsVisible,
                "The workspace did not hide before tray exit.");

            var closed = false;
            window.Closed += (_, _) => closed = true;
            GetTrayMenuEntry(tray, Strings.Get("TrayExit"))
                .PerformClick();

            await WaitUntilAsync(
                () => closed,
                "Tray exit did not close the hidden workspace.");
        });
    }

    [TestMethod]
    public async Task ConfirmOpen_IgnoresRepeatedCloseAndTrayExitStillExits()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive(
                "The tray lifecycle is only available on Windows.");
        }

        await RunWorkspaceAsync(async (window, viewModel) =>
        {
            using var tray = new TrayIconService(
                window,
                () => true);
            window.Show();
            Dispatcher.UIThread.RunJobs();
            tray.Start();
            await tray.Initialized;

            AddTab(viewModel);
            window.Close();
            await WaitUntilAsync(
                () => VisibleDialogCount(window) == 1,
                "The close confirmation did not open.");

            window.Close();
            Dispatcher.UIThread.RunJobs();
            Assert.AreEqual(
                1,
                VisibleDialogCount(window),
                "Repeated close requests opened another confirmation.");

            var closed = false;
            window.Closed += (_, _) => closed = true;
            GetTrayMenuEntry(tray, Strings.Get("TrayExit"))
                .PerformClick();

            await WaitUntilAsync(
                () => closed,
                "Tray exit was ignored while the confirmation was open.");
        });
    }

    private static async Task RunWorkspaceAsync(
        Func<WorkspaceWindow, WorkspaceViewModel, Task> test)
    {
        var testDirectory = Path.Combine(
            Path.GetTempPath(),
            "NestDeck.UI.Tests",
            Guid.NewGuid().ToString("N"));
        var databasePath = Path.GetFullPath(
            Path.Combine(testDirectory, "remote.db"));
        Directory.CreateDirectory(testDirectory);

        try
        {
            await UiTestRunner.RunAsync(async () =>
            {
                var services = new ServiceCollection();
                services.AddNestDeckApplication(databasePath);
                services.RemoveAll<ISecretStore>();
                services.AddSingleton<ISecretStore>(
                    _ => new UiMemorySecretStore());
                await using var provider = services.BuildServiceProvider(
                    new ServiceProviderOptions
                    {
                        ValidateOnBuild = true,
                        ValidateScopes = true
                    });

                var appearance =
                    provider.GetRequiredService<
                        AppearanceSettingsViewModel>();
                appearance.ApplyStartupLanguage();
                appearance.ApplySaved();
                var window =
                    provider.GetRequiredService<WorkspaceWindow>();
                window.ApplicationServicesDisposer = async () =>
                {
                    await provider.DisposeAsync();
                    return true;
                };
                var viewModel =
                    provider.GetRequiredService<WorkspaceViewModel>();
                var closed = false;
                window.Closed += (_, _) => closed = true;
                try
                {
                    await test(window, viewModel);
                }
                finally
                {
                    if (!closed)
                    {
                        window.CloseForApplicationExit();
                        await WaitUntilAsync(
                            () => closed,
                            "The workspace did not close during cleanup.");
                    }
                }
            });
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(testDirectory))
            {
                Directory.Delete(testDirectory, recursive: true);
            }
        }
    }

    private static int VisibleDialogCount(Window window)
    {
        return window
            .GetVisualDescendants()
            .OfType<Arc.DialogSurface>()
            .Count(surface => surface.IsEffectivelyVisible);
    }

    private static Arc.MenuEntry GetTrayMenuEntry(
        TrayIconService tray,
        string header)
    {
        var menu = tray.Menu;
        Assert.IsNotNull(menu);
        return menu.Items
            .OfType<Arc.MenuEntry>()
            .Single(item =>
                string.Equals(
                    item.Header?.ToString(),
                    header,
                    StringComparison.Ordinal));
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
}
