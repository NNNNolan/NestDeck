using System.Security.Cryptography;
using NestDeck.Core.Hosts;
using NestDeck.Core.Importing;

namespace NestDeck.Importers.Tests;

[TestClass]
public sealed class MobaXtermImporterTests
{
    [TestMethod]
    public async Task AutoDetectsSshBookmarksAndKeepsFolders()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write(
            "MobaXterm.ini",
            """
            [Misc]
            LastSession=outside

            [Bookmarks]
            SubRep=
            ImgNum=42
            Local box=#109#0%127.0.0.1%22%me%%-1%-1%%%22%%0%0%0%%%-1%0%0%0%%1080%%0%0%1%%0%%%%%0%_Std_Colors_0_%80%24%0%1%-1%<None>%%0%0%-1%-1#0# #-1

            [Bookmarks_1]
            SubRep=Clients\Acme
            ImgNum=41
            Web=#109#0%web.acme.test%2222%root%%-1%-1%%
            Windows=#91#4%10.1.1.1%3389%Administrator%
            """);
        var before = SHA256.HashData(await File.ReadAllBytesAsync(path));

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.Auto);

        Assert.AreEqual(ImportFormat.MobaXterm, result.Format);
        Assert.AreEqual(3, result.Candidates.Count);

        var local = result.Candidates[0];
        Assert.AreEqual(ImportCandidateState.Ready, local.State);
        Assert.AreEqual("Local box", local.Host.Name);
        Assert.AreEqual(string.Empty, local.Host.GroupPath);
        Assert.AreEqual("127.0.0.1", local.Host.Address);
        Assert.AreEqual(22, local.Host.Port);
        Assert.AreEqual("me", local.Host.Username);
        Assert.AreEqual(new ImportSourceKey(
            ImportFormat.MobaXterm,
            "0:/Local box"), local.StableSourceKey);

        var web = result.Candidates[1];
        Assert.AreEqual(ImportCandidateState.Ready, web.State);
        Assert.AreEqual("Clients/Acme", web.Host.GroupPath);
        Assert.AreEqual(2222, web.Host.Port);

        var unsupported = result.Candidates[2];
        Assert.AreEqual(ImportCandidateState.Blocked, unsupported.State);
        Assert.IsTrue(unsupported.Diagnostics.Any(diagnostic =>
            diagnostic.Code == "unsupported-type"));

        var after = SHA256.HashData(await File.ReadAllBytesAsync(path));
        CollectionAssert.AreEqual(before, after);
    }

    [TestMethod]
    public async Task OnlyStrictBookmarkSectionsApplyTheirOwnSubRep()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write(
            "MobaXterm.ini",
            """
            [BookmarksX]
            Ignored prefix=#109#0%ignored.example.test%22%alice%%

            [Bookmarks_1] trailing
            Ignored trailing=#109#0%ignored.example.test%22%alice%%

            [Bookmarks_2]
            Late group=#109#0%late.example.test%22%alice%%
            SubRep=Clients\Late

            [Bookmarks_3]
            Next section=#109#0%next.example.test%22%alice%%
            """);

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.Auto);

        Assert.AreEqual(2, result.Candidates.Count);
        Assert.AreEqual("Clients/Late", result.Candidates[0].Host.GroupPath);
        Assert.AreEqual(string.Empty, result.Candidates[1].Host.GroupPath);
    }

    [TestMethod]
    public async Task NonStrictBookmarkHeadersDoNotCountAsSections()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write(
            "MobaXterm.ini",
            """
            [BookmarksX]
            One=#109#0%one.example.test%22%alice%%

            [Bookmarks_1] trailing
            Two=#109#0%two.example.test%22%alice%%
            """);

        var exception = await Assert.ThrowsAsync<ImportFormatException>(
            () => TestWorkspace.ImportAsync(path, ImportFormat.MobaXterm));

        Assert.AreEqual("mobaxterm-bookmarks-missing", exception.Code);
    }

    [TestMethod]
    public async Task InvalidBookmarkLinesRemainVisibleAsBlockedRecords()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write(
            "sessions.mxtsessions",
            """
            [Bookmarks]
            Broken=not-a-record
            Missing separator
            Good=#109#0%good.example.test%22%alice%%
            """);

        var result = await TestWorkspace.ImportAsync(
            path,
            ImportFormat.MobaXterm);

        Assert.AreEqual(3, result.Candidates.Count);
        for (var index = 0; index < 2; index++)
        {
            Assert.AreEqual(
                ImportCandidateState.Blocked,
                result.Candidates[index].State);
            Assert.IsTrue(result.Candidates[index].Diagnostics.Any(diagnostic =>
                diagnostic.Code == "mobaxterm-record-invalid"));
        }

        Assert.AreEqual(ImportCandidateState.Ready, result.Candidates[2].State);
    }

    [TestMethod]
    public async Task MapsKeyStripsSavedCredentialAndNeverExecutesCommands()
    {
        using var workspace = new TestWorkspace();
        var fields = NewSshFields(
            "key.example.test",
            "22",
            "[saved-user]");
        fields[7] = "synthetic startup command";
        fields[14] = Path.Combine(workspace.DirectoryPath, "keys", "id_ed25519");
        var path = workspace.Write(
            "sessions.mxtsessions",
            $"[Bookmarks]\r\nKey host=#109#{string.Join('%', fields)}");

        var result = await TestWorkspace.ImportAsync(
            path,
            ImportFormat.MobaXterm);

        var candidate = result.Candidates.Single();
        Assert.AreEqual(ImportCandidateState.Ready, candidate.State);
        Assert.AreEqual("saved-user", candidate.Host.Username);
        Assert.AreEqual(
            SshAuthenticationMethod.PrivateKey,
            candidate.Host.SshOptions.AuthenticationMethod);
        Assert.AreEqual(
            fields[14],
            candidate.Host.PrivateKeyReference);
        CollectionAssert.Contains(
            candidate.IgnoredFields.ToArray(),
            "command");
        CollectionAssert.Contains(
            candidate.IgnoredFields.ToArray(),
            "credentialStore");
        Assert.IsTrue(candidate.Diagnostics.Any(diagnostic =>
            diagnostic.Code == "command-not-executed"));
        Assert.IsTrue(candidate.Diagnostics.Any(diagnostic =>
            diagnostic.Code == "credential-migration-disabled"));
        Assert.IsFalse(candidate.Diagnostics.Any(diagnostic =>
            diagnostic.Message.Contains(
                "synthetic startup command",
                StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task BlocksVerifiedProxyGatewayAndProxyCommandFields()
    {
        using var workspace = new TestWorkspace();
        var proxy = NewSshFields("proxy.example.test", "22", "operator");
        proxy[19] = "2";
        var gateway = NewSshFields("gateway.example.test", "22", "operator");
        gateway[8] = "bastion.example.test";
        var command = NewSshFields("command.example.test", "22", "operator");
        command[26] = "synthetic proxy command";

        var path = workspace.Write(
            "routes.mxtsessions",
            string.Join(
                "\r\n",
                "[Bookmarks]",
                $"Proxy=#109#{string.Join('%', proxy)}",
                $"Gateway=#109#{string.Join('%', gateway)}",
                $"Command=#109#{string.Join('%', command)}"));

        var result = await TestWorkspace.ImportAsync(
            path,
            ImportFormat.MobaXterm);

        Assert.AreEqual(3, result.Candidates.Count);
        Assert.IsTrue(result.Candidates.All(candidate =>
            candidate.State == ImportCandidateState.Blocked));
        Assert.IsTrue(result.Candidates.All(candidate =>
            candidate.Diagnostics.Any(diagnostic =>
                diagnostic.Code == "moba-route-unsupported")));
        Assert.IsFalse(result.Candidates
            .SelectMany(candidate => candidate.Diagnostics)
            .Any(diagnostic => diagnostic.Message.Contains(
                "synthetic proxy command",
                StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task DirectorySelectionReadsOnlyBookmarkFiles()
    {
        using var workspace = new TestWorkspace();
        workspace.Write(
            "sessions.mxtsessions",
            "[Bookmarks]\r\nA=#109#0%one.example.test%22%alice%%");
        workspace.Write(
            "notes.txt",
            "[Bookmarks]\r\nIgnored=#109#0%two.example.test%22%bob%%");

        var result = await TestWorkspace.ImportAsync(
            workspace.DirectoryPath,
            ImportFormat.MobaXterm);

        Assert.AreEqual(1, result.Candidates.Count);
        Assert.AreEqual("one.example.test", result.Candidates[0].Host.Address);
    }

    [TestMethod]
    public async Task MissingBookmarksSectionFailsExplicitly()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write("MobaXterm.ini", "[Misc]\r\nLastSession=x");

        var exception = await Assert.ThrowsAsync<ImportFormatException>(
            () => TestWorkspace.ImportAsync(path, ImportFormat.MobaXterm));

        Assert.AreEqual("mobaxterm-bookmarks-missing", exception.Code);
    }

    [TestMethod]
    public async Task DefaultUsernameIsNotImportedAsALiteralLogin()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write(
            "sessions.mxtsessions",
            "[Bookmarks]\r\nDefault user=#109#0%host.example.test%22%<default>%%");

        var result = await TestWorkspace.ImportAsync(
            path,
            ImportFormat.MobaXterm);

        var candidate = result.Candidates.Single();
        Assert.AreEqual(ImportCandidateState.NeedsConfiguration, candidate.State);
        Assert.AreEqual(string.Empty, candidate.Host.Username);
        Assert.IsTrue(candidate.Diagnostics.Any(diagnostic =>
            diagnostic.Code == "username-required"));
    }

    [TestMethod]
    public async Task KeyPathsWithMobaPlaceholdersNeedReselection()
    {
        using var workspace = new TestWorkspace();
        var fields = NewSshFields("key.example.test", "22", "operator");
        fields[14] = @"_ProfileDir_\keys\id_ed25519";
        var path = workspace.Write(
            "sessions.mxtsessions",
            $"[Bookmarks]\r\nKey host=#109#{string.Join('%', fields)}");

        var result = await TestWorkspace.ImportAsync(
            path,
            ImportFormat.MobaXterm);

        var candidate = result.Candidates.Single();
        Assert.AreEqual(
            ImportCandidateState.NeedsConfiguration,
            candidate.State);
        Assert.AreEqual(
            SshAuthenticationMethod.PrivateKey,
            candidate.Host.SshOptions.AuthenticationMethod);
        Assert.IsNull(candidate.Host.PrivateKeyReference);
        CollectionAssert.Contains(
            candidate.PendingFields.ToArray(),
            "privateKey");
        Assert.IsTrue(candidate.Diagnostics.Any(diagnostic =>
            diagnostic.Code == "moba-key-path-unresolved"));
    }

    [TestMethod]
    public async Task InvalidAddressAndPortAddOneDiagnosticEach()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write(
            "sessions.mxtsessions",
            """
            [Bookmarks]
            Bad address=#109#0%%22%alice%%
            Bad port=#109#0%port.example.test%not-a-port%alice%%
            """);

        var result = await TestWorkspace.ImportAsync(
            path,
            ImportFormat.MobaXterm);

        Assert.AreEqual(2, result.Candidates.Count);
        Assert.AreEqual(1, result.Candidates[0].Diagnostics.Count(diagnostic =>
            diagnostic.Code == "address-invalid"));
        Assert.AreEqual(1, result.Candidates[1].Diagnostics.Count(diagnostic =>
            diagnostic.Code == "port-invalid"));
    }

    [TestMethod]
    public async Task InvalidUtf8BomTextDoesNotFallBackToSystemEncoding()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.WriteBytes(
            "legacy.mxtsessions",
            [
                0xEF, 0xBB, 0xBF,
                .. "[Bookmarks]\r\nCaf"u8,
                0xE9,
                .. "=#109#0%host.example.test%22%alice%%"u8
            ]);

        var exception = await Assert.ThrowsAsync<ImportFormatException>(
            () => TestWorkspace.ImportAsync(path, ImportFormat.MobaXterm));

        Assert.AreEqual("text-encoding-unsupported", exception.Code);
    }

    [TestMethod]
    public async Task RelativeKeyPathCannotResolveAgainstApplicationDirectory()
    {
        using var workspace = new TestWorkspace();
        var fields = NewSshFields("key.example.test", "22", "operator");
        fields[14] = "keys/private.ppk";
        var path = workspace.Write("sessions.mxtsessions", $"[Bookmarks]\r\nKey=#109#{string.Join('%', fields)}");

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.MobaXterm);

        var candidate = result.Candidates.Single();
        Assert.AreEqual(ImportCandidateState.NeedsConfiguration, candidate.State);
        Assert.IsFalse(candidate.CanSubmit);
        Assert.IsNull(candidate.Host.PrivateKeyReference);
        Assert.AreEqual(SshAuthenticationMethod.PrivateKey, candidate.Host.SshOptions.AuthenticationMethod);
        CollectionAssert.Contains(candidate.PendingFields.ToArray(), "privateKey");
    }

    private static string[] NewSshFields(
        string host,
        string port,
        string username)
    {
        var fields = Enumerable
            .Repeat(string.Empty, 27)
            .ToArray();
        fields[0] = "0";
        fields[1] = host;
        fields[2] = port;
        fields[3] = username;
        return fields;
    }
}
