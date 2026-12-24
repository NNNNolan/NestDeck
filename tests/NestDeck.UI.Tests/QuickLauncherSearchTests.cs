using Avalonia.Input;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Hosts;
using NestDeck.Models.Launcher;
using NestDeck.ViewModels.Launcher;

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class QuickLauncherSearchTests
{
    [TestMethod]
    public void EmptyQuery_WithHistory_ListsOnlyRecentHostsNewestFirst()
    {
        var older = Host("Alpha", lastConnected: new DateTimeOffset(2026, 1, 1, 8, 0, 0, TimeSpan.Zero));
        var newer = Host("Beta", lastConnected: new DateTimeOffset(2026, 1, 2, 8, 0, 0, TimeSpan.Zero));
        var never = Host("Gamma");

        var actual = LauncherHostSearch.Select([older, newer, never], " ");

        CollectionAssert.AreEqual(new[] { newer.Id, older.Id }, actual.Select(host => host.Id).ToArray());
    }

    [TestMethod]
    public void EmptyQuery_WithoutHistory_ListsWholeLibraryByName()
    {
        var beta = Host("Beta");
        var alpha = Host("alpha");

        var actual = LauncherHostSearch.Select([beta, alpha], string.Empty);

        CollectionAssert.AreEqual(new[] { alpha.Id, beta.Id }, actual.Select(host => host.Id).ToArray());
    }

    [TestMethod]
    public void EmptyLibrary_ReturnsNoHosts()
    {
        var actual = LauncherHostSearch.Select(Array.Empty<HostProfile>(), string.Empty);

        Assert.AreEqual(0, actual.Count);
    }

    [TestMethod]
    public void Search_SplitsWhitespaceAndMatchesTermsAcrossDifferentFields()
    {
        var rdpDev = Host(
            "Win design",
            protocol: ConnectionProtocol.Rdp,
            group: "研发环境",
            username: "admin",
            address: "198.51.100.32",
            port: 3389);
        var sshDev = Host(
            "Build box",
            group: "研发环境",
            username: "builder",
            address: "198.51.100.40");
        var rdpOps = Host(
            "Win ops",
            protocol: ConnectionProtocol.Rdp,
            group: "生产环境",
            username: "admin",
            address: "198.51.100.50",
            port: 3389);

        var actual = LauncherHostSearch.Select([sshDev, rdpOps, rdpDev], "RDP 研发");
        var crossField = LauncherHostSearch.Select(
            [sshDev, rdpOps, rdpDev],
            "admin 198.51 研发");
        var wholeEndpoint = LauncherHostSearch.Select(
            [sshDev, rdpOps, rdpDev],
            "admin@198.51.100.32");

        CollectionAssert.AreEqual(new[] { rdpDev.Id }, actual.Select(host => host.Id).ToArray());
        CollectionAssert.AreEqual(new[] { rdpDev.Id }, crossField.Select(host => host.Id).ToArray());
        CollectionAssert.AreEqual(new[] { rdpDev.Id }, wholeEndpoint.Select(host => host.Id).ToArray());
    }

    [TestMethod]
    public void Search_OrdersExactPrefixThenRecentThenName()
    {
        var exact = Host("dev");
        var prefix = Host("developer", lastConnected: new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var olderContains = Host("My dev", lastConnected: new DateTimeOffset(2025, 12, 31, 0, 0, 0, TimeSpan.Zero));
        var newerContains = Host("Ops dev", lastConnected: new DateTimeOffset(2026, 1, 5, 0, 0, 0, TimeSpan.Zero));

        var actual = LauncherHostSearch.Select(
            [olderContains, newerContains, prefix, exact],
            "dev");

        CollectionAssert.AreEqual(
            new[] { exact.Id, prefix.Id, newerContains.Id, olderContains.Id },
            actual.Select(host => host.Id).ToArray());
    }

    [TestMethod]
    public void Search_DeduplicatesHostIdBeforeApplyingStableOrdering()
    {
        var sharedId = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var duplicate = Host("Atlas", id: sharedId) with
        {
            Revision = 2,
            LastConnectedUtc = new DateTimeOffset(2026, 1, 5, 0, 0, 0, TimeSpan.Zero)
        };
        var stale = Host("Ignored", id: sharedId) with { Revision = 1 };
        var first = Host(
            "Atlas",
            id: Guid.Parse("00000000-0000-0000-0000-000000000002"));
        var second = Host(
            "Atlas",
            id: Guid.Parse("00000000-0000-0000-0000-000000000003"));

        var actual = LauncherHostSearch.Select([second, stale, first, duplicate], "Atlas");

        Assert.AreEqual(3, actual.Count);
        Assert.AreEqual(duplicate.Id, actual[0].Id);
        Assert.AreEqual(first.Id, actual[1].Id);
        Assert.AreEqual(second.Id, actual[2].Id);
    }

    [TestMethod]
    public void PresentationModel_FormatsEndpointAndAllowsSupportedProtocols()
    {
        var ssh = new LauncherHostItemViewModel(Host(
            "IPv6",
            username: "ops",
            address: "2001:db8::1",
            port: 2222));
        var rdp = new LauncherHostItemViewModel(Host(
            "Windows",
            protocol: ConnectionProtocol.Rdp,
            username: "admin",
            address: "198.51.100.32",
            port: 3389));

        Assert.AreEqual("ops@[2001:db8::1]:2222", ssh.Endpoint);
        Assert.IsTrue(ssh.CanOpen);
        Assert.AreEqual("admin@198.51.100.32", rdp.Endpoint);
        Assert.IsTrue(rdp.CanOpen);
    }

    private static HostProfile Host(
        string name,
        Guid? id = null,
        ConnectionProtocol protocol = ConnectionProtocol.Ssh,
        string group = "",
        string username = "operator",
        string address = "192.0.2.10",
        int port = 22,
        DateTimeOffset? lastConnected = null)
    {
        return new HostProfile
        {
            Id = id ?? Guid.NewGuid(),
            Name = name,
            Address = address,
            Port = port,
            Username = username,
            Protocol = protocol,
            GroupPath = group,
            Tags = Array.Empty<string>(),
            LastConnectedUtc = lastConnected
        };
    }
}

[TestClass]
public sealed class QuickLauncherKeyRouterTests
{
    [TestMethod]
    public void SimulatedImePreedit_LeavesNavigationKeysToTheInputMethod()
    {
        Assert.AreEqual(
            QuickLauncherKeyAction.None,
            QuickLauncherKeyRouter.Route(Key.Enter, KeyModifiers.None, isComposing: true));
        Assert.AreEqual(
            QuickLauncherKeyAction.None,
            QuickLauncherKeyRouter.Route(Key.Down, KeyModifiers.None, isComposing: true));
        Assert.AreEqual(
            QuickLauncherKeyAction.None,
            QuickLauncherKeyRouter.Route(Key.Escape, KeyModifiers.None, isComposing: true));
    }

    [TestMethod]
    public void PlainKeys_MapToLauncherActions()
    {
        Assert.AreEqual(
            QuickLauncherKeyAction.Previous,
            QuickLauncherKeyRouter.Route(Key.Up, KeyModifiers.None, isComposing: false));
        Assert.AreEqual(
            QuickLauncherKeyAction.Next,
            QuickLauncherKeyRouter.Route(Key.Down, KeyModifiers.None, isComposing: false));
        Assert.AreEqual(
            QuickLauncherKeyAction.Commit,
            QuickLauncherKeyRouter.Route(Key.Enter, KeyModifiers.None, isComposing: false));
        Assert.AreEqual(
            QuickLauncherKeyAction.Cancel,
            QuickLauncherKeyRouter.Route(Key.Escape, KeyModifiers.None, isComposing: false));
        Assert.AreEqual(
            QuickLauncherKeyAction.None,
            QuickLauncherKeyRouter.Route(Key.Enter, KeyModifiers.Alt, isComposing: false));
    }

    [TestMethod]
    public void Shortcut_RequiresAltOnlyAndNoSimulatedImePreedit()
    {
        Assert.IsTrue(QuickLauncherShortcut.Matches(
            Key.M,
            KeyModifiers.Alt,
            isComposing: false));
        Assert.IsFalse(QuickLauncherShortcut.Matches(
            Key.M,
            KeyModifiers.Alt,
            isComposing: true));
        Assert.IsFalse(QuickLauncherShortcut.Matches(
            Key.M,
            KeyModifiers.Control | KeyModifiers.Alt,
            isComposing: false));
        Assert.IsFalse(QuickLauncherShortcut.Matches(
            Key.M,
            KeyModifiers.None,
            isComposing: false));
    }
}
