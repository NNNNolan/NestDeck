using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Xml.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Models.Updates;
using NestDeck.Platform;
using NestDeck.Resources;
using NestDeck.ViewModels.Settings;

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class ApplicationUpdateTests
{
    private const string ExpectedRepositoryPath = "/NNNNolan/NestDeck";
    private const string ExpectedRepositoryUrl = "https://github.com" + ExpectedRepositoryPath;

    private CultureInfo _originalCulture = null!;

    [TestInitialize]
    public void Initialize()
    {
        _originalCulture = Strings.Culture;
    }

    [TestCleanup]
    public void Cleanup()
    {
        Strings.UseCulture(_originalCulture);
    }

    [TestMethod]
    public void ApplicationInfo_VersionComesFromProjectVersion()
    {
        var repositoryRoot = FindRepositoryRoot();
        var project = XDocument.Load(Path.Combine(repositoryRoot, "Directory.Build.props"));
        var projectVersion = project
            .Descendants("Version")
            .Single()
            .Value
            .Trim();

        Assert.IsTrue(ReleaseVersion.TryParse(projectVersion, out _));
        Assert.AreEqual("NestDeck", typeof(App).Assembly.GetName().Name);
        Assert.AreEqual("NestDeck", Strings.Get("AppTitle"));
        Assert.AreEqual(projectVersion, ApplicationInfo.Version);
        Assert.AreEqual("NNNNolan", ApplicationInfo.Author);
        Assert.AreEqual(ExpectedRepositoryUrl, ApplicationInfo.RepositoryUrl);
    }

    [DataTestMethod]
    [DataRow("0.0.14", "0.0.13", 1)]
    [DataRow("v0.0.13", "0.0.13", 0)]
    [DataRow("0.0.12", "0.0.13", -1)]
    [DataRow("0.0.14-beta.1", "0.0.13", 1)]
    [DataRow("0.0.14-beta.1", "0.0.14", -1)]
    [DataRow("0.0.14-beta.2", "0.0.14-beta.1", 1)]
    [DataRow("0.0.14-alpha", "0.0.14-beta", -1)]
    [DataRow("0.0.14-1", "0.0.14-alpha", -1)]
    [DataRow("0.0.14-10", "0.0.14-2", 1)]
    [DataRow("0.0.14+build.1", "0.0.14+build.2", 0)]
    [DataRow("1.0.0", "0.99.99", 1)]
    public void ReleaseVersion_ComparesSemVerPrecedence(
        string left,
        string right,
        int expected)
    {
        Assert.IsTrue(ReleaseVersion.TryParse(left, out var leftVersion));
        Assert.IsTrue(ReleaseVersion.TryParse(right, out var rightVersion));

        Assert.AreEqual(
            expected,
            Math.Sign(leftVersion.CompareTo(rightVersion)));
    }

    [DataTestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("v")]
    [DataRow("0.0")]
    [DataRow("0.0.13.0")]
    [DataRow("0.0.013")]
    [DataRow("v0.0.13-")]
    [DataRow("v0.0.13+")]
    [DataRow("v0.0.13-alpha.01")]
    [DataRow("v0.0.13-alpha..1")]
    [DataRow("latest")]
    public void ReleaseVersion_RejectsInvalidValues(string? value)
    {
        Assert.IsFalse(ReleaseVersion.TryParse(value, out _));
    }

    [TestMethod]
    public async Task CheckAsync_NewerReleaseTag_ReturnsDownloadAddress()
    {
        const string tag = "v0.0.14";
        const string notes = "## English\n\nFixed tabs.\n\n## 简体中文\n\n修复页签。";
        var handler = new StubHttpMessageHandler(request =>
            request.RequestUri!.AbsoluteUri == ApplicationInfo.LatestReleaseUrl
                ? Redirect($"{ExpectedRepositoryUrl}/releases/tag/{tag}")
                : new HttpResponseMessage { Content = new StringContent(notes) });
        var service = new ApplicationUpdateService(handler, "0.0.13");

        var result = await service.CheckAsync();

        Assert.AreEqual(
            UpdateCheckStatus.UpdateAvailable,
            result.Status);
        Assert.AreEqual("0.0.14", result.LatestVersion);
        Assert.AreEqual(
            $"{ExpectedRepositoryUrl}/releases/tag/{tag}",
            result.ReleaseUri?.AbsoluteUri);
        Assert.AreEqual(notes, result.ReleaseNotes);
        Assert.AreEqual(2, handler.Requests.Count);
        Assert.AreEqual("https://raw.githubusercontent.com/NNNNolan/NestDeck/refs/tags/v0.0.14/changelogs/release-notes-0.0.14.md",
            handler.Requests[1].Uri?.AbsoluteUri);
        var request = handler.Requests[0];
        Assert.AreEqual(HttpMethod.Get, request.Method);
        Assert.AreEqual(
            ExpectedRepositoryUrl + "/releases/latest",
            request.Uri?.AbsoluteUri);
        Assert.AreEqual("NestDeck/0.0.13", request.UserAgent);
    }

    [TestMethod]
    public async Task ManualCheck_CurrentVersionShowsOnlySelectedLanguageWithoutAnotherRequest()
    {
        Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
        using var handler = new StubHttpMessageHandler(request =>
            request.RequestUri!.AbsoluteUri == ApplicationInfo.LatestReleaseUrl
                ? Redirect(ApplicationInfo.ReleaseTagUrlPrefix + "v1.0.10")
                : new HttpResponseMessage { Content = new StringContent("\uFEFF## English\r\n### Tabs\r\n- Fixed.\r\n## 简体中文\r\n### 页签\r\n- 已修复。\r\n## Downloads / 下载\r\nfile.exe") });
        using var updates = new ApplicationUpdateViewModel(new ApplicationUpdateService(handler, "1.0.10"));
        Assert.IsFalse(await updates.CheckOnStartupAsync());
        Assert.AreEqual(1, handler.Requests.Count);
        Assert.IsFalse(updates.ShowReleaseNotes);
        await updates.CheckForUpdatesCommand.ExecuteAsync(null);
        Assert.IsFalse(updates.HasAvailableUpdate);
        Assert.IsTrue(updates.ShowReleaseNotes);
        Assert.AreEqual("### 页签" + Environment.NewLine + "- 已修复。", updates.ReleaseNotes);
        Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
        Assert.AreEqual("### Tabs" + Environment.NewLine + "- Fixed.", updates.ReleaseNotes);
        Assert.AreEqual(3, handler.Requests.Count);
    }

    [TestMethod]
    [DataRow(404)]
    [DataRow(200)]
    public async Task MissingLocalizedNotes_StillAllowsUpdate(int status)
    {
        Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
        using var handler = new StubHttpMessageHandler(request =>
            request.RequestUri!.AbsoluteUri == ApplicationInfo.LatestReleaseUrl
                ? Redirect(ApplicationInfo.ReleaseTagUrlPrefix + "v1.0.10")
                : new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent("## English\nEnglish only") });
        using var updates = new ApplicationUpdateViewModel(new ApplicationUpdateService(handler, "1.0.9"));
        Assert.IsTrue(await updates.CheckOnStartupAsync());
        Assert.IsTrue(updates.InstallUpdateCommand.CanExecute(null));
        Assert.AreEqual(Strings.Get("SettingsAboutNotesUnavailable"), updates.ReleaseNotes);
    }

    [TestMethod]
    public async Task CheckAsync_RelativeRedirect_ResolvesReleaseTag()
    {
        var handler = new StubHttpMessageHandler(_ =>
            Redirect(ExpectedRepositoryPath + "/releases/tag/v0.0.14"));
        var service = new ApplicationUpdateService(handler, "0.0.13");

        var result = await service.CheckAsync();

        Assert.AreEqual(
            UpdateCheckStatus.UpdateAvailable,
            result.Status);
        Assert.AreEqual(
            ExpectedRepositoryUrl + "/releases/tag/v0.0.14",
            result.ReleaseUri?.AbsoluteUri);
    }

    [DataTestMethod]
    [DataRow("v0.0.13")]
    [DataRow("v0.0.12")]
    public async Task CheckAsync_SameOrOlderRelease_ReturnsUpToDate(
        string tag)
    {
        var handler = new StubHttpMessageHandler(_ =>
            Redirect($"{ExpectedRepositoryUrl}/releases/tag/{tag}"));
        var service = new ApplicationUpdateService(handler, "0.0.13");

        var result = await service.CheckAsync();

        Assert.AreEqual(UpdateCheckStatus.UpToDate, result.Status);
        Assert.IsNull(result.ReleaseUri);
    }

    [TestMethod]
    public async Task CheckAsync_MissingRelease_ReturnsNoRelease()
    {
        var notFound = new ApplicationUpdateService(
            new StubHttpMessageHandler(_ =>
                new HttpResponseMessage(HttpStatusCode.NotFound)),
            "0.0.13");
        var redirect = new ApplicationUpdateService(
            new StubHttpMessageHandler(_ =>
                Redirect(ExpectedRepositoryUrl + "/releases")),
            "0.0.13");

        Assert.AreEqual(
            UpdateCheckStatus.NoRelease,
            (await notFound.CheckAsync()).Status);
        Assert.AreEqual(
            UpdateCheckStatus.NoRelease,
            (await redirect.CheckAsync()).Status);
    }

    [TestMethod]
    public async Task CheckAsync_InvalidResponses_ThrowExpectedFailures()
    {
        var invalidTag = new ApplicationUpdateService(
            new StubHttpMessageHandler(_ =>
                Redirect(ExpectedRepositoryUrl + "/releases/tag/latest")),
            "0.0.13");
        var foreignHost = new ApplicationUpdateService(
            new StubHttpMessageHandler(_ =>
                Redirect($"https://example.com{ExpectedRepositoryPath}/releases/tag/v0.0.14")),
            "0.0.13");
        var missingTag = new ApplicationUpdateService(
            new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)),
            "0.0.13");

        await Assert.ThrowsExactlyAsync<InvalidDataException>(
            () => invalidTag.CheckAsync());
        await Assert.ThrowsExactlyAsync<HttpRequestException>(
            () => foreignHost.CheckAsync());
        await Assert.ThrowsExactlyAsync<InvalidDataException>(
            () => missingTag.CheckAsync());
    }

    [TestMethod]
    public async Task ViewModel_OnlyDownloadsAfterConfirmationAndLaunchesVerifiedInstaller()
    {
        var fileName = ApplicationUpdateService.WindowsInstallerName("1.0.2", RuntimeInformation.ProcessArchitecture);
        var bytes = "test installer"u8.ToArray();
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        var root = ExpectedRepositoryUrl + "/releases/download/v1.0.2/";
        using var handler = new StubHttpMessageHandler(request =>
        {
            var uri = request.RequestUri!.AbsoluteUri;
            if (uri == ApplicationInfo.LatestReleaseUrl)
            {
                return Redirect(ApplicationInfo.ReleaseTagUrlPrefix + "v1.0.2");
            }

            if (request.RequestUri.Host == "raw.githubusercontent.com")
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (uri == root + "SHA256SUMS.txt")
            {
                return new HttpResponseMessage { Content = new StringContent($"{hash}  {fileName}\n") };
            }

            if (uri == root + fileName)
            {
                return Redirect("https://release-assets.githubusercontent.com/asset");
            }

            Assert.AreEqual("https://release-assets.githubusercontent.com/asset", uri);
            return new HttpResponseMessage { Content = new ByteArrayContent(bytes) };
        });
        var confirm = false;
        var exit = false;
        ProcessStartInfo? launched = null;
        using var updates = new ApplicationUpdateViewModel(
            new ApplicationUpdateService(handler, "1.0.1")
            {
                Target = new UpdateTarget(UpdateKind.Windows, RuntimeInformation.ProcessArchitecture, "NestDeck.exe"),
            },
            _ => Assert.Fail("Update opened the browser."),
            start => launched = start)
        {
            ConfirmUpdateAsync = version => Task.FromResult(confirm && version == "1.0.2"),
            InstallStarted = restart =>
            {
                Assert.IsNull(restart);
                exit = true;
            },
        };

        Assert.IsTrue(await updates.CheckOnStartupAsync());
        Assert.IsFalse(await updates.CheckOnStartupAsync());
        await updates.InstallUpdateCommand.ExecuteAsync(null);
        Assert.AreEqual(2, handler.Requests.Count);
        Assert.AreEqual("raw.githubusercontent.com", handler.Requests[1].Uri?.Host);
        Assert.IsFalse(exit);
        Assert.IsNull(launched);
        confirm = true;
        await updates.InstallUpdateCommand.ExecuteAsync(null);
        Assert.IsNotNull(launched);
        try
        {
            Assert.IsTrue(exit);
            Assert.AreEqual(fileName, Path.GetFileName(launched!.FileName));
            CollectionAssert.AreEqual(bytes, await File.ReadAllBytesAsync(launched.FileName));
            Assert.IsFalse(launched.UseShellExecute);
            CollectionAssert.Contains(launched.ArgumentList, "/SILENT");
            CollectionAssert.Contains(launched.ArgumentList, "/NORESTART");
            CollectionAssert.Contains(launched.ArgumentList, $"/RemoteUpdate={Environment.ProcessId}");
            Assert.IsFalse(updates.InstallUpdateCommand.CanExecute(null));
        }
        finally
        {
            File.Delete(launched.FileName);
            Directory.Delete(launched.WorkingDirectory);
        }
    }

    [TestMethod]
    [DataRow("mismatch")]
    [DataRow("missing")]
    [DataRow("redirect")]
    public async Task Update_InvalidDownloadNeverLaunchesOrExits(string failure)
    {
        var name = ApplicationUpdateService.WindowsInstallerName("1.0.2", RuntimeInformation.ProcessArchitecture);
        using var handler = new StubHttpMessageHandler(request =>
        {
            if (request.RequestUri!.AbsoluteUri == ApplicationInfo.LatestReleaseUrl)
            {
                return Redirect(ApplicationInfo.ReleaseTagUrlPrefix + "v1.0.2");
            }

            if (request.RequestUri.Host == "raw.githubusercontent.com")
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (request.RequestUri.AbsolutePath.EndsWith("SHA256SUMS.txt", StringComparison.Ordinal))
            {
                var manifest = failure == "missing" ? "invalid" : new string('0', 64) + "  " + name;
                return new HttpResponseMessage { Content = new StringContent(manifest) };
            }

            Assert.AreNotEqual("missing", failure);
            Assert.AreEqual("github.com", request.RequestUri.Host);
            return failure == "redirect"
                ? Redirect("https://example.com/installer.exe")
                : new HttpResponseMessage { Content = new StringContent("tampered") };
        });
        using var updates = new ApplicationUpdateViewModel(
            new ApplicationUpdateService(handler, "1.0.1")
            {
                Target = new UpdateTarget(UpdateKind.Windows, RuntimeInformation.ProcessArchitecture, "NestDeck.exe"),
            },
            launch: _ => Assert.Fail("Started an invalid package."))
        {
            ConfirmUpdateAsync = _ => Task.FromResult(true),
            InstallStarted = _ => Assert.Fail("Exited after a failed update."),
        };
        await updates.CheckForUpdatesCommand.ExecuteAsync(null);
        Assert.IsTrue(updates.IsStatusError);
        Assert.IsTrue(updates.InstallUpdateCommand.CanExecute(null));
        Assert.IsTrue(updates.CanCheckUpdates);
    }

    [TestMethod]
    public async Task ViewModel_ManualCheckUpdatesStatusAndRecoversFromFailure()
    {
        Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
        var fail = true;
        var handler = new StubHttpMessageHandler(_ =>
            fail
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : Redirect(ExpectedRepositoryUrl + "/releases/tag/v0.0.14"));
        using var viewModel = new ApplicationUpdateViewModel(
            new ApplicationUpdateService(handler, "0.0.13"),
            _ => { });

        await viewModel.CheckForUpdatesCommand.ExecuteAsync(null);

        Assert.IsTrue(viewModel.IsStatusError);
        Assert.AreEqual("检查更新失败，请稍后重试", viewModel.StatusText);
        Assert.IsFalse(viewModel.HasAvailableUpdate);

        fail = false;
        await viewModel.CheckForUpdatesCommand.ExecuteAsync(null);

        Assert.IsFalse(viewModel.IsStatusError);
        Assert.AreEqual("发现新版本 0.0.14", viewModel.StatusText);
        Assert.IsTrue(viewModel.HasAvailableUpdate);
    }

    [TestMethod]
    public async Task ViewModel_ManualCheckWithoutRelease_ShowsNoRelease()
    {
        Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
        var handler = new StubHttpMessageHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.NotFound));
        using var viewModel = new ApplicationUpdateViewModel(
            new ApplicationUpdateService(handler, "0.0.13"),
            _ => { });

        await viewModel.CheckForUpdatesCommand.ExecuteAsync(null);

        Assert.IsFalse(viewModel.IsStatusError);
        Assert.AreEqual("未找到已发布的版本", viewModel.StatusText);
        Assert.IsFalse(viewModel.HasAvailableUpdate);
    }

    [TestMethod]
    [DataRow(Architecture.X64, "NestDeck-1.0.2-win-x64-setup.exe")]
    [DataRow(Architecture.Arm64, "NestDeck-1.0.2-win-arm64-setup.exe")]
    public void Update_SelectsOfflineInstaller(Architecture architecture, string expected)
    {
        Assert.AreEqual(expected, ApplicationUpdateService.WindowsInstallerName("1.0.2", architecture));
    }

    [TestMethod]
    public async Task ViewModel_DisposeCancelsDownloadWithoutLaunching()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new BlockingHttpMessageHandler(entered, releaseAvailable: true);
        using var updates = new ApplicationUpdateViewModel(
            new ApplicationUpdateService(handler, "1.0.1"),
            launch: _ => Assert.Fail("Installer started during shutdown."))
        {
            ConfirmUpdateAsync = _ => Task.FromResult(true),
            InstallStarted = _ => Assert.Fail("Shutdown requested twice."),
        };
        var check = updates.CheckForUpdatesCommand.ExecuteAsync(null);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsFalse(updates.CanCheckUpdates);
        Assert.IsFalse(updates.InstallUpdateCommand.CanExecute(null));
        updates.Dispose();
        await check.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsFalse(updates.IsStatusError);
    }

    [TestMethod]
    public async Task ViewModel_DisposeCancelsInFlightCheck()
    {
        var entered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new BlockingHttpMessageHandler(entered);
        var viewModel = new ApplicationUpdateViewModel(
            new ApplicationUpdateService(handler, "0.0.13"),
            _ => { });

        var check = viewModel.CheckOnStartupAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        viewModel.Dispose();

        Assert.IsFalse(await check.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.IsFalse(viewModel.CanCheckUpdates);
        Assert.IsFalse(viewModel.CheckForUpdatesCommand.CanExecute(null));
    }

    [TestMethod]
    public void SystemBrowser_OnlyAcceptsHttpsLinks()
    {
        var uri = new Uri(ExpectedRepositoryUrl);

        Assert.ThrowsExactly<InvalidOperationException>(
            () => SystemBrowser.Open(new Uri("http://example.com")));
        var start = SystemBrowser.CreateStartInfo(uri);
        if (OperatingSystem.IsWindows())
        {
            Assert.IsTrue(start.UseShellExecute);
            Assert.AreEqual(uri.AbsoluteUri, start.FileName);
        }
        else
        {
            Assert.AreEqual(uri.AbsoluteUri, start.ArgumentList.Single());
        }
    }

    private static HttpResponseMessage Redirect(string location)
    {
        return new HttpResponseMessage(HttpStatusCode.Found)
        {
            Headers =
            {
                Location = new Uri(location, UriKind.RelativeOrAbsolute),
            },
        };
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "NestDeck.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new DirectoryNotFoundException(
            "Could not locate the repository root.");
    }

    private sealed record CapturedRequest(
        HttpMethod Method,
        Uri? Uri,
        string UserAgent);

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, HttpResponseMessage> respond)
        : HttpMessageHandler
    {
        public List<CapturedRequest> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(
                new CapturedRequest(
                    request.Method,
                    request.RequestUri,
                    request.Headers.UserAgent.ToString()));
            var response = respond(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    private sealed class BlockingHttpMessageHandler(
        TaskCompletionSource entered, bool releaseAvailable = false)
        : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (releaseAvailable && request.RequestUri!.AbsoluteUri == ApplicationInfo.LatestReleaseUrl)
            {
                return Redirect(ApplicationInfo.ReleaseTagUrlPrefix + "v1.0.2");
            }

            if (request.RequestUri!.Host == "raw.githubusercontent.com")
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new UnreachableException();
        }
    }
}
