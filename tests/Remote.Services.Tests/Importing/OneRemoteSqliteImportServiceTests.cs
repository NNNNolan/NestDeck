using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Remote.Core.Importing;
using Remote.Importers;
using Remote.Services.Importing;
using Remote.Services.Tests.Fakes;

namespace Remote.Services.Tests.Importing;

[TestClass]
public sealed class OneRemoteSqliteImportServiceTests
{
    [TestMethod]
    public async Task PreviewAndCommitUseStableSqliteIdWithoutChangingSource()
    {
        const string serverId = "00000000000000000000000041";
        using var database = SyntheticDatabase.Create(serverId);
        var hashBefore = Hash(database.Path);
        var writeBefore = File.GetLastWriteTimeUtc(database.Path);
        var store = new FakeHostStore();
        var service = new HostImportService(new ImportEngine(), store);
        var request = new ImportRequest(
            [database.Path],
            ImportFormat.OneRemoteSqlite);

        var plan = await service.PreviewAsync(request);

        Assert.AreEqual(1, plan.Rows.Count);
        var row = plan.Rows.Single();
        Assert.AreEqual(ImportPlanState.New, row.State);
        Assert.IsTrue(row.Candidate.CanSubmit);
        Assert.AreEqual(ImportFormat.OneRemoteSqlite, row.Candidate.SourceFormat);
        Assert.AreEqual(
            new ImportSourceKey(ImportFormat.OneRemoteSqlite, serverId),
            row.Candidate.StableSourceKey);
        Assert.AreEqual(0, (await store.GetImportCatalogAsync()).Hosts.Count);
        Assert.AreEqual(hashBefore, Hash(database.Path));

        var first = await service.CommitAsync(
            plan,
            [new ImportSelection(row.Index)]);

        Assert.AreEqual(1, first.Added);
        Assert.AreEqual(0, first.Updated);
        Assert.AreEqual(0, first.Failed);
        var firstCatalog = await store.GetImportCatalogAsync();
        Assert.AreEqual(1, firstCatalog.Hosts.Count);
        var binding = firstCatalog.SourceBindings.Single();
        Assert.AreEqual(
            new ImportSourceKey(ImportFormat.OneRemoteSqlite, serverId),
            binding.Source);
        Assert.AreEqual(firstCatalog.Hosts.Single().Id, binding.HostId);

        var secondPlan = await service.PreviewAsync(request);
        var existing = secondPlan.Rows.Single();
        Assert.AreEqual(ImportPlanState.Existing, existing.State);
        Assert.AreEqual(binding.HostId, existing.ExistingHostId);

        var second = await service.CommitAsync(
            secondPlan,
            [new ImportSelection(existing.Index)]);

        Assert.AreEqual(0, second.Added);
        Assert.AreEqual(0, second.Updated);
        Assert.AreEqual(1, second.Skipped);
        Assert.AreEqual(0, second.Failed);
        var secondCatalog = await store.GetImportCatalogAsync();
        Assert.AreEqual(1, secondCatalog.Hosts.Count);
        Assert.AreEqual(1, secondCatalog.SourceBindings.Count);
        Assert.AreEqual(binding, secondCatalog.SourceBindings.Single());
        Assert.AreEqual(hashBefore, Hash(database.Path));
        Assert.AreEqual(writeBefore, File.GetLastWriteTimeUtc(database.Path));
        Assert.IsFalse(File.Exists(database.Path + "-wal"));
        Assert.IsFalse(File.Exists(database.Path + "-shm"));
    }

    private static string Hash(string path)
    {
        return Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
    }

    private sealed class SyntheticDatabase : IDisposable
    {
        private SyntheticDatabase(string path)
        {
            Path = path;
        }

        public string Path { get; }

        public static SyntheticDatabase Create(string serverId)
        {
            var path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                $"remote-oneremote-{Guid.NewGuid():N}.db");
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Cache = SqliteCacheMode.Private,
                Pooling = false
            }.ToString();
            using (var connection = new SqliteConnection(connectionString))
            {
                connection.Open();
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = "PRAGMA journal_mode=DELETE;";
                    command.ExecuteScalar();
                }

                using (var command = connection.CreateCommand())
                {
                    command.CommandText =
                        """
                        CREATE TABLE Configs (
                            Key TEXT NOT NULL PRIMARY KEY,
                            Value TEXT NOT NULL
                        );
                        CREATE TABLE Servers (
                            Id TEXT NOT NULL PRIMARY KEY,
                            Protocol TEXT NOT NULL,
                            ClassVersion TEXT NOT NULL,
                            Json TEXT NOT NULL
                        );
                        """;
                    command.ExecuteNonQuery();
                }

                using (var command = connection.CreateCommand())
                {
                    command.CommandText =
                        """
                        INSERT INTO Servers (Id, Protocol, ClassVersion, Json)
                        VALUES ($id, 'SSH', 'Putty.SSH.V1', $json);
                        """;
                    command.Parameters.AddWithValue("$id", serverId);
                    command.Parameters.AddWithValue(
                        "$json",
                        """
                        {
                          "Protocol": "SSH",
                          "ClassVersion": "Putty.SSH.V1",
                          "DisplayName": "Synthetic service row",
                          "Address": "service.example.test",
                          "Port": "22",
                          "UserName": "alice"
                        }
                        """);
                    command.ExecuteNonQuery();
                }
            }

            return new SyntheticDatabase(path);
        }

        public void Dispose()
        {
            foreach (var suffix in new[] { "-wal", "-shm", "-journal" })
            {
                var sidecar = Path + suffix;
                if (File.Exists(sidecar))
                {
                    File.Delete(sidecar);
                }
            }

            if (File.Exists(Path))
            {
                File.Delete(Path);
            }
        }
    }
}
