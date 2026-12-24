using System.Globalization;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Security;
using NestDeck.Platform;
using NestDeck.Resources;
using NestDeck.Styles;
using NestDeck.ViewModels.Settings;
using NestDeck.Views.Workspace;
using NestDeck.Views.Hosts;
using NestDeck.ViewModels.Workspace;
using SkiaSharp;
using Arc = TKCode.Arc;

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class TrayIconUiTests
{
    private const uint WmGetIcon = 0x007F;
    private const double MaximumChineseMenuWidth = 120;
    private const double MaximumHorizontalChromeWidth = 64;
    private CultureInfo _originalCulture = null!;

    [TestMethod]
    public void CenterOnScreen_UsesScaledPixelsAndNegativeMonitorOrigin()
    {
        var area = new PixelRect(-2560, -144, 2560, 1400);
        var size = PixelSize.FromSize(new Size(1200, 800), 1.5);
        Assert.AreEqual(new PixelPoint(-2180, -44), WorkspaceWindow.CenterOnScreen(area, size));
        Assert.AreEqual(area.Position, WorkspaceWindow.CenterOnScreen(area, new PixelSize(3000, 1600)));
    }

    [TestMethod]
    public async Task RestoreFromTray_UsesLastHiddenPositionOrCentersOnPointerScreen()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("The tray icon lifecycle is only available on Windows.");
        }

        await RunWorkspaceAsync(async window =>
        {
            window.Width = 900;
            window.Height = 600;
            window.Show();
            Dispatcher.UIThread.RunJobs();
            using var service = new TrayIconService(window, () => true);
            service.Start();
            await service.Initialized;
            var appearance = ((WorkspaceViewModel)window.DataContext!).Appearance!;
            appearance.BeginEdit();
            appearance.WindowPositionIndex = 1;
            await appearance.SaveCommand.ExecuteAsync(null);
            Assert.IsFalse(appearance.HasError, appearance.ErrorMessage);
            var screen = window.Screens.Primary!;
            var area = screen.WorkingArea;
            var original = new PixelPoint(area.X + 35, area.Y + 42);
            window.Position = original;
            Assert.IsTrue(service.TryHideMainWindow());
            window.Position = area.Position;
            Assert.IsTrue(service.RestoreMainWindow());
            Assert.AreEqual(original, window.Position);

            appearance.BeginEdit();
            appearance.WindowPositionIndex = 0;
            await appearance.SaveCommand.ExecuteAsync(null);
            Assert.IsFalse(appearance.HasError, appearance.ErrorMessage);
            Assert.IsTrue(service.TryHideMainWindow());
            Assert.IsTrue(service.RestoreMainWindow());
            Assert.AreEqual(WorkspaceWindow.CenterOnScreen(area, PixelSize.FromSize(window.ClientSize, screen.Scaling)),
                window.Position);
        });
    }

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

    [DataTestMethod]
    [DataRow("en", "Show main window", "Exit")]
    [DataRow("zh-Hans", "显示主窗体", "退出")]
    public async Task StartedService_ExposesOnlyTwoArcMenuRows(
        string cultureName,
        string expectedShow,
        string expectedExit)
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive(
                "The tray icon lifecycle is only available on Windows.");
        }

        await RunWorkspaceAsync(async window =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo(cultureName));
            using var service = new TrayIconService(window, () => true);
            service.Start();
            await service.Initialized;

            var menu = AssertMenu(service);
            CollectionAssert.AreEqual(
                new[] { expectedShow, expectedExit },
                menu.Items
                    .OfType<Arc.MenuEntry>()
                    .Select(entry => entry.Header?.ToString())
                    .ToArray());

            var entries = menu.Items
                .OfType<Arc.MenuEntry>()
                .ToArray();
            Assert.IsTrue(entries.All(entry => entry.IsEnabled));
            Assert.IsTrue(entries.All(entry => entry.Command is not null));
            Assert.IsTrue(
                entries.All(entry => entry.Icon is null),
                "The tray rows must not declare leading icons.");
            Assert.IsFalse(
                menu.Items
                    .OfType<Arc.MenuEntry>()
                    .Any(entry =>
                        entry.Header?.ToString()?.Contains(
                            "quick",
                            StringComparison.OrdinalIgnoreCase) == true));

            Strings.UseCulture(CultureInfo.GetCultureInfo(
                cultureName == "en" ? "zh-Hans" : "en"));
            Assert.AreSame(menu, service.Menu);
            Assert.AreEqual(
                cultureName == "en"
                    ? "显示主窗体"
                    : "Show main window",
                entries[0].Header);
            Assert.AreEqual(
                cultureName == "en"
                    ? "退出"
                    : "Exit",
                entries[1].Header);
        });
    }

    [TestMethod]
    public async Task AutomaticStartup_HidesWithoutShowingAndRestoresFromTray()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("The tray icon lifecycle is only available on Windows.");
        }

        await RunWorkspaceAsync(async window =>
        {
            window.Opacity = 0;
            window.ShowActivated = false;
            window.ShowInTaskbar = false;
            window.WindowState = WindowState.Minimized;
            window.Show();
            Dispatcher.UIThread.RunJobs();
            using var service = new TrayIconService(window, () => true);
            service.Start();
            await service.Initialized;
            service.HideOnStartup();

            Assert.IsFalse(window.IsVisible);
            Assert.AreEqual(0d, window.Opacity);
            Assert.IsFalse(window.ShowInTaskbar);
            Assert.IsTrue(service.HasTrayIcon);
            Assert.IsTrue(service.RestoreMainWindow());
            Assert.IsTrue(window.IsVisible);
            Assert.AreEqual(1d, window.Opacity);
            Assert.IsTrue(window.ShowActivated);
            Assert.IsTrue(window.ShowInTaskbar);
            Assert.AreEqual(WindowState.Normal, window.WindowState);
        });
    }

    [TestMethod]
    public async Task AutomaticStartup_TrayFailureRestoresVisibleWindow()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("The tray icon lifecycle is only available on Windows.");
        }

        await RunWorkspaceAsync(async window =>
        {
            window.Opacity = 0;
            window.ShowActivated = false;
            window.ShowInTaskbar = false;
            using var service = new TrayIconService(window, () => false);
            service.Start();
            await service.Initialized;
            service.HideOnStartup();

            Assert.IsTrue(window.IsVisible);
            Assert.AreEqual(1d, window.Opacity);
            Assert.IsTrue(window.ShowActivated);
            Assert.IsTrue(window.ShowInTaskbar);
            Assert.IsNotNull(service.Failure);
        });
    }

    [TestMethod]
    public async Task HiddenWorkspace_RestoresOnlyOnDoubleClickOrShowMenu()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive(
                "The tray icon lifecycle is only available on Windows.");
        }

        await RunWorkspaceAsync(async window =>
        {
            Assert.IsNotNull(
                window.Icon,
                "The taskbar icon must be set before the window is first shown.");
            window.Show();
            Dispatcher.UIThread.RunJobs();
            using var service = new TrayIconService(window, () => true);
            service.Start();
            await service.Initialized;

            Assert.IsNull(service.Failure);
            Assert.IsNotNull(
                window.Icon,
                "The workspace icon must be set before the tray is used.");
            Assert.IsTrue(service.HasTrayIcon);
            AssertMenu(service);

            var windowIcon = window.Icon;
            AssertNativeTaskbarIcon(window);

            window.WindowState = WindowState.Normal;
            Dispatcher.UIThread.RunJobs();
            Assert.IsTrue(service.TryHideMainWindow());
            await WaitUntilAsync(
                () => !window.IsVisible,
                "Hiding to the tray did not hide the workspace window.");

            GetMenuEntry(
                    service,
                    Strings.Get("TrayShowMain"))
                .PerformClick();
            Dispatcher.UIThread.RunJobs();
            await WaitUntilAsync(
                () => window.IsVisible,
                "The tray menu did not restore the hidden workspace.");
            Assert.AreEqual(WindowState.Normal, window.WindowState);
            Assert.AreSame(windowIcon, window.Icon);

            window.WindowState = WindowState.Maximized;
            Dispatcher.UIThread.RunJobs();
            Assert.IsTrue(service.TryHideMainWindow());
            await WaitUntilAsync(
                () => !window.IsVisible,
                "The maximized workspace did not hide to the tray.");

            GetMenuEntry(
                    service,
                    Strings.Get("TrayShowMain"))
                .PerformClick();
            Dispatcher.UIThread.RunJobs();
            await WaitUntilAsync(
                () => window.IsVisible,
                "The tray menu did not restore the workspace.");
            Assert.AreEqual(WindowState.Maximized, window.WindowState);
            Assert.AreSame(windowIcon, window.Icon);

            service.Dispose();
            Assert.IsFalse(service.HasTrayIcon);
            Assert.IsNull(service.Menu);
            Assert.AreSame(windowIcon, window.Icon);
            service.Dispose();
            Assert.ThrowsExactly<ObjectDisposedException>(
                () => service.Start());
        });
    }

    [TestMethod]
    public async Task MinimizedWorkspace_StaysInTaskbarAndRestoresFromTray()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive(
                "The tray icon lifecycle is only available on Windows.");
        }

        await RunWorkspaceAsync(async window =>
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            using var service = new TrayIconService(window, () => true);
            service.Start();
            await service.Initialized;

            window.WindowState = WindowState.Normal;
            Dispatcher.UIThread.RunJobs();
            window.WindowState = WindowState.Minimized;
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(100);
            Dispatcher.UIThread.RunJobs();

            Assert.IsTrue(window.IsVisible);
            Assert.AreEqual(WindowState.Minimized, window.WindowState);
            AssertNativeTaskbarIcon(window);

            GetMenuEntry(
                    service,
                    Strings.Get("TrayShowMain"))
                .PerformClick();
            Dispatcher.UIThread.RunJobs();
            Assert.IsTrue(window.IsVisible);
            Assert.AreEqual(WindowState.Normal, window.WindowState);
        });
    }

    [TestMethod]
    public async Task MinimizedWorkspace_ReleasesHostPageVisualCachesAndRestoresThem()
    {
        await RunWorkspaceAsync(async window =>
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var hostView = window.GetVisualDescendants()
                .OfType<HostLibraryView>()
                .Single();
            var library = (WorkspaceViewModel)window.DataContext!;

            window.WindowState = WindowState.Minimized;
            Dispatcher.UIThread.RunJobs();
            Assert.IsFalse(hostView.FindControl<TKCode.Arc.TreeView>("GroupTree")?.ItemsSource?.Cast<object>().Any() ?? false);
            Assert.IsFalse(hostView.FindControl<ItemsControl>("HostCardItems")?.ItemsSource?.Cast<object>().Any() ?? false);

            window.WindowState = WindowState.Normal;
            Dispatcher.UIThread.RunJobs();
            Assert.AreSame(library.HostLibrary, hostView.DataContext);
            Assert.IsNotNull(hostView.FindControl<TKCode.Arc.TreeView>("GroupTree")?.ItemsSource);

            window.WindowState = WindowState.Minimized;
            Dispatcher.UIThread.RunJobs();
            Assert.IsFalse(hostView.FindControl<TKCode.Arc.TreeView>("GroupTree")?.ItemsSource?.Cast<object>().Any() ?? false);
            window.HideTrayWindows();
            Assert.IsFalse(window.IsVisible);
            window.RestoreTrayWindows();
            Dispatcher.UIThread.RunJobs();
            Assert.IsNotNull(hostView.FindControl<TKCode.Arc.TreeView>("GroupTree")?.ItemsSource);
            Assert.IsNotNull(hostView.FindControl<TKCode.Arc.TreeView>("ScopeTree")?.ItemsSource);
            Assert.IsNotNull(hostView.FindControl<TKCode.Arc.TreeView>("TagTree")?.ItemsSource);
            Assert.IsNotNull(hostView.FindControl<ItemsControl>("HostCardItems")?.ItemsSource);

            var groupsBeforeRefresh = library.HostLibrary.GroupRoots.Count;
            library.HostLibrary.OpenCreateGroupCommand.Execute(null);
            library.HostLibrary.NewGroupPath = "RestoredGroup";
            await library.HostLibrary.ConfirmCreateGroupCommand.ExecuteAsync(null);
            await library.HostLibrary.RefreshCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();
            var scopeTree = hostView.FindControl<TKCode.Arc.TreeView>("ScopeTree");
            var groupTree = hostView.FindControl<TKCode.Arc.TreeView>("GroupTree");
            var tagTree = hostView.FindControl<TKCode.Arc.TreeView>("TagTree");
            Assert.IsNotNull(scopeTree?.ItemsSource);
            Assert.IsNotNull(groupTree?.ItemsSource);
            Assert.IsNotNull(tagTree?.ItemsSource);
            Assert.AreEqual(groupsBeforeRefresh + 1, library.HostLibrary.GroupRoots.Count);
            Assert.AreSame(library.HostLibrary.Scopes, scopeTree.ItemsSource);
            Assert.AreSame(library.HostLibrary.GroupRoots, groupTree.ItemsSource);
            Assert.AreSame(library.HostLibrary.VisibleTags, tagTree.ItemsSource);
        });
    }

    [TestMethod]
    public async Task MinimizedWorkspace_UnloadsSettingsViewAndRestoresIt()
    {
        await RunWorkspaceAsync(async window =>
        {
            var workspace = (WorkspaceViewModel)window.DataContext!;
            workspace.ShowSettingsCommand.Execute(null);
            window.Show();
            Dispatcher.UIThread.RunJobs();
            Assert.IsNotNull(window.FindControl<Border>("SettingsHost")?.Child);

            window.WindowState = WindowState.Minimized;
            Dispatcher.UIThread.RunJobs();
            Assert.IsNull(window.FindControl<Border>("SettingsHost")?.Child);

            window.WindowState = WindowState.Normal;
            Dispatcher.UIThread.RunJobs();
            Assert.IsNotNull(window.FindControl<Border>("SettingsHost")?.Child);
        });
    }

    [TestMethod]
    public async Task TrayMenuWindow_ReopensAfterHideWithSameArcMenu()
    {
        await UiTestRunner.RunAsync(() =>
        {
            var menu = TrayIconService.CreateMenu(
                new RelayCommand(static () => { }),
                new RelayCommand(static () => { }),
                out _,
                out _);
            var popup = new TrayMenuWindow(menu);
            try
            {
                popup.ShowAt(new PixelRect(20, 20, 24, 24));
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(popup.IsVisible);
                Assert.AreEqual(1, popup.Opacity);
                Assert.AreSame(menu, popup.Content);
                foreach (var entry in menu.Items.OfType<Arc.MenuEntry>())
                {
                    AssertNoVisibleEntryDecoration(entry);
                }
                AssertNoVisibleMenuDecoration(popup, menu);

                popup.Hide();
                Dispatcher.UIThread.RunJobs();
                popup.ShowAt(new PixelRect(40, 40, 24, 24));
                Dispatcher.UIThread.RunJobs();

                Assert.IsTrue(popup.IsVisible);
                Assert.AreEqual(1, popup.Opacity);
                Assert.AreSame(menu, popup.Content);
                Assert.AreEqual(2, menu.Items.Count);
                AssertNoVisibleMenuDecoration(popup, menu);
            }
            finally
            {
                popup.CloseMenu();
            }

            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public async Task TrayMenuWindow_AlwaysOpensAboveAnchorWithinWorkArea()
    {
        await UiTestRunner.RunAsync(() =>
        {
            var menu = TrayIconService.CreateMenu(
                new RelayCommand(static () => { }),
                new RelayCommand(static () => { }),
                out _,
                out _);
            var popup = new TrayMenuWindow(menu);
            try
            {
                var work = popup.Screens.Primary?.WorkingArea ??
                    new PixelRect(0, 0, 1920, 1080);
                AssertMenuAbove(
                    popup,
                    work,
                    new PixelRect(
                        work.X + Math.Max(1, work.Width / 2),
                        work.Y + Math.Max(1, work.Height / 3),
                        32,
                        32));
                AssertMenuAbove(
                    popup,
                    work,
                    new PixelRect(
                        work.Right - 32,
                        work.Bottom - 32,
                        32,
                        32));
            }
            finally
            {
                popup.CloseMenu();
            }

            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public async Task TrayMenuWindow_FirstRevealAndReopenStayAboveAnchor()
    {
        await UiTestRunner.RunAsync(() =>
        {
            var menu = TrayIconService.CreateMenu(
                new RelayCommand(static () => { }),
                new RelayCommand(static () => { }),
                out _,
                out _);
            var popup = new TrayMenuWindow(menu);
            try
            {
                var work = popup.Screens.Primary?.WorkingArea ??
                    new PixelRect(0, 0, 1920, 1080);
                var firstAnchor = new PixelRect(
                    work.Right - 32,
                    work.Bottom - 32,
                    32,
                    32);
                var firstObservations = RevealAndObserve(
                    popup,
                    firstAnchor);
                Assert.IsTrue(firstObservations.Count > 0);
                foreach (var observation in firstObservations)
                {
                    AssertMenuPlacement(
                        popup,
                        work,
                        firstAnchor,
                        observation.Position,
                        observation.ClientSize);
                }

                var firstSize = popup.ClientSize;
                popup.Hide();
                Dispatcher.UIThread.RunJobs();

                var secondAnchor = new PixelRect(
                    work.Right - 144,
                    work.Bottom - 96,
                    32,
                    32);
                var secondObservations = RevealAndObserve(
                    popup,
                    secondAnchor);
                Assert.IsTrue(secondObservations.Count > 0);
                foreach (var observation in secondObservations)
                {
                    AssertMenuPlacement(
                        popup,
                        work,
                        secondAnchor,
                        observation.Position,
                        observation.ClientSize);
                }

                Assert.AreEqual(
                    firstSize.Width,
                    popup.ClientSize.Width,
                    0.5,
                    "Reopening the tray menu must not change its width.");
                Assert.AreEqual(
                    firstSize.Height,
                    popup.ClientSize.Height,
                    0.5,
                    "Reopening the tray menu must not change its height.");
                Assert.AreSame(menu, popup.Content);
                AssertNoVisibleMenuDecoration(popup, menu);
            }
            finally
            {
                popup.CloseMenu();
            }

            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public async Task TrayMenuWindow_ChineseMenuSizesToTextAndNativeChrome()
    {
        await UiTestRunner.RunAsync(() =>
        {
            var originalCulture = Strings.Culture;
            Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
            Palette.Apply(dark: false);
            var menu = TrayIconService.CreateMenu(
                new RelayCommand(static () => { }),
                new RelayCommand(static () => { }),
                out _,
                out _);
            var popup = new TrayMenuWindow(menu);
            try
            {
                var work = popup.Screens.Primary?.WorkingArea ??
                    new PixelRect(0, 0, 1920, 1080);
                popup.ShowAt(new PixelRect(
                    work.Right - 32,
                    work.Bottom - 32,
                    32,
                    32));
                Dispatcher.UIThread.RunJobs();

                AssertNoVisibleMenuDecoration(popup, menu);
                var visibleText = menu
                    .GetVisualDescendants()
                    .OfType<TextBlock>()
                    .Where(text =>
                        text.IsEffectivelyVisible &&
                        !string.IsNullOrWhiteSpace(text.Text))
                    .ToArray();
                Assert.IsTrue(visibleText.Length >= 2);
                var maxTextWidth = visibleText
                    .Select(text => text.DesiredSize.Width)
                    .Max();
                Assert.IsTrue(
                    popup.ClientSize.Width <= MaximumChineseMenuWidth,
                    $"The compact Chinese tray menu was " +
                    $"{popup.ClientSize.Width:0.###} DIP wide; expected " +
                    $"no more than {MaximumChineseMenuWidth} DIP.");
                Assert.IsTrue(
                    popup.ClientSize.Width <=
                    maxTextWidth + MaximumHorizontalChromeWidth,
                    $"The tray menu width {popup.ClientSize.Width:0.###} " +
                    $"DIP exceeds text width {maxTextWidth:0.###} plus " +
                    $"{MaximumHorizontalChromeWidth} DIP of native chrome.");

                foreach (var entry in menu.Items.OfType<Arc.MenuEntry>())
                {
                    Assert.IsTrue(
                        entry.Bounds.Width > 0 &&
                        entry.Bounds.Height > 0,
                        "Every tray menu row must participate in layout.");
                }
            }
            finally
            {
                popup.CloseMenu();
                Strings.UseCulture(originalCulture);
                Palette.Apply(dark: false);
            }

            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public async Task TrayMenuWindow_EnglishAndLongLabelsUseNaturalWidthWithoutClipping()
    {
        await UiTestRunner.RunAsync(() =>
        {
            var originalCulture = Strings.Culture;
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            Palette.Apply(dark: false);
            var anchor = new PixelRect(100, 100, 32, 32);
            var englishMenu = TrayIconService.CreateMenu(
                new RelayCommand(static () => { }),
                new RelayCommand(static () => { }),
                out _,
                out _);
            var englishPopup = new TrayMenuWindow(englishMenu);
            var longHeader =
                "Show the main window with a deliberately longer label";
            var longMenu = new Arc.MenuSurface
            {
                Variant = Arc.MenuSurfaceVariant.Dropdown,
                MinWidth = 0
            };
            longMenu.Items.Add(new Arc.MenuEntry
            {
                Header = longHeader,
                Command = new RelayCommand(static () => { })
            });
            longMenu.Items.Add(new Arc.MenuEntry
            {
                Header = "Exit",
                Command = new RelayCommand(static () => { })
            });
            var longPopup = new TrayMenuWindow(longMenu);
            try
            {
                englishPopup.ShowAt(anchor);
                Dispatcher.UIThread.RunJobs();
                var englishWidth = AssertNaturalMenuWidth(
                    englishPopup,
                    englishMenu);

                longPopup.ShowAt(anchor);
                Dispatcher.UIThread.RunJobs();
                var longWidth = AssertNaturalMenuWidth(
                    longPopup,
                    longMenu);
                Assert.IsTrue(
                    longWidth > englishWidth,
                    "A longer English label must widen the tray menu " +
                    "instead of being clipped.");
                Assert.IsTrue(
                    longPopup
                        .GetVisualDescendants()
                        .OfType<TextBlock>()
                        .Any(text =>
                            text.IsEffectivelyVisible &&
                            string.Equals(
                                text.Text,
                                longHeader,
                                StringComparison.Ordinal)),
                    "The long tray-menu label was not rendered in full.");
            }
            finally
            {
                englishPopup.CloseMenu();
                longPopup.CloseMenu();
                Strings.UseCulture(originalCulture);
                Palette.Apply(dark: false);
            }

            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public async Task TrayMenuWindow_RendersTextOnlyLightAndDarkSnapshots()
    {
        await UiTestRunner.RunAsync(() =>
        {
            var originalCulture = Strings.Culture;
            var originalDark = Palette.IsDark;
            Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
            var menu = TrayIconService.CreateMenu(
                new RelayCommand(static () => { }),
                new RelayCommand(static () => { }),
                out _,
                out _);
            var popup = new TrayMenuWindow(menu);
            var snapshotRoot = Path.Combine(
                FindRepositoryRoot(),
                "artifacts",
                "verify",
                "r14-tray",
                "ui-snapshots");
            var snapshotDirectory = Path.Combine(
                snapshotRoot,
                DateTimeOffset.Now.ToString(
                    "yyyyMMdd-HHmmssfff",
                    CultureInfo.InvariantCulture));
            Directory.CreateDirectory(snapshotDirectory);
            try
            {
                var work = popup.Screens.Primary?.WorkingArea ??
                    new PixelRect(0, 0, 1920, 1080);
                var paths = new List<string>();
                foreach (var dark in new[] { false, true })
                {
                    Palette.Apply(dark);
                    popup.ShowAt(new PixelRect(
                        work.Right - 32,
                        work.Bottom - 32,
                        32,
                        32));
                    Dispatcher.UIThread.RunJobs();
                    AssertNoVisibleMenuDecoration(popup, menu);

                    using var frame = popup.CaptureRenderedFrame();
                    Assert.IsNotNull(
                        frame,
                        $"The {(dark ? "dark" : "light")} tray menu " +
                        "did not render.");
                    var path = Path.Combine(
                        snapshotDirectory,
                        dark ? "tray-menu-dark.png" :
                            "tray-menu-light.png");
                    frame.Save(path);
                    Assert.IsTrue(
                        new FileInfo(path).Length > 1024,
                        "The tray menu snapshot should contain visible content.");
                    paths.Add(path);
                    popup.Hide();
                    Dispatcher.UIThread.RunJobs();
                }

                Assert.IsFalse(
                    File.ReadAllBytes(paths[0]).SequenceEqual(
                        File.ReadAllBytes(paths[1])),
                    "Light and dark tray menu renders must be distinct.");
                File.WriteAllText(
                    Path.Combine(snapshotRoot, "latest.txt"),
                    snapshotDirectory);
            }
            finally
            {
                popup.CloseMenu();
                Palette.Apply(originalDark);
                Strings.UseCulture(originalCulture);
            }

            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public async Task TrayLifecycle_DoesNotTouchLauncherRegistration()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive(
                "The tray icon lifecycle is only available on Windows.");
        }

        await RunWorkspaceAsync(async window =>
        {
            var registrar = new FakeHotkeyRegistrar();
            using var hotkey = new LauncherHotkeyService(
                registrar,
                isWindows: true);
            hotkey.Attach(window);
            hotkey.ApplySaved("Ctrl+K");
            Assert.IsTrue(registrar.IsRegistered(1, "Ctrl+K"));

            using (var service = new TrayIconService(window, () => true))
            {
                service.Start();
                await service.Initialized;
                AssertMenu(service);
                Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
                AssertMenu(service);
                service.Dispose();
            }

            Assert.IsTrue(registrar.IsRegistered(1, "Ctrl+K"));
            Assert.IsFalse(registrar.WasUnregistered(1));
            Assert.AreEqual("Ctrl+K", hotkey.State.Shortcut);
        });
    }

    [TestMethod]
    public async Task HeadlessWithoutTraySupport_KeepsTaskbarMinimizeAndRecordsFailure()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive(
                "The tray icon lifecycle is only available on Windows.");
        }

        await RunWorkspaceAsync(async window =>
        {
            using var service = new TrayIconService(window, () => false);
            service.Start();
            await service.Initialized;

            Assert.IsNotNull(service.Failure);
            Assert.IsFalse(service.HasTrayIcon);
            Assert.IsNull(service.Menu);
            Assert.IsNotNull(
                window.Icon,
                "The taskbar icon must remain available without a tray.");

            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.WindowState = WindowState.Minimized;
            Dispatcher.UIThread.RunJobs();

            Assert.IsTrue(
                window.IsVisible,
                "A window without tray support must remain in the taskbar.");
            Assert.AreEqual(WindowState.Minimized, window.WindowState);
        });
    }

    [TestMethod]
    public async Task SourceIcon_ContainsAllWindowsSizesAndProducesPreview()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive(
                "The Windows icon layout is only available on Windows.");
        }

        await UiTestRunner.RunAsync(() =>
        {
            var iconBytes = ReadIconAsset();
            var entries = ReadIcoEntries(iconBytes);
            var sizes = entries.Select(entry => entry.Width).ToHashSet();
            for (var scale = 100; scale <= 400; scale += 25)
            {
                Assert.Contains(16 * scale / 100, sizes, $"Tray at {scale}%");
                Assert.Contains(24 * scale / 100, sizes, $"Taskbar at {scale}%");
                Assert.Contains(32 * scale / 100, sizes, $"Large icon at {scale}%");
            }

            foreach (var entry in entries)
            {
                Assert.AreEqual((ushort)32, entry.BitCount);
                Assert.AreEqual(entry.Width, entry.Height);
                using var frame = SKBitmap.Decode(entry.Data);
                Assert.IsNotNull(frame);
                Assert.AreEqual(entry.Width, frame.Width);
                Assert.AreEqual(entry.Height, frame.Height);
                if (frame.Width <= 48)
                {
                    var brightPixels = frame.Pixels.Count(pixel =>
                        pixel is { Alpha: > 230, Red: > 200, Green: > 200, Blue: > 200 });
                    Assert.IsTrue(brightPixels >= frame.Width * frame.Height * 0.05,
                        $"Terminal strokes are too faint at {frame.Width}px.");
                }
            }

            var preview = entries.Single(entry => entry.Width == 256).Data;
            CollectionAssert.AreEqual(
                new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A },
                preview.Take(8).ToArray());

            var directory = Path.Combine(
                FindRepositoryRoot(),
                "artifacts",
                "verify",
                "r14-tray",
                "g2");
            Directory.CreateDirectory(directory);
            var icoPath = Path.Combine(directory, "nestdeck-app-icon.ico");
            var pngPath = Path.Combine(directory, "nestdeck-app-icon-256.png");
            File.WriteAllBytes(icoPath, iconBytes);
            File.WriteAllBytes(pngPath, preview);
            Assert.IsTrue(new FileInfo(icoPath).Length > 100);
            Assert.IsTrue(new FileInfo(pngPath).Length > 100);
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public void BuiltApplication_EmbedsApplicationIcon()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive(
                "Executable icon checks require Windows.");
        }

        var executablePath = Path.Combine(
            AppContext.BaseDirectory,
            "NestDeck.exe");
        Assert.IsTrue(
            File.Exists(executablePath),
            "The NestDeck application host was not copied to the test output.");
        Assert.IsTrue(
            ExtractIconExW(executablePath, -1, 0, 0, 0) > 0,
            "NestDeck.exe should embed an application icon.");
    }

    private static Arc.MenuSurface AssertMenu(TrayIconService service)
    {
        var menu = service.Menu;
        Assert.IsNotNull(menu);
        Assert.AreEqual(Arc.MenuSurfaceVariant.Dropdown, menu.Variant);
        Assert.IsTrue(
            menu.Items.All(item => item is Arc.MenuEntry),
            "The tray menu must contain only Arc menu entries.");
        Assert.AreEqual(2, menu.Items.Count);
        return menu;
    }

    private static Arc.MenuEntry GetMenuEntry(
        TrayIconService service,
        string header)
    {
        return AssertMenu(service)
            .Items
            .OfType<Arc.MenuEntry>()
            .Single(entry =>
                string.Equals(
                    entry.Header?.ToString(),
                    header,
                    StringComparison.Ordinal));
    }

    private static void AssertNoVisibleEntryDecoration(
        Arc.MenuEntry entry)
    {
        Assert.IsNull(entry.Icon);
        var visibleText = entry
            .GetVisualDescendants()
            .OfType<TextBlock>()
            .Where(text => text.IsEffectivelyVisible)
            .Select(text => text.Text)
            .Where(text => !string.IsNullOrWhiteSpace(text))
            .ToArray();
        Assert.IsFalse(
            visibleText.Any(IsEllipsis),
            "The Arc row rendered a leading ellipsis or icon placeholder.");
        Assert.IsTrue(
            visibleText.Contains(
                entry.Header?.ToString(),
                StringComparer.Ordinal),
            "The Arc row header was not materialized in the visual tree.");
        Assert.IsTrue(
            visibleText.All(text =>
                string.Equals(
                    text,
                    entry.Header?.ToString(),
                    StringComparison.Ordinal)),
            "The Arc row rendered unexpected visible text.");
        Assert.IsFalse(
            entry
                .GetVisualDescendants()
                .OfType<Avalonia.Controls.Shapes.Path>()
                .Any(path => path.IsEffectivelyVisible),
            "The Arc row rendered a leading icon.");
    }

    private static bool IsEllipsis(string? text)
    {
        return string.Equals(text, "...", StringComparison.Ordinal) ||
            string.Equals(text, "\u2026", StringComparison.Ordinal) ||
            string.Equals(text, "\u22EF", StringComparison.Ordinal);
    }

    private static void AssertNoVisibleMenuDecoration(
        Window popup,
        Arc.MenuSurface menu)
    {
        var expectedHeaders = menu.Items
            .OfType<Arc.MenuEntry>()
            .Select(entry => entry.Header?.ToString() ?? string.Empty)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var visibleText = popup
            .GetVisualDescendants()
            .OfType<TextBlock>()
            .Where(text => text.IsEffectivelyVisible)
            .Select(text => text.Text)
            .Where(text => !string.IsNullOrWhiteSpace(text))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        CollectionAssert.AreEquivalent(
            expectedHeaders,
            visibleText,
            "The tray menu rendered text outside its two rows.");
        Assert.IsFalse(
            visibleText.Any(IsEllipsis),
            "The tray menu rendered an ellipsis or icon placeholder.");
        Assert.IsFalse(
            popup
                .GetVisualDescendants()
                .OfType<Avalonia.Controls.Shapes.Path>()
                .Any(path => path.IsEffectivelyVisible),
            "The tray menu rendered a visible icon path.");
    }

    private static double AssertNaturalMenuWidth(
        TrayMenuWindow popup,
        Arc.MenuSurface menu)
    {
        AssertNoVisibleMenuDecoration(popup, menu);
        var maxTextWidth = popup
            .GetVisualDescendants()
            .OfType<TextBlock>()
            .Where(text =>
                text.IsEffectivelyVisible &&
                !string.IsNullOrWhiteSpace(text.Text))
            .Select(text => text.DesiredSize.Width)
            .Max();
        Assert.IsTrue(
            popup.ClientSize.Width >= maxTextWidth,
            "The tray menu must be at least as wide as its text.");
        Assert.IsTrue(
            popup.ClientSize.Width <=
            maxTextWidth + MaximumHorizontalChromeWidth,
            $"The tray-menu width {popup.ClientSize.Width:0.###} DIP " +
            $"exceeds text width {maxTextWidth:0.###} plus " +
            $"{MaximumHorizontalChromeWidth} DIP of native chrome.");
        return popup.ClientSize.Width;
    }

    private static List<MenuObservation> RevealAndObserve(
        TrayMenuWindow popup,
        PixelRect anchor)
    {
        var observations = new List<MenuObservation>();

        void Observe(string phase)
        {
            if (!popup.IsVisible || popup.Opacity <= 0)
            {
                return;
            }

            var current = new MenuObservation(
                phase,
                popup.Position,
                popup.ClientSize,
                popup.Opacity);
            if (observations.Count == 0 ||
                !Equals(observations[^1], current))
            {
                observations.Add(current);
            }
        }

        void OnPropertyChanged(
            object? sender,
            AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property == TopLevel.ClientSizeProperty ||
                e.Property == Visual.BoundsProperty ||
                e.Property == Visual.IsVisibleProperty ||
                e.Property == Visual.OpacityProperty)
            {
                Observe($"property-{e.Property.Name}");
            }
        }

        void OnPositionChanged(
            object? sender,
            PixelPointEventArgs e)
        {
            Observe("position-changed");
        }

        void OnLayoutUpdated(object? sender, EventArgs e)
        {
            Observe("layout-updated");
        }

        popup.PropertyChanged += OnPropertyChanged;
        popup.PositionChanged += OnPositionChanged;
        popup.LayoutUpdated += OnLayoutUpdated;
        try
        {
            popup.ShowAt(anchor);
            Dispatcher.UIThread.RunJobs();
        }
        finally
        {
            popup.PropertyChanged -= OnPropertyChanged;
            popup.PositionChanged -= OnPositionChanged;
            popup.LayoutUpdated -= OnLayoutUpdated;
        }

        return observations;
    }

    private static void AssertMenuPlacement(
        TrayMenuWindow popup,
        PixelRect work,
        PixelRect anchor,
        PixelPoint position,
        Size clientSize)
    {
        var scale = popup.DesktopScaling;
        var width = Math.Max(
            1,
            (int)Math.Ceiling(clientSize.Width * scale));
        var height = Math.Max(
            1,
            (int)Math.Ceiling(clientSize.Height * scale));
        var margin = Math.Max(
            1,
            (int)Math.Round(4 * scale));
        var gap = anchor.Y - (position.Y + height);
        Assert.IsTrue(
            gap >= 0 && gap <= margin + 1,
            $"Every visible tray-menu state must sit above the icon " +
            $"with at most the {margin}px margin plus 1px tolerance; " +
            $"position={position}, height={height}, anchor={anchor}, " +
            $"gap={gap}.");
        Assert.IsTrue(
            position.X >= work.X &&
            position.X + width <= work.Right &&
            position.Y >= work.Y &&
            position.Y + height <= work.Bottom,
            $"Every visible tray-menu state must stay inside the " +
            $"working area; position={position}, " +
            $"size={width}x{height}, work={work}.");
    }

    private static void AssertMenuAbove(
        TrayMenuWindow popup,
        PixelRect work,
        PixelRect anchor)
    {
        popup.ShowAt(anchor);
        Dispatcher.UIThread.RunJobs();
        var bottom = popup.Position.Y +
            (int)Math.Ceiling(
                popup.ClientSize.Height * popup.DesktopScaling);
        var margin = Math.Max(
            1,
            (int)Math.Round(4 * popup.DesktopScaling));
        var gap = anchor.Y - bottom;
        Assert.IsTrue(
            gap >= 0 && gap <= margin + 1,
            $"The tray menu must sit above the icon top {anchor.Y} " +
            $"with at most the {margin}px margin plus 1px tolerance; " +
            $"bottom={bottom}, gap={gap}, menu={popup.Position}, " +
            $"anchor={anchor}.");
        Assert.IsTrue(
            popup.Position.Y >= work.Y,
            "The tray menu must stay inside the working area.");
        popup.Hide();
        Dispatcher.UIThread.RunJobs();
    }

    private readonly record struct MenuObservation(
        string Phase,
        PixelPoint Position,
        Size ClientSize,
        double Opacity);

    private static void AssertNativeTaskbarIcon(Window window)
    {
        var platformHandle = window.TryGetPlatformHandle();
        if (platformHandle is null ||
            platformHandle.Handle == IntPtr.Zero ||
            !string.Equals(
                platformHandle.HandleDescriptor,
                "HWND",
                StringComparison.Ordinal))
        {
            return;
        }

        var largeIcon = SendMessageW(
            platformHandle.Handle,
            WmGetIcon,
            1,
            0);
        var smallIcon = SendMessageW(
            platformHandle.Handle,
            WmGetIcon,
            0,
            0);
        Assert.IsTrue(
            largeIcon != 0 || smallIcon != 0,
            "The native taskbar window should expose the application icon.");
    }

    private static async Task RunWorkspaceAsync(
        Func<WorkspaceWindow, Task> test)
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
                    provider.GetRequiredService<AppearanceSettingsViewModel>();
                appearance.ApplyStartupLanguage();
                appearance.ApplySaved();
                var window = provider.GetRequiredService<WorkspaceWindow>();
                var closed = false;
                window.Closed += (_, _) => closed = true;
                try
                {
                    await test(window);
                }
                finally
                {
                    if (!closed)
                    {
                        window.CloseForApplicationExit();
                        Dispatcher.UIThread.RunJobs();
                        await WaitUntilAsync(
                            () => closed,
                            "The workspace window did not close.");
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

    private static byte[] ReadIconAsset()
    {
        using var stream = AssetLoader.Open(
            new Uri(TrayIconService.IconAssetUri));
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    private static IcoEntry[] ReadIcoEntries(byte[] bytes)
    {
        Assert.IsTrue(bytes.Length >= 6);
        Assert.AreEqual((ushort)0, BitConverter.ToUInt16(bytes, 0));
        Assert.AreEqual((ushort)1, BitConverter.ToUInt16(bytes, 2));
        var count = BitConverter.ToUInt16(bytes, 4);
        Assert.IsTrue(count > 0);
        var entries = new IcoEntry[count];
        for (var index = 0; index < count; index++)
        {
            var offset = 6 + (index * 16);
            var width = bytes[offset] == 0 ? 256 : bytes[offset];
            var height = bytes[offset + 1] == 0 ? 256 : bytes[offset + 1];
            var bitCount = BitConverter.ToUInt16(bytes, offset + 6);
            var length = checked((int)BitConverter.ToUInt32(bytes, offset + 8));
            var dataOffset =
                checked((int)BitConverter.ToUInt32(bytes, offset + 12));
            entries[index] = new IcoEntry(
                width,
                height,
                bitCount,
                bytes.AsSpan(dataOffset, length).ToArray());
        }

        return entries;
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

    private readonly record struct IcoEntry(
        int Width,
        int Height,
        ushort BitCount,
        byte[] Data);

    [DllImport(
        "shell32.dll",
        CharSet = CharSet.Unicode,
        ExactSpelling = true)]
    private static extern uint ExtractIconExW(
        string fileName,
        int iconIndex,
        nint largeIcon,
        nint smallIcon,
        uint iconCount);

    [DllImport(
        "user32.dll",
        CharSet = CharSet.Unicode,
        ExactSpelling = true)]
    private static extern nint SendMessageW(
        nint windowHandle,
        uint message,
        nint wParam,
        nint lParam);
}
