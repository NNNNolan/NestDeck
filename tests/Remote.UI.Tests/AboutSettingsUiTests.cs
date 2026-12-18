using System.Globalization;
using System.Net;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Remote.UI.Models.Settings;
using Remote.UI.Platform;
using Remote.UI.Resources;
using Remote.UI.Styles;
using Remote.UI.ViewModels.Settings;
using Remote.UI.Views.Settings;
using TKCode.Arc;

namespace Remote.UI.Tests;

[TestClass]
public sealed class AboutSettingsUiTests
{
    private string _testDirectory = null!;
    private CultureInfo _originalCulture = null!;

    [TestInitialize]
    public void Initialize()
    {
        _originalCulture = Strings.Culture;
        _testDirectory = Path.Combine(
            Path.GetTempPath(),
            "Remote.UI.Tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_testDirectory);
    }

    [TestCleanup]
    public void Cleanup()
    {
        Strings.UseCulture(_originalCulture);
        Palette.Apply(dark: false);
        if (Directory.Exists(_testDirectory))
        {
            Directory.Delete(_testDirectory, recursive: true);
        }
    }

    [TestMethod]
    public Task AboutTab_ShowsApplicationInfoAndChecksUpdates()
    {
        return UiTestRunner.RunAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
            Palette.Apply(dark: false);
            var opened = new List<Uri>();
            using var handler = new StubHttpMessageHandler(
                "https://github.com/NNNNolan/Remote/releases/tag/v0.0.14");
            using var updates = new ApplicationUpdateViewModel(
                new ApplicationUpdateService(handler, "0.0.13"),
                opened.Add);
            var appearance = new AppearanceSettingsViewModel(
                new AppearanceSettingsStore(
                    Path.Combine(_testDirectory, "appearance.json")),
                updates);
            appearance.BeginEdit();
            var view = new SettingsView { DataContext = appearance };
            var window = new ArcWindow
            {
                Width = 900,
                Height = 600,
                Content = view,
            };
            Palette.AttachWindow(window);
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var page = view.FindControl<SettingsPage>("SettingsPageHost")!;
                var navItems = page.GetVisualDescendants()
                    .OfType<SettingsPageNavItem>()
                    .ToArray();
                Assert.AreEqual(3, navItems.Length);
                var aboutSection = page.Items
                    .OfType<SettingsSection>()
                    .Single(section =>
                        string.Equals(
                            section.Value as string,
                            "about",
                            StringComparison.Ordinal));
                Assert.IsFalse(aboutSection.IsDirty);

                Assert.AreEqual("light", appearance.SelectedTheme);
                appearance.SelectedTheme = "dark";
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(appearance.HasChanges);
                var saveButton = FindNamed<TKCode.Arc.Button>(
                    view,
                    "PART_SaveButton");
                Assert.IsTrue(saveButton.IsEffectivelyVisible);

                Assert.IsTrue(page.Select(aboutSection));
                Dispatcher.UIThread.RunJobs();

                Assert.IsFalse(saveButton.IsEffectivelyVisible);
                Assert.IsTrue(appearance.HasChanges);
                Assert.AreEqual(
                    "0.0.13",
                    FindNamed<SelectableTextBlock>(
                        window,
                        "AboutVersionText").Text);
                Assert.AreEqual(
                    "NNNNolan",
                    FindNamed<SelectableTextBlock>(
                        window,
                        "AboutAuthorText").Text);
                Assert.AreEqual(
                    "https://github.com/NNNNolan/Remote",
                    FindNamed<SelectableTextBlock>(
                        window,
                        "AboutRepositoryUrlText").Text);
                var status = FindNamed<TextBlock>(
                    window,
                    "AboutUpdateStatusText");
                Assert.AreEqual("尚未检查更新", status.Text);
                Assert.IsTrue(
                    FindNamed<TKCode.Arc.Button>(
                        window,
                        "AboutCheckUpdatesButton").IsEffectivelyVisible);
                Assert.IsTrue(
                    FindNamed<TKCode.Arc.Button>(
                        window,
                        "AboutOpenRepositoryButton").IsEffectivelyVisible);
                var releaseButton = FindNamed<TKCode.Arc.Button>(
                    window,
                    "AboutOpenReleaseButton");
                Assert.IsFalse(releaseButton.IsVisible);

                await updates.CheckForUpdatesCommand.ExecuteAsync(null);
                Dispatcher.UIThread.RunJobs();

                Assert.AreEqual("发现新版本 0.0.14", status.Text);
                var releaseUrl = FindNamed<SelectableTextBlock>(
                    window,
                    "AboutReleaseUrlText");
                Assert.IsTrue(releaseUrl.IsVisible);
                Assert.AreEqual(
                    "https://github.com/NNNNolan/Remote/releases/tag/v0.0.14",
                    releaseUrl.Text);
                Assert.IsTrue(releaseButton.IsVisible);
                releaseButton.Command!.Execute(null);
                FindNamed<TKCode.Arc.Button>(
                    window,
                    "AboutOpenRepositoryButton")
                    .Command!
                    .Execute(null);
                CollectionAssert.AreEqual(
                    new[]
                    {
                        "https://github.com/NNNNolan/Remote/releases/tag/v0.0.14",
                        "https://github.com/NNNNolan/Remote",
                    },
                    opened.Select(uri => uri.AbsoluteUri).ToArray());

                var panel = FindNamed<StackPanel>(
                    window,
                    "AboutSettingsPanel");
                var scrollViewer = panel.GetVisualAncestors()
                    .OfType<ScrollViewer>()
                    .First();
                Assert.IsTrue(
                    scrollViewer.Extent.Width <=
                    scrollViewer.Viewport.Width + 0.5,
                    "The About settings page overflows horizontally.");

                var appearanceSection = page.Items
                    .OfType<SettingsSection>()
                    .Single(section =>
                        string.Equals(
                            section.Value as string,
                            "appearance",
                            StringComparison.Ordinal));
                Assert.IsTrue(page.Select(appearanceSection));
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(saveButton.IsEffectivelyVisible);
                Assert.IsTrue(appearance.HasChanges);
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
                Palette.Apply(dark: false);
            }
        });
    }

    private static T FindNamed<T>(Visual root, string name)
        where T : Control
    {
        return root.GetVisualDescendants()
            .OfType<T>()
            .Single(control => control.Name == name);
    }

    private sealed class StubHttpMessageHandler(string releaseUri)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.Found)
                {
                    RequestMessage = request,
                    Headers =
                    {
                        Location = new Uri(releaseUri, UriKind.Absolute),
                    },
                });
        }
    }
}
