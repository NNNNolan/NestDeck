using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Hosts;
using NestDeck.Core.Importing;
using NestDeck.Data.Hosts;

namespace NestDeck.Data.Tests.Hosts;

[TestClass]
public sealed class SqliteHostStoreImportTests : IDisposable
{
    private string _testDirectory = null!;
    private string _databasePath = null!;
    private SqliteHostStore _store = null!;

    [TestInitialize]
    public void Initialize()
    {
        _testDirectory = Path.Combine(Path.GetTempPath(), "NestDeck.Tests", Guid.NewGuid().ToString("N"));
        _databasePath = Path.Combine(_testDirectory, "remote.db");
        _store = new SqliteHostStore(_databasePath);
    }

    [TestCleanup]
    public void Cleanup()
    {
        Dispose();
    }

    public void Dispose()
    {
        _store.Dispose();
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_testDirectory))
        {
            Directory.Delete(_testDirectory, recursive: true);
        }

        GC.SuppressFinalize(this);
    }

    [TestMethod]
    public async Task TryCommitImport_StaleCatalog_ReturnsFalseWithoutWrites()
    {
        var expected = await _store.GetImportCatalogAsync();
        var imported = CreateHost("Imported", "imported.example.com");
        var binding = CreateBinding("stable-1", imported.Id);
        _ = await _store.SaveAsync(CreateHost("Concurrent", "concurrent.example.com"));

        var committed = await _store.TryCommitImportAsync(
            expected,
            [imported],
            [binding]);

        Assert.IsFalse(committed);
        var catalog = await _store.GetImportCatalogAsync();
        Assert.AreEqual(1, catalog.Hosts.Count);
        Assert.IsFalse(catalog.Hosts.Any(host => host.Id == imported.Id));
        Assert.AreEqual(0, catalog.SourceBindings.Count);
    }

    [TestMethod]
    public async Task TryCommitImport_WritesHostsAndOnlyProvidedBindings()
    {
        var first = CreateHost("First", "first.example.com");
        var firstBinding = CreateBinding("stable-1", first.Id);
        var expected = await _store.GetImportCatalogAsync();

        Assert.IsTrue(await _store.TryCommitImportAsync(
            expected,
            [first],
            [firstBinding]));

        var afterFirst = await _store.GetImportCatalogAsync();
        Assert.AreEqual(1, afterFirst.Hosts.Count);
        Assert.AreEqual(1, afterFirst.Hosts[0].Revision);
        CollectionAssert.AreEqual(
            new[] { firstBinding },
            afterFirst.SourceBindings.ToArray());

        var second = CreateHost("Second", "second.example.com");
        var secondBinding = CreateBinding("stable-2", second.Id);
        Assert.IsTrue(await _store.TryCommitImportAsync(
            afterFirst,
            [second],
            [secondBinding]));

        var afterSecond = await _store.GetImportCatalogAsync();
        Assert.AreEqual(2, afterSecond.Hosts.Count);
        CollectionAssert.AreEquivalent(
            new[] { firstBinding, secondBinding },
            afterSecond.SourceBindings.ToArray());
    }

    [TestMethod]
    public async Task LegacyOneRemoteBindingLoadsAndDeleteCascades()
    {
        var host = CreateHost("Imported", "imported.example.com");
        var binding = new ImportSourceBinding(
            new ImportSourceKey(ImportFormat.OneRemoteSqlite, "legacy-1"),
            host.Id);
        var expected = await _store.GetImportCatalogAsync();

        Assert.IsTrue(await _store.TryCommitImportAsync(
            expected,
            [host],
            [binding]));

        var importedCatalog = await _store.GetImportCatalogAsync();
        CollectionAssert.AreEqual(
            new[] { binding },
            importedCatalog.SourceBindings.ToArray());
        var imported = importedCatalog.Hosts.Single();
        await _store.DeleteAsync(imported.Id, imported.Revision);

        var catalog = await _store.GetImportCatalogAsync();
        Assert.AreEqual(0, catalog.Hosts.Count);
        Assert.AreEqual(0, catalog.SourceBindings.Count);
        Assert.AreEqual(0, await CountBindingsAsync());
    }

    [TestMethod]
    public async Task TryCommitImport_StableSourceCannotRebindToDifferentHost()
    {
        var first = CreateHost("First", "first.example.com");
        var firstBinding = CreateBinding("stable-1", first.Id);
        var expected = await _store.GetImportCatalogAsync();
        Assert.IsTrue(await _store.TryCommitImportAsync(
            expected,
            [first],
            [firstBinding]));

        var afterFirst = await _store.GetImportCatalogAsync();
        Assert.IsTrue(await _store.TryCommitImportAsync(afterFirst, [], [firstBinding]));

        var second = CreateHost("Second", "second.example.com");
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            _store.TryCommitImportAsync(
                afterFirst,
                [second],
                [CreateBinding("stable-1", second.Id)]));

        var catalog = await _store.GetImportCatalogAsync();
        Assert.AreEqual(1, catalog.Hosts.Count);
        Assert.IsFalse(catalog.Hosts.Any(host => host.Id == second.Id));
        var binding = catalog.SourceBindings.Single();
        Assert.AreEqual(ImportFormat.Motty, binding.Source.Format);
        Assert.AreEqual("stable-1", binding.Source.RecordId);
        Assert.AreEqual(first.Id, binding.HostId);
        Assert.AreEqual(1, await CountBindingsAsync());
    }

    [DataTestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    public async Task TryCommitImport_InvalidSourceRecordId_DoesNotWrite(int invalidKind)
    {
        var host = CreateHost("Invalid source", "invalid.example.com");
        var recordId = invalidKind switch
        {
            0 => string.Empty,
            1 => new string('x', 257),
            2 => "\u0001",
            _ => "   "
        };
        var expected = await _store.GetImportCatalogAsync();

        await Assert.ThrowsExactlyAsync<ArgumentException>(() =>
            _store.TryCommitImportAsync(
                expected,
                [host],
                [new ImportSourceBinding(
                    new ImportSourceKey(ImportFormat.Motty, recordId),
                    host.Id)]));

        var catalog = await _store.GetImportCatalogAsync();
        Assert.AreEqual(0, catalog.Hosts.Count);
        Assert.AreEqual(0, catalog.SourceBindings.Count);
    }

    [TestMethod]
    public async Task TryCommitImport_BindingFailureRollsBackAllWrites()
    {
        var first = CreateHost("First", "first.example.com");
        var second = CreateHost("Second", "second.example.com");
        var expected = await _store.GetImportCatalogAsync();

        await Assert.ThrowsExactlyAsync<SqliteException>(() =>
            _store.TryCommitImportAsync(
                expected,
                [first, second],
                [
                    CreateBinding("stable-1", first.Id),
                    CreateBinding("missing-host", Guid.NewGuid())
                ]));

        var catalog = await _store.GetImportCatalogAsync();
        Assert.AreEqual(0, catalog.Hosts.Count);
        Assert.AreEqual(0, catalog.SourceBindings.Count);
        Assert.AreEqual(0, await CountBindingsAsync());
    }

    [TestMethod]
    public async Task TryCommitImport_EmptyPlan_LeavesCatalogUnchanged()
    {
        var seeded = await _store.SaveAsync(CreateHost("Existing", "existing.example.com"));
        var expected = await _store.GetImportCatalogAsync();

        Assert.IsTrue(await _store.TryCommitImportAsync(expected, [], []));

        var catalog = await _store.GetImportCatalogAsync();
        Assert.AreEqual(1, catalog.Hosts.Count);
        Assert.AreEqual(seeded.Revision, catalog.Hosts[0].Revision);
        Assert.AreEqual(0, catalog.SourceBindings.Count);
    }

    private async Task<int> CountBindingsAsync()
    {
        await using var connection = new SqliteConnection($"Data Source={_databasePath};Mode=ReadOnly");
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM ImportSourceBindings;";
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private static HostProfile CreateHost(string name, string address)
    {
        return new HostProfile
        {
            Id = Guid.NewGuid(),
            Name = name,
            Address = address,
            Port = 22,
            Username = "operator",
            Protocol = ConnectionProtocol.Ssh,
            GroupPath = "Imported",
            Tags = ["imported"],
            Revision = 0
        };
    }

    private static ImportSourceBinding CreateBinding(string recordId, Guid hostId)
    {
        return new ImportSourceBinding(
            new ImportSourceKey(ImportFormat.Motty, recordId),
            hostId);
    }
}
