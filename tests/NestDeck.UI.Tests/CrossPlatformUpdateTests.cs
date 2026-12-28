using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Platform;
using NestDeck.ViewModels.Settings;

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class CrossPlatformUpdateTests
{
    [DataTestMethod]
    [DataRow("Windows", Architecture.X64, "NestDeck-1.0.2-win-x64-setup.exe")]
    [DataRow("Windows", Architecture.Arm64, "NestDeck-1.0.2-win-arm64-setup.exe")]
    [DataRow("MacBundle", Architecture.X64, "NestDeck-1.0.2-osx-x64.tar.gz")]
    [DataRow("MacBundle", Architecture.Arm64, "NestDeck-1.0.2-osx-arm64.tar.gz")]
    [DataRow("Portable", Architecture.X64, "NestDeck-1.0.2-linux-x64.tar.gz")]
    [DataRow("Portable", Architecture.Arm64, "NestDeck-1.0.2-linux-arm64.tar.gz")]
    [DataRow("AppImage", Architecture.X64, "NestDeck-1.0.2-x86_64.AppImage")]
    [DataRow("AppImage", Architecture.Arm64, "NestDeck-1.0.2-aarch64.AppImage")]
    [DataRow("Deb", Architecture.X64, "nestdeck_1.0.2_amd64.deb")]
    [DataRow("Deb", Architecture.Arm64, "nestdeck_1.0.2_arm64.deb")]
    [DataRow("Rpm", Architecture.X64, "nestdeck-1.0.2-1.x86_64.rpm")]
    [DataRow("Rpm", Architecture.Arm64, "nestdeck-1.0.2-1.aarch64.rpm")]
    public void AssetName_MatchesPublishedReleaseAsset(
        string kind, Architecture architecture, string expected)
    {
        var target = new UpdateTarget(Enum.Parse<UpdateKind>(kind), architecture, "nestdeck-asset");

        Assert.AreEqual(expected, target.AssetName("1.0.2"));
    }

    [TestMethod]
    public void AssetName_UsesPrereleaseVersionAndRejectsUnsupportedArchitecture()
    {
        var target = new UpdateTarget(UpdateKind.MacBundle, Architecture.Arm64, "NestDeck.app");

        Assert.AreEqual("NestDeck-1.0.2-beta.1-osx-arm64.tar.gz", target.AssetName("1.0.2-beta.1"));
        Assert.ThrowsExactly<PlatformNotSupportedException>(
            () => new UpdateTarget(UpdateKind.Portable, Architecture.X86, "nestdeck").AssetName("1.0.2"));
    }

    [DataTestMethod]
    [DataRow("MacBundle", Architecture.X64)]
    [DataRow("MacBundle", Architecture.Arm64)]
    [DataRow("Portable", Architecture.X64)]
    [DataRow("Portable", Architecture.Arm64)]
    [DataRow("AppImage", Architecture.X64)]
    [DataRow("AppImage", Architecture.Arm64)]
    [DataRow("Deb", Architecture.X64)]
    [DataRow("Deb", Architecture.Arm64)]
    [DataRow("Rpm", Architecture.X64)]
    [DataRow("Rpm", Architecture.Arm64)]
    public async Task InstallAsync_VerifiesPublishedUnixAssetBeforeInstalling(
        string kind, Architecture architecture)
    {
        var target = new UpdateTarget(Enum.Parse<UpdateKind>(kind), architecture, "/tmp/nestdeck-install-target");
        var fileName = target.AssetName("1.0.2");
        var bytes = Encoding.UTF8.GetBytes("verified " + fileName);
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        var root = ApplicationInfo.RepositoryUrl + "/releases/download/v1.0.2/";
        using var handler = new StubHandler(request =>
        {
            var uri = request.RequestUri!.AbsoluteUri;
            if (uri == root + "SHA256SUMS.txt")
            {
                var manifest = new string('1', 64) + "  another-asset.deb\n" + hash + "  " + fileName + "\n";
                return new HttpResponseMessage { Content = new StringContent(manifest) };
            }

            Assert.AreEqual(root + fileName, uri);
            return new HttpResponseMessage { Content = new ByteArrayContent(bytes) };
        });
        string? temporaryPath = null;
        var installed = 0;
        var service = new ApplicationUpdateService(
            handler, "1.0.1",
            async (file, selected, token) =>
            {
                Assert.AreEqual(target, selected);
                temporaryPath = file.Name;
                using var memory = new MemoryStream();
                await file.CopyToAsync(memory, token);
                CollectionAssert.AreEqual(bytes, memory.ToArray());
                installed++;
                return new ProcessStartInfo(selected.Destination);
            })
        {
            Target = target,
        };

        var restart = await service.InstallAsync(
            new Uri(ApplicationInfo.ReleaseTagUrlPrefix + "v1.0.2"),
            _ => Assert.Fail("Started a Unix package as a Windows installer."),
            CancellationToken.None);

        Assert.AreEqual(1, installed);
        Assert.AreEqual(target.Destination, restart?.FileName);
        Assert.IsFalse(File.Exists(temporaryPath));
        Assert.IsFalse(Directory.Exists(Path.GetDirectoryName(temporaryPath)));
    }

    [TestMethod]
    public async Task ViewModel_UnixUpdatePassesRestartToShutdownWithoutOpeningBrowser()
    {
        var fileName = "NestDeck-1.0.2-linux-x64.tar.gz";
        var bytes = "verified update"u8.ToArray();
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        var root = ApplicationInfo.RepositoryUrl + "/releases/download/v1.0.2/";
        using var handler = new StubHandler(request =>
        {
            var uri = request.RequestUri!.AbsoluteUri;
            if (uri == ApplicationInfo.LatestReleaseUrl)
            {
                return new HttpResponseMessage(HttpStatusCode.Found)
                {
                    Headers = { Location = new Uri(ApplicationInfo.ReleaseTagUrlPrefix + "v1.0.2") },
                };
            }

            if (request.RequestUri.Host == "raw.githubusercontent.com")
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (uri == root + "SHA256SUMS.txt")
            {
                return new HttpResponseMessage { Content = new StringContent($"{hash}  {fileName}\n") };
            }

            Assert.AreEqual(root + fileName, uri);
            return new HttpResponseMessage { Content = new ByteArrayContent(bytes) };
        });
        var target = new UpdateTarget(UpdateKind.Portable, Architecture.X64, "/home/user/NestDeck/NestDeck-linux-x64");
        var service = new ApplicationUpdateService(
            handler, "1.0.1", (_, selected, _) => Task.FromResult<ProcessStartInfo?>(new(selected.Destination)))
        {
            Target = target,
        };
        ProcessStartInfo? restart = null;
        var confirmations = 0;
        using var updates = new ApplicationUpdateViewModel(service, _ => Assert.Fail("Update opened the browser."))
        {
            ConfirmUpdateAsync = _ =>
            {
                confirmations++;
                return Task.FromResult(confirmations > 1);
            },
            InstallStarted = selected => restart = selected,
        };

        await updates.CheckForUpdatesCommand.ExecuteAsync(null);
        Assert.AreEqual(1, confirmations);
        Assert.IsNull(restart);

        await updates.InstallUpdateCommand.ExecuteAsync(null);
        Assert.AreEqual(2, confirmations);
        Assert.AreEqual(target.Destination, restart?.FileName);
        Assert.IsTrue(updates.InstallUpdateCommand.CanExecute(null) == false);
    }

    [TestMethod]
    public async Task ExtractPortable_OnlyInstallsExpectedBinary()
    {
        using var workspace = new TemporaryWorkspace();
        using var archive = workspace.Archive("NestDeck-1.0.2-linux-x64.tar.gz",
            Regular("NestDeck-1.0.2-linux-x64/NestDeck-linux-x64", "new binary"),
            Symlink("NestDeck-1.0.2-linux-x64/nestdeck", "NestDeck-linux-x64"),
            Regular("NestDeck-1.0.2-linux-x64/other", "unrelated file"));
        var target = new UpdateTarget(UpdateKind.Portable, Architecture.X64, "/home/user/NestDeck-linux-x64");
        var stage = Path.Combine(workspace.Path, "staged");

        await target.ExtractAsync(archive, stage, CancellationToken.None);

        Assert.AreEqual("new binary", await File.ReadAllTextAsync(Path.Combine(stage, "NestDeck-linux-x64")));
        Assert.AreEqual("NestDeck-linux-x64", AssertSingleFile(stage));
    }

    [TestMethod]
    public async Task ExtractMacBundle_PreservesBundleFilesAndExecutableMode()
    {
        using var workspace = new TemporaryWorkspace();
        using var archive = workspace.Archive("NestDeck-1.0.2-osx-arm64.tar.gz",
            Regular("NestDeck.app/Contents/Info.plist", "<plist/>"),
            Regular("NestDeck.app/Contents/MacOS/NestDeck-osx-arm64", "new app"),
            Regular("LICENSES.txt", "root license"));
        var target = new UpdateTarget(UpdateKind.MacBundle, Architecture.Arm64, "/Applications/NestDeck.app");
        var stage = Path.Combine(workspace.Path, "staged");

        await target.ExtractAsync(archive, stage, CancellationToken.None);

        var executable = Path.Combine(stage, "NestDeck.app", "Contents", "MacOS", "NestDeck-osx-arm64");
        Assert.AreEqual("new app", await File.ReadAllTextAsync(executable));
        Assert.AreEqual("<plist/>", await File.ReadAllTextAsync(
            Path.Combine(stage, "NestDeck.app", "Contents", "Info.plist")));
        Assert.IsFalse(File.Exists(Path.Combine(stage, "LICENSES.txt")));
        if (!OperatingSystem.IsWindows())
        {
            Assert.IsTrue(File.GetUnixFileMode(executable).HasFlag(UnixFileMode.UserExecute));
        }
    }

    [DataTestMethod]
    [DataRow("NestDeck.app/Contents/../../escaped")]
    [DataRow("/NestDeck.app/Contents/escaped")]
    [DataRow("NestDeck.app/Contents\\escaped")]
    [DataRow("Other.app/Contents/escaped")]
    public async Task ExtractMacBundle_RejectsUnexpectedPaths(string entryName)
    {
        using var workspace = new TemporaryWorkspace();
        using var archive = workspace.Archive("NestDeck-1.0.2-osx-x64.tar.gz",
            Regular("NestDeck.app/Contents/MacOS/NestDeck-osx-x64", "new app"),
            Regular(entryName, "not allowed"));
        var target = new UpdateTarget(UpdateKind.MacBundle, Architecture.X64, "/Applications/NestDeck.app");
        var stage = Path.Combine(workspace.Path, "staged");

        await Assert.ThrowsExactlyAsync<InvalidDataException>(
            () => target.ExtractAsync(archive, stage, CancellationToken.None));
        Assert.IsFalse(File.Exists(Path.Combine(workspace.Path, "escaped")));
    }

    [TestMethod]
    public async Task ExtractMacBundle_RejectsLinksInsteadOfFollowingThem()
    {
        using var workspace = new TemporaryWorkspace();
        using var archive = workspace.Archive("NestDeck-1.0.2-osx-x64.tar.gz",
            Regular("NestDeck.app/Contents/MacOS/NestDeck-osx-x64", "new app"),
            Symlink("NestDeck.app/Contents/link", "/etc/passwd"));
        var target = new UpdateTarget(UpdateKind.MacBundle, Architecture.X64, "/Applications/NestDeck.app");
        var stage = Path.Combine(workspace.Path, "staged");

        await Assert.ThrowsExactlyAsync<InvalidDataException>(
            () => target.ExtractAsync(archive, stage, CancellationToken.None));
    }

    [DataTestMethod]
    [DataRow("NestDeck-linux-x64", true)]
    [DataRow("NestDeck-linux-arm64", true)]
    [DataRow("NestDeck-linux-x64/extra", false)]
    public async Task ExtractPortable_RejectsWrongBinaryOrDirectory(string relative, bool symlink)
    {
        using var workspace = new TemporaryWorkspace();
        var entry = symlink
            ? Symlink("NestDeck-1.0.2-linux-x64/" + relative, "/bin/sh")
            : Regular("NestDeck-1.0.2-linux-x64/" + relative, "wrong");
        using var archive = workspace.Archive("NestDeck-1.0.2-linux-x64.tar.gz", entry);
        var target = new UpdateTarget(UpdateKind.Portable, Architecture.X64, "/home/user/NestDeck-linux-x64");

        await Assert.ThrowsExactlyAsync<InvalidDataException>(
            () => target.ExtractAsync(archive, Path.Combine(workspace.Path, "staged"), CancellationToken.None));
    }

    private static (string Name, TarEntryType Type, byte[]? Data, string? Link) Regular(string name, string text) =>
        (name, TarEntryType.RegularFile, Encoding.UTF8.GetBytes(text), null);

    private static (string Name, TarEntryType Type, byte[]? Data, string? Link) Symlink(string name, string link) =>
        (name, TarEntryType.SymbolicLink, null, link);

    private static string AssertSingleFile(string directory)
    {
        Assert.AreEqual(1, Directory.GetFiles(directory, "*", SearchOption.AllDirectories).Length);
        return Path.GetRelativePath(directory, Directory.GetFiles(directory, "*", SearchOption.AllDirectories)[0]);
    }

    private sealed class TemporaryWorkspace : IDisposable
    {
        private readonly string _directory = Directory.CreateTempSubdirectory("NestDeck-update-tests-").FullName;

        public string Path => _directory;

        public FileStream Archive(
            string name, params (string Name, TarEntryType Type, byte[]? Data, string? Link)[] entries)
        {
            var path = System.IO.Path.Combine(_directory, name);
            using (var file = File.Create(path))
            using (var gzip = new GZipStream(file, CompressionLevel.Fastest, leaveOpen: true))
            using (var writer = new TarWriter(gzip, TarEntryFormat.Pax))
            {
                foreach (var item in entries)
                {
                    var entry = new PaxTarEntry(item.Type, item.Name);
                    if (item.Data is not null)
                    {
                        entry.DataStream = new MemoryStream(item.Data);
                    }

                    if (item.Link is not null)
                    {
                        entry.LinkName = item.Link;
                    }

                    writer.WriteEntry(entry);
                }
            }

            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        }

        public void Dispose()
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(respond(request));
        }
    }
}
