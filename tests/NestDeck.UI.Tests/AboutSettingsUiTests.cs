using System.Globalization;
using System.Net;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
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
            "NestDeck.UI.Tests",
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
    public Task UpdateDialog_LongNotesScrollAboveConfirmationAndCancel()
    {
        return UiTestRunner.RunAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
            Palette.Apply(dark: false);
            var window = new ArcWindow { Width = 850, Height = 600, Content = new Grid() };
            Palette.AttachWindow(window);
            try
            {
                window.Show();
                var notes = string.Join("\n", Enumerable.Repeat("- 优化会话内存回收", 40));
                var result = App.ConfirmUpdateAsync(window, "1.0.10", notes);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                ScrollViewer? scroll;
                do
                {
                    await Task.Delay(20, timeout.Token);
                    Dispatcher.UIThread.RunJobs();
                    scroll = window.GetVisualDescendants().OfType<ScrollViewer>()
                        .SingleOrDefault(view => view.Content is Markdown { IsDocumentReady: true });
                } while (scroll is null || scroll.Extent.Height <= scroll.Viewport.Height);

                Assert.IsTrue(scroll.Viewport.Height > 0);
                Assert.AreEqual(notes, ((Markdown)scroll.Content!).Text);
                Assert.IsTrue(window.GetVisualDescendants().OfType<TextBlock>().Any(text =>
                    text.IsEffectivelyVisible && text.Text == Strings.Get("SettingsAboutUpdateConfirm")));
                var cancel = window.GetVisualDescendants().OfType<TKCode.Arc.Button>().Single(button =>
                    button.IsEffectivelyVisible && Equals(button.Content, Strings.Get("Cancel")));
                await SftpFileActionUiTests.ClickAsync(window, cancel);
                Assert.IsFalse(await result.WaitAsync(timeout.Token));
            }
            finally
            {
                window.Close();
            }
        });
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
                ApplicationInfo.ReleaseTagUrlPrefix + "v1.0.2");
            using var updates = new ApplicationUpdateViewModel(
                new ApplicationUpdateService(handler, "1.0.1"),
                opened.Add);
            var prompts = 0;
            updates.ConfirmUpdateAsync = _ =>
            {
                prompts++;
                return Task.FromResult(false);
            };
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
                Assert.AreEqual(9, navItems.Length);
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
                    ApplicationInfo.Version,
                    FindNamed<SelectableTextBlock>(
                        window,
                        "AboutVersionText").Text);
                Assert.AreEqual(
                    "NNNNolan",
                    FindNamed<SelectableTextBlock>(
                        window,
                        "AboutAuthorText").Text);
                Assert.AreEqual(
                    ApplicationInfo.RepositoryUrl,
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
                    "AboutInstallUpdateButton");
                Assert.IsFalse(releaseButton.IsVisible);

                await updates.CheckForUpdatesCommand.ExecuteAsync(null);
                Dispatcher.UIThread.RunJobs();

                Assert.AreEqual("发现新版本 1.0.2", status.Text);
                var notes = FindNamed<Markdown>(window, "AboutReleaseNotes");
                Assert.IsTrue(notes.IsEffectivelyVisible);
                Assert.AreEqual("- 改进连接", notes.Text);
                Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual("- Improved connections", notes.Text);
                Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(1, prompts);
                Assert.IsTrue(releaseButton.IsVisible);
                Assert.AreEqual(updates.UpdateActionText, releaseButton.Content);
                releaseButton.Command!.Execute(null);
                Assert.AreEqual(2, prompts);
                FindNamed<TKCode.Arc.Button>(
                    window,
                    "AboutOpenRepositoryButton")
                    .Command!
                    .Execute(null);
                CollectionAssert.AreEqual(
                    new[]
                    {
                        ApplicationInfo.RepositoryUrl,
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
            if (request.RequestUri!.Host == "raw.githubusercontent.com")
            {
                return Task.FromResult(new HttpResponseMessage
                {
                    Content = new StringContent("## English\n- Improved connections\n## 简体中文\n- 改进连接")
                });
            }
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
