using NestDeck.Core.Hosts;
using NestDeck.Core.Importing;

namespace NestDeck.Importers.Tests;

[TestClass]
public sealed class MottyHostCatalogImporterTests
{
    [TestMethod]
    public async Task ReadsPublicVersion4Catalog()
    {
        var path = TestWorkspace.RepositoryFile(
            "tests",
            "NestDeck.Importers.Tests",
            "Fixtures",
            "motty-v4-public.json");

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.Motty);

        Assert.AreEqual(ImportFormat.Motty, result.Format);
        Assert.IsTrue(result.IsComplete);
        Assert.AreEqual(7, result.Candidates.Count);
        Assert.IsTrue(result.Candidates.All(candidate => candidate.State == ImportCandidateState.Ready));
        Assert.IsTrue(result.Candidates.All(candidate => candidate.Host.Protocol == ConnectionProtocol.Ssh));
        Assert.AreSequenceEqual(
            new[] { "CI", "Production", "Staging" },
            result.Candidates.Select(candidate => candidate.Host.GroupPath).Distinct().Order().ToArray());

        var staging = result.Candidates.Single(candidate => candidate.Host.Name == "staging-web");
        Assert.AreEqual("127.0.0.1", staging.Host.Address);
        Assert.AreEqual("tester", staging.Host.Username);
        Assert.AreEqual(2222, staging.Host.Port);
        Assert.AreEqual("staging-web", staging.Location.RecordId);
        Assert.AreEqual(
            new ImportSourceKey(ImportFormat.Motty, "staging-web"),
            staging.StableSourceKey);
    }

    [TestMethod]
    public async Task MissingAndInvalidIdsUseRowIdentityWithoutStableBindings()
    {
        const string invalidId = "bad\nid";
        using var workspace = new TestWorkspace();
        var path = workspace.Write(
            "motty.json",
            """
            {
              "format": "motty-host-catalog",
              "version": 4,
              "hosts": [
                { "label": "Missing", "address": "missing.example.com", "user": "alice", "port": 22 },
                { "id": "   ", "label": "Blank", "address": "blank.example.com", "user": "alice", "port": 22 },
                { "id": "bad\nid", "label": "Control", "address": "control.example.com", "user": "alice", "port": 22 }
              ]
            }
            """);

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.Motty);

        var missing = result.Candidates[0];
        var blank = result.Candidates[1];
        var control = result.Candidates[2];

        Assert.AreEqual("hosts[0]", missing.Location.RecordId);
        Assert.IsNull(missing.StableSourceKey);
        Assert.IsTrue(missing.Diagnostics.Any(item =>
            item.Code == "motty-stable-id-missing"));
        Assert.IsTrue(missing.Diagnostics.All(item =>
            item.Location.RecordId == "hosts[0]"));

        Assert.AreEqual("hosts[1]", blank.Location.RecordId);
        Assert.IsNull(blank.StableSourceKey);
        Assert.AreEqual(ImportCandidateState.Blocked, blank.State);
        Assert.IsTrue(blank.Diagnostics.Any(item =>
            item.Code == "motty-stable-id-invalid"));
        Assert.IsTrue(blank.Diagnostics.All(item =>
            item.Location.RecordId == "hosts[1]"));

        Assert.AreEqual("hosts[2]", control.Location.RecordId);
        Assert.IsNull(control.StableSourceKey);
        Assert.AreEqual(ImportCandidateState.Blocked, control.State);
        Assert.IsTrue(control.Diagnostics.Any(item =>
            item.Code == "motty-stable-id-invalid"));
        Assert.IsTrue(control.Diagnostics.All(item =>
            item.Location.RecordId == "hosts[2]"));

        Assert.IsFalse(result.Diagnostics.Any(item =>
            item.Code is "motty-stable-id-missing" or "motty-stable-id-invalid"));
        Assert.IsFalse(result.Candidates
            .SelectMany(candidate => candidate.Diagnostics)
            .Any(item =>
                item.Message.Contains(invalidId, StringComparison.Ordinal) ||
                item.Location.ToString().Contains(invalidId, StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task MapsRdpDomainDesktopSizeClipboardAndBlocksRoute()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write(
            "motty.json",
            """
            {
              "format": "motty-host-catalog",
              "version": 4,
              "hosts": [
                {
                  "id": "rdp-1",
                  "label": "Office",
                  "address": "rdp.example.com",
                  "user": "CORP\\alice",
                  "port": 3390,
                  "protocol": "rdp",
                  "clipboard": true,
                  "desktop_width": 1600,
                  "desktop_height": 900
                },
                {
                  "id": "proxied",
                  "label": "Proxied",
                  "address": "inside.example.com",
                  "user": "bob",
                  "port": 22,
                  "proxy": { "kind": "socks5", "address": "proxy.example.com:1080" }
                }
              ]
            }
            """);

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.Motty);

        var desktop = result.Candidates[0];
        Assert.AreEqual(ImportCandidateState.Ready, desktop.State);
        Assert.AreEqual(ConnectionProtocol.Rdp, desktop.Host.Protocol);
        Assert.AreEqual("alice", desktop.Host.Username);
        Assert.AreEqual("CORP", desktop.Host.RdpOptions.Domain);
        Assert.AreEqual(1600, desktop.Host.RdpOptions.DesktopWidth);
        Assert.AreEqual(900, desktop.Host.RdpOptions.DesktopHeight);
        Assert.IsTrue(desktop.Host.RdpOptions.TextClipboardEnabled);

        var proxied = result.Candidates[1];
        Assert.AreEqual(ImportCandidateState.Blocked, proxied.State);
        Assert.IsTrue(proxied.Diagnostics.Any(item => item.Code == "motty-route-unsupported"));
    }

    [TestMethod]
    public async Task UnknownVersionFailsExplicitly()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write(
            "motty.json",
            """
            {
              "format": "motty-host-catalog",
              "version": 5,
              "hosts": []
            }
            """);

        var exception = await Assert.ThrowsAsync<ImportFormatException>(
            () => TestWorkspace.ImportAsync(path, ImportFormat.Motty));

        Assert.AreEqual("motty-version-unsupported", exception.Code);
    }

    [TestMethod]
    public async Task SupportsEarlierCatalogVersions()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write(
            "motty.json",
            """
            {
              "format": "motty-host-catalog",
              "version": 1,
              "hosts": [
                { "id": "old", "label": "old", "address": "old.example.com", "port": 22 }
              ]
            }
            """);

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.Motty);

        Assert.AreEqual(1, result.Candidates.Count);
        Assert.AreEqual(ConnectionProtocol.Ssh, result.Candidates[0].Host.Protocol);
        Assert.AreEqual(ImportCandidateState.NeedsConfiguration, result.Candidates[0].State);
    }
}
