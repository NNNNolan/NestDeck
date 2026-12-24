using NestDeck.Core.Hosts;
using NestDeck.Core.Importing;

namespace NestDeck.Importers.Tests;

[TestClass]
public sealed class OpenSshConfigImporterTests
{
    [TestMethod]
    public async Task AppliesIncludesWildcardDefaultsAndFirstValueWins()
    {
        using var workspace = new TestWorkspace();
        workspace.Write(
            "configs/config",
            "Host *\n" +
            "  IdentityFile ~/.ssh/id_ed25519\n" +
            "Include extra/*.conf\n" +
            "Host web\n" +
            "  HostName web.example.com\n" +
            "  User alice\n" +
            "  Port 2222\n" +
            "Host web\n" +
            "  User ignored\n" +
            "  Port 9999\n" +
            "Host bastion\n" +
            "  HostName bastion.example.com\n" +
            "  ProxyJump jump.example.com\n");
        workspace.Write(
            "configs/extra/database.conf",
            "Host database\n" +
            "  HostName db.example.com\n" +
            "  User dba\n" +
            "  Port 2200\n");

        var result = await TestWorkspace.ImportAsync(
            Path.Combine(workspace.DirectoryPath, "configs"),
            ImportFormat.OpenSsh);

        Assert.AreEqual(3, result.Candidates.Count);
        var web = result.Candidates.Single(candidate => candidate.Host.Name == "web");
        Assert.AreEqual("web.example.com", web.Host.Address);
        Assert.AreEqual("alice", web.Host.Username);
        Assert.AreEqual(2222, web.Host.Port);
        Assert.AreEqual(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", "id_ed25519"),
            web.Host.PrivateKeyReference);
        Assert.AreEqual(SshAuthenticationMethod.PrivateKey, web.Host.SshOptions.AuthenticationMethod);

        var database = result.Candidates.Single(candidate => candidate.Host.Name == "database");
        Assert.AreEqual("db.example.com", database.Host.Address);
        Assert.AreEqual("dba", database.Host.Username);
        Assert.AreEqual(2200, database.Host.Port);
        Assert.AreEqual("database.conf", database.Location.SourceName);
        Assert.AreEqual(1, database.Location.Line);

        var bastion = result.Candidates.Single(candidate => candidate.Host.Name == "bastion");
        Assert.AreEqual(ImportCandidateState.Blocked, bastion.State);
        Assert.IsTrue(bastion.Diagnostics.Any(item => item.Code == "proxy-jump-blocked"));
    }

    [TestMethod]
    public async Task MatchExecIsBlockedAndNeverExecuted()
    {
        using var workspace = new TestWorkspace();
        var marker = Path.Combine(workspace.DirectoryPath, "executed.marker");
        workspace.Write(
            "config",
            "Host web\n" +
            "  HostName web.example.com\n" +
            "  User alice\n" +
            "Match exec \"write marker\"\n" +
            "  User conditional\n");

        var result = await TestWorkspace.ImportAsync(
            Path.Combine(workspace.DirectoryPath, "config"),
            ImportFormat.OpenSsh);

        Assert.AreEqual(1, result.Candidates.Count);
        Assert.AreEqual(ImportCandidateState.Blocked, result.Candidates[0].State);
        Assert.IsTrue(result.Candidates[0].Diagnostics.Any(item => item.Code == "match-blocked"));
        Assert.IsFalse(File.Exists(marker));
    }

