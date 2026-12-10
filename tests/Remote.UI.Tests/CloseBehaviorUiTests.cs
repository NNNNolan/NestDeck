using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Remote.Core.Security;
using Remote.UI.Platform;
using Remote.UI.Resources;
using Remote.UI.ViewModels.Settings;
using Remote.UI.ViewModels.Workspace;
using Remote.UI.Views.Workspace;
using Arc = TKCode.Arc;

namespace Remote.UI.Tests;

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
    public void Store_RoundTripsHideAndExitValues()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "Remote.UI.Tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var store = new CloseBehaviorStore(
                Path.Combine(directory, "close-behavior.json"));

            Assert.IsNull(store.Load());
            store.Save(hideToTray: true);
            Assert.AreEqual(true, store.Load());
            store.Save(hideToTray: false);
            Assert.AreEqual(false, store.Load());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [TestMethod]
    public async Task RememberedHide_RestoresSameWorkspaceAndOwnedChild()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive(
                "The tray lifecycle is only available on Windows.");
        }

        var store = new FakeCloseBehaviorStore
        {
            Value = true
        };
        await RunWorkspaceAsync(store, async (window, viewModel) =>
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
                "The remembered hide action did not hide the workspace.");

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
    public async Task CloseWithoutTray_ExitsInsteadOfHiding()
    {
        var store = new FakeCloseBehaviorStore
        {
            Value = true
        };
        await RunWorkspaceAsync(store, async (window, _) =>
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
    public async Task PreferenceReadFailure_KeepsWindowVisibleAndReportsError()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive(
                "The tray lifecycle is only available on Windows.");
        }

        var store = new FakeCloseBehaviorStore
        {
            LoadException = new IOException("read failed")
        };
        await RunWorkspaceAsync(store, async (window, viewModel) =>
        {
            using var tray = new TrayIconService(
                window,
                () => true);
            window.Show();
            Dispatcher.UIThread.RunJobs();
            tray.Start();
            await tray.Initialized;

            window.Close();
            await WaitUntilAsync(
                () => viewModel.HasCloseError,
                "A preference read failure was not reported.");

            Assert.IsTrue(window.IsVisible);
            StringAssert.Contains(
                viewModel.CloseError,
                "read failed");

            window.CloseForApplicationExit();
        });
    }

    [TestMethod]
    public async Task TrayExit_BypassesSavedHidePreferenceWithoutReadingOrWritingStore()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive(
                "The tray lifecycle is only available on Windows.");
        }

        var store = new FakeCloseBehaviorStore
        {
            Value = true,
            LoadException = new InvalidOperationException(
                "Tray exit must not read the close preference."),
            SaveException = new InvalidOperationException(
                "Tray exit must not write the close preference.")
        };
        await RunWorkspaceAsync(store, async (window, _) =>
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
            Assert.AreEqual(0, store.LoadCount);
            Assert.AreEqual(0, store.SaveCount);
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

        var store = new FakeCloseBehaviorStore();
        await RunWorkspaceAsync(store, async (window, _) =>
        {
            using var tray = new TrayIconService(
                window,
                () => true);
            window.Show();
            Dispatcher.UIThread.RunJobs();
            tray.Start();
            await tray.Initialized;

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
        FakeCloseBehaviorStore store,
        Func<WorkspaceWindow, WorkspaceViewModel, Task> test)
    {
        var testDirectory = Path.Combine(
            Path.GetTempPath(),
            "Remote.UI.Tests",
            Guid.NewGuid().ToString("N"));
        var databasePath = Path.GetFullPath(
            Path.Combine(testDirectory, "remote.db"));
        Directory.CreateDirectory(testDirectory);

        try
        {
            await UiTestRunner.RunAsync(async () =>
            {
                var services = new ServiceCollection();
                services.AddRemoteApplication(databasePath);
                services.RemoveAll<ISecretStore>();
                services.AddSingleton<ISecretStore>(
                    _ => new UiMemorySecretStore());
                services.RemoveAll<ICloseBehaviorStore>();
                services.AddSingleton<ICloseBehaviorStore>(store);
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

    private sealed class FakeCloseBehaviorStore
        : ICloseBehaviorStore
    {
        public bool? Value { get; set; }

        public Exception? LoadException { get; set; }

        public Exception? SaveException { get; set; }

        public int LoadCount { get; private set; }

        public int SaveCount { get; private set; }

        public bool? Load()
        {
            LoadCount++;
            if (LoadException is not null)
            {
                throw LoadException;
            }

            return Value;
        }

        public void Save(bool hideToTray)
        {
            SaveCount++;
            if (SaveException is not null)
            {
                throw SaveException;
            }

            Value = hideToTray;
        }
    }
}
