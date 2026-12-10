using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Remote.Core.Importing;
using Remote.Core.Hosts;
using Remote.Data.Hosts;
using Remote.Importers;
using Remote.Services.Importing;
using Remote.UI.ViewModels.Imports;

namespace Remote.UI.Tests;

[TestClass]
public sealed class HostImportSqliteUiTests
{
    private static readonly string[] SourceNames =
    [
        "OpenSSH",
        "PuTTY",
        "MobaXterm",
        "SecureCRT",
        "Xshell",
        "FinalShell",
        "Tabby",
        "Netcatty",
        "1Remote"
    ];

    [TestMethod]
    public async Task OneRemoteSourceImportsOnlySshAndRdpAndCanBeReimported()
    {
        await UiTestRunner.RunAsync(async () =>
        {
            var directory = Path.Combine(
                Path.GetTempPath(),
                "Remote.UI.Tests",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var sourcePath = Path.Combine(directory, "1remote.db");
            var hostStorePath = Path.Combine(directory, "remote.db");

            try
            {
                CreateDatabase(sourcePath);
                var sourceBytes = File.ReadAllBytes(sourcePath);
                using var hostStore = new SqliteHostStore(hostStorePath);
                var importService = new HostImportService(new ImportEngine(), hostStore);
                var importer = new HostImportViewModel(importService);
                using (importer)
                {
                    importer.OpenCommand.Execute(null);

                    CollectionAssert.AreEqual(
                        SourceNames,
                        importer.Sources.Select(source => source.Name).ToArray());
                    HostImportPickRequest? pick = null;
                    importer.PickRequested += (_, request) => pick = request;
                    importer.Sources.Single(source => source.Name == "1Remote")
                        .ChooseCommand.Execute(null);

                    var request = pick ?? throw new AssertFailedException(
                        "The 1Remote file picker was not requested.");
                    Assert.AreEqual(ImportFormat.OneRemoteSqlite, request.Format);
                    Assert.IsFalse(request.IsFolder);
                    CollectionAssert.Contains(request.Patterns.ToArray(), "*.db");
                    CollectionAssert.Contains(
                        request.Patterns.ToArray(),
                        "*.sqlite");

                    await importer.PreviewAsync(
                        [sourcePath],
                        request.Format);

                    Assert.IsTrue(
                        importer.IsPreviewState,
                        importer.ErrorMessage ??
                        "The SQLite preview did not open.");
                    var row = importer.Rows.Single(item => item.Name == "SQLite host");
                    Assert.AreEqual("SQLite host", row.Name);
                    Assert.IsTrue(row.IsSelected);
                    Assert.AreEqual(
                        ImportFormat.OneRemoteSqlite,
                        row.Row.Candidate.SourceFormat);
                    Assert.AreEqual(2, importer.PendingAddCount);
                    Assert.AreEqual(2, importer.Rows.Count(item => item.IsSelected));
                    Assert.IsTrue(importer.Rows.Any(item => !item.IsSelectable));

                    await importer.CommitCommand.ExecuteAsync(null);

                    Assert.IsTrue(
                        importer.IsResultState,
                        importer.ErrorMessage ??
                        "The SQLite import did not finish.");
                    Assert.AreEqual(2, importer.ResultAdded);
                    Assert.AreEqual(0, importer.ResultFailed);

                    var catalog = await hostStore.GetImportCatalogAsync();
                    Assert.AreEqual(2, catalog.Hosts.Count);
                    CollectionAssert.AreEquivalent(
                        new[] { ConnectionProtocol.Ssh, ConnectionProtocol.Rdp },
                        catalog.Hosts.Select(host => host.Protocol).ToArray());
                    Assert.AreEqual(
                        ImportFormat.OneRemoteSqlite,
                        catalog.SourceBindings.First().Source.Format);

                    importer.CloseCommand.Execute(null);
                    importer.OpenCommand.Execute(null);
                    await importer.PreviewAsync([sourcePath], ImportFormat.OneRemoteSqlite);
                    Assert.AreEqual(0, importer.PendingAddCount);
                    Assert.IsFalse(importer.CanCommit);
                    var secondPlan = await importService.PreviewAsync(
                        new ImportRequest([sourcePath], ImportFormat.OneRemoteSqlite));
                    var secondResult = await importService.CommitAsync(secondPlan,
                        secondPlan.Rows.Where(item => item.State == ImportPlanState.Existing)
                            .Select(item => new ImportSelection(item.Index)).ToArray());
                    Assert.AreEqual(0, secondResult.Added);
                    Assert.AreEqual(0, secondResult.Updated);
                    Assert.AreEqual(3, secondResult.Skipped);
                    Assert.AreEqual(1, secondResult.Blocked);
                    Assert.AreEqual(2, secondResult.Skipped - secondResult.Blocked - secondResult.Unselected);
                    var secondCatalog = await hostStore.GetImportCatalogAsync();
                    Assert.AreEqual(2, secondCatalog.Hosts.Count);
                    Assert.AreEqual(2, secondCatalog.SourceBindings.Count);
                    Assert.IsTrue(secondCatalog.SourceBindings.All(binding =>
                        binding.Source.Format == ImportFormat.OneRemoteSqlite));
                    CollectionAssert.AreEqual(sourceBytes, File.ReadAllBytes(sourcePath));
                }
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                Directory.Delete(directory, recursive: true);
            }
        });
    }

    private static void CreateDatabase(string path)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = false
        }.ToString();

        using var connection = new SqliteConnection(connectionString);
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
            command.Parameters.AddWithValue(
                "$id",
                "00000000000000000000000061");
            command.Parameters.AddWithValue(
                "$json",
                """
                {
                  "Protocol": "SSH",
                  "ClassVersion": "Putty.SSH.V1",
                  "DisplayName": "SQLite host",
                  "Address": "sqlite.example.test",
                  "Port": "22",
                  "UserName": "alice"
                }
                """);
            command.ExecuteNonQuery();
        }

        foreach (var (id, protocol, version) in new[]
                 {
                     ("00000000000000000000000062", "RDP", "RDP.V1"),
                     ("00000000000000000000000063", "SFTP", "SFTP.V1")
                 })
        {
            using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO Servers (Id, Protocol, ClassVersion, Json) VALUES ($id, $protocol, $version, $json);";
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$protocol", protocol);
            command.Parameters.AddWithValue("$version", version);
            command.Parameters.AddWithValue("$json", System.Text.Json.JsonSerializer.Serialize(new
            {
                Protocol = protocol,
                ClassVersion = version,
                DisplayName = protocol + " host",
                Address = protocol.ToLowerInvariant() + ".example.test",
                UserName = "alice",
                Port = protocol == "RDP" ? "3389" : "22"
            }));
            command.ExecuteNonQuery();
        }
    }
}
