using NestDeck.Core.Importing;
using System.Text;

namespace NestDeck.Importers.Tests;

[TestClass]
public sealed class ImportWorkspaceSafetyTests
{
    [TestMethod]
    public async Task SystemEncodedSessionsPreserveNamesAndReportEncoding()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var encoding = Encoding.GetEncoding(0, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        if (encoding.CodePage == Encoding.UTF8.CodePage)
        {
            Assert.Inconclusive("The system encoding is UTF-8; no legacy code page is available.");
        }

        const string name = "Café";
        using var workspace = new TestWorkspace();
        var path = workspace.Write("session.ini", string.Empty);
        var bytes = encoding.GetBytes($"S:\"Protocol Name\"=SSH2\nS:\"Hostname\"=legacy.example.test\nS:\"Username\"=alice\nS:\"Session Name\"={name}\n");
        File.WriteAllBytes(path, bytes);

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.SecureCrt);

        Assert.AreEqual(name, result.Candidates.Single().Host.Name);
        Assert.IsTrue(result.Candidates.Single().CanSubmit);
        Assert.IsTrue(result.Diagnostics.Any(diagnostic => diagnostic.Code == "text-encoding-system"));
        CollectionAssert.AreEqual(bytes, File.ReadAllBytes(path));
    }

    [TestMethod]
    public async Task LegacyEncodingNoticeIsVisibleOnceForLargeDirectories()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var encoding = Encoding.GetEncoding(0, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        if (encoding.CodePage == Encoding.UTF8.CodePage)
        {
            Assert.Inconclusive("The system encoding is UTF-8; no legacy code page is available.");
        }

        using var workspace = new TestWorkspace();
        for (var index = 0; index < 70; index++)
        {
            var path = workspace.Write($"session-{index}.ini", string.Empty);
            File.WriteAllBytes(path, encoding.GetBytes(
                $"S:\"Protocol Name\"=SSH2\nS:\"Hostname\"=host-{index}.example.test\nS:\"Username\"=alice\nS:\"Session Name\"=Café {index}\n"));
        }

        var result = await TestWorkspace.ImportAsync(workspace.DirectoryPath, ImportFormat.SecureCrt);

        Assert.AreEqual(70, result.Candidates.Count);
        Assert.IsTrue(result.Candidates.All(candidate => candidate.CanSubmit));
        Assert.AreEqual(1, result.Diagnostics.Count(diagnostic => diagnostic.Code == "text-encoding-system"));
        Assert.AreEqual("text-encoding-system", result.Diagnostics.First().Code);
    }

    [TestMethod]
    [DataRow(new byte[] { 0xFF, 0xFE, 0x41 })]
    [DataRow(new byte[] { 0xFE, 0xFF, 0x00 })]
    [DataRow(new byte[] { 0xEF, 0xBB, 0xBF, 0xFF })]
    public async Task InvalidBomTextIsRejectedInsteadOfReplacingCharacters(byte[] bytes)
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write("session.ini", string.Empty);
        File.WriteAllBytes(path, bytes);

        var exception = await Assert.ThrowsAsync<ImportFormatException>(
            () => TestWorkspace.ImportAsync(path, ImportFormat.SecureCrt));

        Assert.AreEqual("text-encoding-unsupported", exception.Code);
    }

    [TestMethod]
    public async Task SelectedFileBelowReparseAncestorIsRejected()
    {
        using var workspace = new TestWorkspace();
        workspace.Write(
            "real/config",
            "Host local\n" +
            "  HostName local.example.com\n" +
            "  User alice\n");
        var link = Path.Combine(workspace.DirectoryPath, "linked");
        var realDirectory = Path.Combine(workspace.DirectoryPath, "real");
        try
        {
            Directory.CreateSymbolicLink(link, realDirectory);
        }
        catch (Exception exception) when (
            exception is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            Assert.Inconclusive($"当前环境无法创建目录符号链接 {exception.GetType().Name}");
            return;
        }

        try
        {
            var exception = await Assert.ThrowsAsync<ImportFormatException>(
                () => TestWorkspace.ImportAsync(
                    Path.Combine(link, "config"),
                    ImportFormat.OpenSsh));

            Assert.AreEqual("reparse-point", exception.Code);
        }
        finally
        {
            if (Directory.Exists(link))
            {
                Directory.Delete(link);
            }
        }
    }

    [TestMethod]
    public async Task IncludeReparsePointBlocksCandidates()
    {
        using var workspace = new TestWorkspace();
        workspace.Write(
            "configs/real.conf",
            "Host included\n" +
            "  HostName included.example.com\n" +
            "  User bob\n");
        workspace.Write(
            "configs/config",
            "Host local\n" +
            "  HostName local.example.com\n" +
            "  User alice\n" +
            "Include linked.conf\n");
        var link = Path.Combine(workspace.DirectoryPath, "configs", "linked.conf");
        var target = Path.Combine(workspace.DirectoryPath, "configs", "real.conf");
        try
        {
            File.CreateSymbolicLink(link, target);
        }
        catch (Exception exception) when (
            exception is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            Assert.Inconclusive($"当前环境无法创建文件符号链接 {exception.GetType().Name}");
            return;
        }

        try
        {
            var result = await TestWorkspace.ImportAsync(
                Path.Combine(workspace.DirectoryPath, "configs"),
                ImportFormat.OpenSsh);

            Assert.AreEqual(1, result.Candidates.Count);
            Assert.AreEqual(ImportCandidateState.Blocked, result.Candidates[0].State);
            Assert.IsFalse(result.Candidates[0].CanSubmit);
            Assert.IsFalse(result.IsComplete);
            Assert.IsTrue(result.Diagnostics.Any(item => item.Code == "include-reparse-point"));
        }
        finally
        {
            if (File.Exists(link))
            {
                File.Delete(link);
            }
        }
    }

    [TestMethod]
    public async Task TotalByteBudgetIsCheckedBeforeRecordsAreReturned()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write("hosts.csv", new string('a', 128));

        var exception = await Assert.ThrowsAsync<ImportFormatException>(
            () => new ImportEngine().ImportAsync(new ImportRequest(
                [path],
                ImportFormat.Csv,
                new ImportLimits(MaxFileBytes: 1024, MaxTotalBytes: 64))));

        Assert.AreEqual("total-bytes-limit", exception.Code);
    }
}