    [TestMethod]
    public async Task MatchHostBlocksOnlyTheCandidateWhoseTargetMatches()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write(
            "config",
            "Host good\n" +
            "  HostName good.internal\n" +
            "  User alice\n" +
            "Host bad\n" +
            "  HostName bad.internal\n" +
            "  User bob\n" +
            "Match host *.internal,!good.internal\n" +
            "  User conditional\n");

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.OpenSsh);

        var good = result.Candidates.Single(candidate => candidate.Host.Name == "good");
        Assert.AreEqual(ImportCandidateState.Ready, good.State);
        Assert.IsTrue(good.CanSubmit);
        Assert.IsFalse(good.Diagnostics.Any(item => item.Code == "match-blocked"));
        var bad = result.Candidates.Single(candidate => candidate.Host.Name == "bad");
        Assert.AreEqual(ImportCandidateState.Blocked, bad.State);
        Assert.IsFalse(bad.CanSubmit);
        Assert.IsTrue(bad.Diagnostics.Any(item => item.Code == "match-blocked"));
    }

    [TestMethod]
    public async Task MatchOriginalHostUsesAliasInsteadOfTargetHostname()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write(
            "config",
            "Host alias\n" +
            "  HostName target.example.com\n" +
            "  User alice\n" +
            "Match originalhost target.example.com,!alias\n" +
            "  User conditional\n");

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.OpenSsh);

        Assert.AreEqual(1, result.Candidates.Count);
        Assert.AreEqual(ImportCandidateState.Ready, result.Candidates[0].State);
        Assert.IsTrue(result.Candidates[0].CanSubmit);
        Assert.IsFalse(result.Candidates[0].Diagnostics.Any(item => item.Code == "match-blocked"));
    }

    [TestMethod]
    public async Task MatchHostUsesHostnameKnownAtMatchPosition()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write(
            "config",
            "Host alias\n" +
            "  User alice\n" +
            "Match host alias\n" +
            "  ProxyJump jump.example.com\n" +
            "Host alias\n" +
            "  HostName final.example.com\n");

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.OpenSsh);

        Assert.AreEqual(1, result.Candidates.Count);
        Assert.AreEqual(ImportCandidateState.Blocked, result.Candidates[0].State);
        Assert.IsFalse(result.Candidates[0].CanSubmit);
        Assert.IsTrue(result.Candidates[0].Diagnostics.Any(item => item.Code == "match-blocked"));
    }

    [TestMethod]
    public async Task MatchHostAfterHostnameCanSafelyExcludeOlderAlias()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write(
            "config",
            "Host alias\n" +
            "  HostName final.example.com\n" +
            "  User alice\n" +
            "Match host alias\n" +
            "  ProxyJump jump.example.com\n");

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.OpenSsh);

        Assert.AreEqual(1, result.Candidates.Count);
        Assert.AreEqual("final.example.com", result.Candidates[0].Host.Address);
        Assert.AreEqual(ImportCandidateState.Ready, result.Candidates[0].State);
        Assert.IsTrue(result.Candidates[0].CanSubmit);
        Assert.IsFalse(result.Candidates[0].Diagnostics.Any(item => item.Code == "match-blocked"));
    }

    [TestMethod]
    public async Task FinalMatchCannotUseFutureHostnameForSafeExclusion()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write(
            "config",
            "Host alias\n" +
            "  User alice\n" +
            "Match final host final.example.com\n" +
            "  ProxyJump jump.example.com\n" +
            "Host alias\n" +
            "  HostName final.example.com\n");

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.OpenSsh);

        Assert.AreEqual(1, result.Candidates.Count);
        Assert.AreEqual(ImportCandidateState.Blocked, result.Candidates[0].State);
        Assert.IsFalse(result.Candidates[0].CanSubmit);
        Assert.IsTrue(result.Candidates[0].Diagnostics.Any(item => item.Code == "match-blocked"));
    }

    [TestMethod]
    public async Task IncludeOutsideSelectedDirectoryIsRejected()
    {
        using var workspace = new TestWorkspace();
        workspace.Write(
            "outside.conf",
            "Host outside\n" +
            "  HostName outside.example.com\n" +
            "  User alice\n");
        workspace.Write(
            "selected/config",
            "Host local\n" +
            "  HostName local.example.com\n" +
            "  User alice\n" +
            "Include ../outside.conf\n");

        var result = await TestWorkspace.ImportAsync(
            Path.Combine(workspace.DirectoryPath, "selected"),
            ImportFormat.OpenSsh);

        Assert.AreEqual(1, result.Candidates.Count);
        Assert.AreEqual(ImportCandidateState.Blocked, result.Candidates[0].State);
        Assert.IsFalse(result.Candidates[0].CanSubmit);
        Assert.IsFalse(result.IsComplete);
        Assert.IsTrue(result.Diagnostics.Any(item => item.Code == "include-outside-root"));
    }

    [TestMethod]
    public async Task InvalidPortBlocksOnlyItsCandidate()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write(
            "config",
            "Host good\n" +
            "  HostName good.example.com\n" +
            "  User alice\n" +
            "Host bad\n" +
            "  HostName bad.example.com\n" +
            "  User bob\n" +
            "  Port 99999\n");

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.OpenSsh);

        Assert.AreEqual(ImportCandidateState.Ready, result.Candidates[0].State);
        Assert.AreEqual(ImportCandidateState.Blocked, result.Candidates[1].State);
        Assert.IsTrue(result.Candidates[1].Diagnostics.Any(item => item.Code == "port-invalid"));
    }

    [TestMethod]
    public async Task MissingIncludeBlocksCandidatesAndMarksResultIncomplete()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write(
            "config",
            "Host local\n" +
            "  HostName local.example.com\n" +
            "  User alice\n" +
            "Include missing.conf\n");

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.OpenSsh);

        Assert.AreEqual(1, result.Candidates.Count);
        Assert.AreEqual(ImportCandidateState.Blocked, result.Candidates[0].State);
        Assert.IsFalse(result.Candidates[0].CanSubmit);
        Assert.IsFalse(result.IsComplete);
        Assert.IsTrue(result.Diagnostics.Any(item => item.Code == "include-missing"));
    }

    [TestMethod]
    public async Task IncludeCycleBlocksCandidatesInsteadOfDroppingThem()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write(
            "config",
            "Host local\n" +
            "  HostName local.example.com\n" +
            "  User alice\n" +
            "Include cycle.conf\n");
        workspace.Write("cycle.conf", "Include config\n");

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.OpenSsh);

        Assert.AreEqual(1, result.Candidates.Count);
        Assert.AreEqual(ImportCandidateState.Blocked, result.Candidates[0].State);
        Assert.IsFalse(result.Candidates[0].CanSubmit);
        Assert.IsFalse(result.IsComplete);
        Assert.IsTrue(result.Diagnostics.Any(item => item.Code == "include-cycle"));
    }

    [TestMethod]
    public async Task IncludeDepthLimitBlocksCandidates()
    {
        using var workspace = new TestWorkspace();
        workspace.Write(
            "configs/config",
            "Host local\n" +
            "  HostName local.example.com\n" +
            "  User alice\n" +
            "Include one.conf\n");
        workspace.Write("configs/one.conf", "Include two.conf\n");
        workspace.Write(
            "configs/two.conf",
            "Host nested\n" +
            "  HostName nested.example.com\n" +
            "  User bob\n");

        var result = await new ImportEngine().ImportAsync(new ImportRequest(
            [Path.Combine(workspace.DirectoryPath, "configs")],
            ImportFormat.OpenSsh,
            new ImportLimits(MaxDepth: 1)));

        Assert.AreEqual(1, result.Candidates.Count);
        Assert.AreEqual(ImportCandidateState.Blocked, result.Candidates[0].State);
        Assert.IsFalse(result.Candidates[0].CanSubmit);
        Assert.IsFalse(result.IsComplete);
        Assert.IsTrue(result.Diagnostics.Any(item => item.Code == "include-depth-limit"));
    }

    [TestMethod]
    public async Task IncludeEncodingFailureBlocksCandidatesInsteadOfFailingThePreview()
    {
        using var workspace = new TestWorkspace();
        workspace.Write(
            "configs/config",
            "Host local\n" +
            "  HostName local.example.com\n" +
            "  User alice\n" +
            "Include invalid.conf\n");
        workspace.WriteBytes("configs/invalid.conf", [0xEF, 0xBB, 0xBF, 0xFF]);

        var result = await TestWorkspace.ImportAsync(
            Path.Combine(workspace.DirectoryPath, "configs"),
            ImportFormat.OpenSsh);

        Assert.AreEqual(1, result.Candidates.Count);
        Assert.AreEqual(ImportCandidateState.Blocked, result.Candidates[0].State);
        Assert.IsFalse(result.Candidates[0].CanSubmit);
        Assert.IsFalse(result.IsComplete);
        Assert.IsTrue(result.Diagnostics.Any(item => item.Code == "text-encoding-unsupported"));
        Assert.IsTrue(result.Candidates[0].Diagnostics.Any(item => item.Code == "include-incomplete"));
    }

    [TestMethod]
    public async Task IncludeTotalByteLimitFailureBlocksCandidatesInsteadOfFailingThePreview()
    {
        using var workspace = new TestWorkspace();
        var config = "Host local\n" +
                     "  HostName local.example.com\n" +
                     "  User alice\n" +
                     "Include large.conf\n";
        workspace.Write("configs/config", config);
        workspace.Write("configs/large.conf", new string('x', config.Length));

        var result = await new ImportEngine().ImportAsync(new ImportRequest(
            [Path.Combine(workspace.DirectoryPath, "configs")],
            ImportFormat.OpenSsh,
            new ImportLimits(MaxTotalBytes: config.Length + 16)));

        Assert.AreEqual(1, result.Candidates.Count);
        Assert.AreEqual(ImportCandidateState.Blocked, result.Candidates[0].State);
        Assert.IsFalse(result.Candidates[0].CanSubmit);
        Assert.IsFalse(result.IsComplete);
        Assert.IsTrue(result.Diagnostics.Any(item => item.Code == "total-bytes-limit"));
        Assert.IsTrue(result.Candidates[0].Diagnostics.Any(item => item.Code == "include-incomplete"));
    }

    [TestMethod]
    public async Task RepeatsIncludeExpansionForEachHostContext()
    {
        using var workspace = new TestWorkspace();
        workspace.Write(
            "configs/config",
            "Host first\n" +
            "  Include shared.conf\n" +
            "Host second\n" +
            "  Include shared.conf\n");
        workspace.Write(
            "configs/shared.conf",
            "HostName shared.example.com\n" +
            "User shared-user\n");

        var result = await TestWorkspace.ImportAsync(
            Path.Combine(workspace.DirectoryPath, "configs"),
            ImportFormat.OpenSsh);

        Assert.IsTrue(result.IsComplete);
        Assert.AreEqual(2, result.Candidates.Count);
        Assert.IsTrue(result.Candidates.All(candidate => candidate.CanSubmit));
        Assert.IsTrue(result.Candidates.All(candidate => candidate.Host.Address == "shared.example.com"));
        Assert.IsTrue(result.Candidates.All(candidate => candidate.Host.Username == "shared-user"));
    }

    [TestMethod]
    public async Task ProxyCommandNoneWithArgumentsIsBlocked()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write(
            "config",
            "Host unsafe\n" +
            "  HostName unsafe.example.com\n" +
            "  User alice\n" +
            "  ProxyCommand none --tunnel\n" +
            "Host safe\n" +
            "  HostName safe.example.com\n" +
            "  User bob\n" +
            "  ProxyCommand none\n");

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.OpenSsh);

        var unsafeHost = result.Candidates.Single(candidate => candidate.Host.Name == "unsafe");
        Assert.AreEqual(ImportCandidateState.Blocked, unsafeHost.State);
        Assert.IsTrue(unsafeHost.Diagnostics.Any(item => item.Code == "proxy-command-blocked"));
        var safeHost = result.Candidates.Single(candidate => candidate.Host.Name == "safe");
        Assert.AreEqual(ImportCandidateState.Ready, safeHost.State);
        Assert.IsTrue(safeHost.CanSubmit);
    }

    [TestMethod]
    public async Task ExpandsIdentityTokensAndRelativeKeysAgainstHomeWithoutReadingKeys()
    {
        using var workspace = new TestWorkspace();
        var content = "Host web\n  HostName %h.example.test\n  User alice\n" +
                      "  IdentityFile %d/.ssh/%h-%n-%r-%%.ppk\n" +
                      "Host relative\n  HostName relative.example.test\n  User bob\n" +
                      "  IdentityFile .ssh/relative_key\n";
        var path = workspace.Write("nested/config", content);

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.OpenSsh);

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.AreEqual(2, result.Candidates.Count);
        Assert.IsTrue(result.Candidates.All(candidate => candidate.CanSubmit));
        Assert.AreEqual("web.example.test", result.Candidates[0].Host.Address);
        Assert.AreEqual(Path.Combine(home, ".ssh", "web.example.test-web-alice-%.ppk"),
            result.Candidates[0].Host.PrivateKeyReference);
        Assert.AreEqual(Path.Combine(home, ".ssh", "relative_key"), result.Candidates[1].Host.PrivateKeyReference);
        Assert.AreEqual(SshAuthenticationMethod.PrivateKey, result.Candidates[0].Host.SshOptions.AuthenticationMethod);
        Assert.AreEqual(content, File.ReadAllText(path));
    }

    [TestMethod]
    [DataRow("~someone/.ssh/key")]
    [DataRow("${HOME}/.ssh/key")]
    [DataRow("~/.ssh/%x_key")]
    [DataRow("~/.ssh/trailing%")]
    [DataRow("key_one key_two")]
    public async Task UnresolvableIdentityNeedsConfigurationAndKeepsPrivateKeyAuthentication(string identity)
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write("config", $"Host web\n  HostName web.example.test\n  User alice\n  IdentityFile {identity}\n");

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.OpenSsh);

        var candidate = result.Candidates.Single();
        Assert.AreEqual(ImportCandidateState.NeedsConfiguration, candidate.State);
        Assert.IsFalse(candidate.CanSubmit);
        Assert.IsNull(candidate.Host.PrivateKeyReference);
        Assert.AreEqual(SshAuthenticationMethod.PrivateKey, candidate.Host.SshOptions.AuthenticationMethod);
        CollectionAssert.Contains(candidate.PendingFields.ToArray(), "privateKey");
    }

    [TestMethod]
    public async Task EmptyExplicitPortDoesNotBecomeDefaultPort()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write("config", "Host web\n  HostName web.example.test\n  User alice\n  Port\n");

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.OpenSsh);

        var candidate = result.Candidates.Single();
        Assert.AreEqual(ImportCandidateState.Blocked, candidate.State);
        Assert.AreEqual(0, candidate.Host.Port);
        Assert.IsTrue(candidate.Diagnostics.Any(diagnostic => diagnostic.Code == "port-invalid"));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task IdentityFileNoneDoesNotHideAFollowingPrivateKey(bool wildcardDefault)
    {
        using var workspace = new TestWorkspace();
        var content = wildcardDefault
            ? "Host *\n  IdentityFile none\nHost web\n  HostName web.example.test\n  User alice\n  IdentityFile ~/.ssh/actual_key\n"
            : "Host web\n  HostName web.example.test\n  User alice\n  IdentityFile none\n  IdentityFile ~/.ssh/actual_key\n";
        var path = workspace.Write("config", content);

        var candidate = (await TestWorkspace.ImportAsync(path, ImportFormat.OpenSsh)).Candidates.Single();

        Assert.IsTrue(candidate.CanSubmit);
        Assert.AreEqual(SshAuthenticationMethod.PrivateKey, candidate.Host.SshOptions.AuthenticationMethod);
        Assert.AreEqual(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", "actual_key"),
            candidate.Host.PrivateKeyReference);
        Assert.AreEqual(content, File.ReadAllText(path));
    }

    [TestMethod]
    public async Task DistinctApplicableIdentityFilesRequireAnExplicitChoice()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write("config", "Host *\n  IdentityFile ~/.ssh/default_key\n" +
            "Host web\n  HostName web.example.test\n  User alice\n  IdentityFile ~/.ssh/host_key\n");

        var candidate = (await TestWorkspace.ImportAsync(path, ImportFormat.OpenSsh)).Candidates.Single();

        Assert.AreEqual(ImportCandidateState.Blocked, candidate.State);
        Assert.IsFalse(candidate.CanSubmit);
        Assert.AreEqual(SshAuthenticationMethod.PrivateKey, candidate.Host.SshOptions.AuthenticationMethod);
        Assert.IsNull(candidate.Host.PrivateKeyReference);
        CollectionAssert.Contains(candidate.PendingFields.ToArray(), "privateKey");
        Assert.IsTrue(candidate.Diagnostics.Any(diagnostic => diagnostic.Code == "private-key-required"));
    }

    [TestMethod]
    public async Task EquivalentIdentityReferencesDoNotCreateAnAmbiguousKeyChoice()
    {
        using var workspace = new TestWorkspace();
        var key = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", "same_key");
        var path = workspace.Write("config", "Host web\n  HostName web.example.test\n  User alice\n" +
            "  IdentityFile ~/.ssh/same_key\n  IdentityFile \"" + key.Replace('\\', '/') + "\"\n");

        var candidate = (await TestWorkspace.ImportAsync(path, ImportFormat.OpenSsh)).Candidates.Single();

        Assert.IsTrue(candidate.CanSubmit);
        Assert.AreEqual(SshAuthenticationMethod.PrivateKey, candidate.Host.SshOptions.AuthenticationMethod);
        Assert.AreEqual(key, candidate.Host.PrivateKeyReference);
    }
}
