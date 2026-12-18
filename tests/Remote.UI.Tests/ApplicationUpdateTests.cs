using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Xml.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Remote.UI.Models.Updates;
using Remote.UI.Platform;
using Remote.UI.Resources;
using Remote.UI.ViewModels.Settings;

namespace Remote.UI.Tests;

[TestClass]
public sealed class ApplicationUpdateTests
{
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
        var project = XDocument.Load(
            Path.Combine(
                repositoryRoot,
                "src",
                "Remote.UI",
                "Remote.UI.csproj"));
        var projectVersion = project
            .Descendants("Version")
            .Single()
            .Value
            .Trim();

        Assert.AreEqual("0.0.13", projectVersion);
        Assert.AreEqual(projectVersion, ApplicationInfo.Version);
        Assert.AreEqual("NNNNolan", ApplicationInfo.Author);
        Assert.AreEqual(
            "https://github.com/NNNNolan/Remote",
            ApplicationInfo.RepositoryUrl);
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
        var handler = new StubHttpMessageHandler(_ =>
            Redirect($"https://github.com/NNNNolan/Remote/releases/tag/{tag}"));
        var service = new ApplicationUpdateService(handler, "0.0.13");

        var result = await service.CheckAsync();

        Assert.AreEqual(
            UpdateCheckStatus.UpdateAvailable,
            result.Status);
        Assert.AreEqual("0.0.14", result.LatestVersion);
        Assert.AreEqual(
            $"https://github.com/NNNNolan/Remote/releases/tag/{tag}",
            result.ReleaseUri?.AbsoluteUri);
        var request = handler.Requests.Single();
        Assert.AreEqual(HttpMethod.Get, request.Method);
        Assert.AreEqual(
            "https://github.com/NNNNolan/Remote/releases/latest",
            request.Uri?.AbsoluteUri);
        Assert.AreEqual("Remote/0.0.13", request.UserAgent);
    }

    [TestMethod]
    public async Task CheckAsync_RelativeRedirect_ResolvesReleaseTag()
    {
        var handler = new StubHttpMessageHandler(_ =>
            Redirect("/NNNNolan/Remote/releases/tag/v0.0.14"));
        var service = new ApplicationUpdateService(handler, "0.0.13");

        var result = await service.CheckAsync();

        Assert.AreEqual(
            UpdateCheckStatus.UpdateAvailable,
            result.Status);
        Assert.AreEqual(
            "https://github.com/NNNNolan/Remote/releases/tag/v0.0.14",
            result.ReleaseUri?.AbsoluteUri);
    }

    [DataTestMethod]
    [DataRow("v0.0.13")]
    [DataRow("v0.0.12")]
    public async Task CheckAsync_SameOrOlderRelease_ReturnsUpToDate(
        string tag)
    {
        var handler = new StubHttpMessageHandler(_ =>
            Redirect($"https://github.com/NNNNolan/Remote/releases/tag/{tag}"));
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
                Redirect("https://github.com/NNNNolan/Remote/releases")),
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
                Redirect("https://github.com/NNNNolan/Remote/releases/tag/latest")),
            "0.0.13");
        var foreignHost = new ApplicationUpdateService(
            new StubHttpMessageHandler(_ =>
                Redirect("https://example.com/NNNNolan/Remote/releases/tag/v0.0.14")),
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
    public async Task ViewModel_StartupCheckRunsOnceAndOpensReleasePage()
    {
        var opened = new List<Uri>();
        var handler = new StubHttpMessageHandler(_ =>
            Redirect("https://github.com/NNNNolan/Remote/releases/tag/v0.0.14"));
        using var viewModel = new ApplicationUpdateViewModel(
            new ApplicationUpdateService(handler, "0.0.13"),
            opened.Add);

        Assert.IsTrue(await viewModel.CheckOnStartupAsync());
        Assert.IsFalse(await viewModel.CheckOnStartupAsync());
        Assert.AreEqual(1, handler.Requests.Count);
        Assert.AreEqual("0.0.14", viewModel.LatestVersion);
        Assert.AreEqual(
            "https://github.com/NNNNolan/Remote/releases/tag/v0.0.14",
            viewModel.ReleaseUrl);
        Assert.IsTrue(viewModel.HasAvailableUpdate);
        Assert.AreEqual(
            Strings.Format("SettingsAboutUpdateAvailable", "0.0.14"),
            viewModel.StatusText);

        Assert.IsTrue(viewModel.OpenReleaseCommand.CanExecute(null));
        viewModel.OpenReleaseCommand.Execute(null);
        viewModel.OpenRepositoryCommand.Execute(null);

        CollectionAssert.AreEqual(
            new[]
            {
                "https://github.com/NNNNolan/Remote/releases/tag/v0.0.14",
                "https://github.com/NNNNolan/Remote",
            },
            opened.Select(uri => uri.AbsoluteUri).ToArray());
    }

    [TestMethod]
    public async Task ViewModel_ManualCheckUpdatesStatusAndRecoversFromFailure()
    {
        Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
        var fail = true;
        var handler = new StubHttpMessageHandler(_ =>
            fail
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : Redirect("https://github.com/NNNNolan/Remote/releases/tag/v0.0.14"));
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
        var uri = new Uri("https://github.com/NNNNolan/Remote");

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
            if (File.Exists(Path.Combine(directory.FullName, "Remote.slnx")))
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
        TaskCompletionSource entered)
        : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new UnreachableException();
        }
    }
}
