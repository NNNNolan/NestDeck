using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.AI;
using NestDeck.Core.Events;
using NestDeck.Core.Hosts;
using NestDeck.Core.Importing;
using NestDeck.Core.Security;
using NestDeck.Data.Hosts;

namespace NestDeck.Data.Tests.Hosts;

[TestClass]
public sealed class SqliteHostStoreTests : IDisposable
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
    public async Task SaveAndLoad_PersistsFieldsAndIncrementsRevision()
    {
        var host = CreateHost();

        var created = await _store.SaveAsync(host);
        var loaded = await _store.GetAsync(created.Id);

        Assert.IsNotNull(loaded);
        Assert.AreEqual(1, created.Revision);
        Assert.AreEqual(created.Id, loaded.Id);
        Assert.AreEqual(host.Name, loaded.Name);
        Assert.AreEqual(host.Address, loaded.Address);
        Assert.AreEqual(host.Port, loaded.Port);
        Assert.AreEqual(host.Username, loaded.Username);
        Assert.AreEqual(host.Protocol, loaded.Protocol);
        Assert.AreEqual(host.GroupPath, loaded.GroupPath);
        CollectionAssert.AreEqual(host.Tags.ToArray(), loaded.Tags.ToArray());
        Assert.AreEqual(host.Notes, loaded.Notes);
        Assert.AreEqual(host.CredentialStrategy, loaded.CredentialStrategy);
        Assert.AreEqual(host.CredentialReference, loaded.CredentialReference);
        Assert.IsNull(loaded.PrivateKeyReference);
        Assert.AreEqual(host.SshOptions.AuthenticationMethod, loaded.SshOptions.AuthenticationMethod);
        Assert.AreEqual(host.SshOptions.OpenSftpOnConnected, loaded.SshOptions.OpenSftpOnConnected);
        Assert.AreEqual(host.SshOptions.SftpStartupPath, loaded.SshOptions.SftpStartupPath);
        Assert.AreEqual(host.SshOptions.DefaultEntry, loaded.SshOptions.DefaultEntry);

        var updated = await _store.SaveAsync(created with
        {
            Name = "Updated",
            LastConnectedUtc = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero)
        });

        Assert.AreEqual(2, updated.Revision);
        Assert.AreEqual("Updated", (await _store.GetAsync(updated.Id))?.Name);
    }

    [TestMethod]
    public async Task SaveAndLoad_PersistsRdpRouteDisplayAndClipboardOptions()
    {
        var host = CreateHost() with
        {
            Protocol = ConnectionProtocol.Rdp,
            Port = 3389,
            PrivateKeyReference = "stale-key",
            RdpOptions = new RdpOptions
            {
                Domain = "EXAMPLE",
                GatewayMode = RdpGatewayMode.Required,
                GatewayHost = "gw.example.com",
                GatewayPort = 443,
                GatewayUsername = "GatewayAdmin",
                GatewayCredentialReference = "gateway-login",
                DesktopWidth = 1440,
                DesktopHeight = 900,
                TextClipboardEnabled = false
            }
        };

        var created = await _store.SaveAsync(host);
        var loaded = await _store.GetAsync(created.Id);

        Assert.IsNotNull(loaded);
        Assert.IsNull(loaded.PrivateKeyReference);
        Assert.AreEqual("EXAMPLE", loaded.RdpOptions.Domain);
        Assert.AreEqual(RdpGatewayMode.Required, loaded.RdpOptions.GatewayMode);
        Assert.AreEqual("gw.example.com", loaded.RdpOptions.GatewayHost);
        Assert.AreEqual(443, loaded.RdpOptions.GatewayPort.Value);
        Assert.AreEqual("GatewayAdmin", loaded.RdpOptions.GatewayUsername);
        Assert.AreEqual("gateway-login", loaded.RdpOptions.GatewayCredentialReference);
        Assert.AreEqual(1440, loaded.RdpOptions.DesktopWidth.Value);
        Assert.AreEqual(900, loaded.RdpOptions.DesktopHeight.Value);
        Assert.IsFalse(loaded.RdpOptions.TextClipboardEnabled);
    }

    [TestMethod]
    public async Task SaveAndLoad_PersistsPrivateKeyPassphraseReference()
    {
        var host = CreateHost() with
        {
            CredentialReference = null,
            PrivateKeyReference = "C:\\keys\\id_ed25519",
            SshOptions = new SshOptions
            {
                AuthenticationMethod = SshAuthenticationMethod.PrivateKey,
                PrivateKeyPassphraseReference = "ssh/private-key-passphrase"
            }
        };

        var created = await _store.SaveAsync(host);
        var loaded = await _store.GetAsync(created.Id);

        Assert.IsNotNull(loaded);
        Assert.AreEqual("C:\\keys\\id_ed25519", loaded.PrivateKeyReference);
        Assert.AreEqual(
            "ssh/private-key-passphrase",
            loaded.SshOptions.PrivateKeyPassphraseReference);
    }

    [TestMethod]
    public async Task Save_WithStaleRevision_ReportsConflict()
    {
        var created = await _store.SaveAsync(CreateHost());
        _ = await _store.SaveAsync(created with { Name = "First edit" });

        var exception = await Assert.ThrowsAsync<HostRevisionConflictException>(
            () => _store.SaveAsync(created with { Name = "Stale edit" }));

        Assert.AreEqual(created.Id, exception.HostId);
        Assert.AreEqual(1, exception.ExpectedRevision);
        Assert.AreEqual(2, exception.CurrentRevision);
    }

    [TestMethod]
    public async Task Delete_RemovesHostAndRejectsStaleRevision()
    {
        var created = await _store.SaveAsync(CreateHost());
        var updated = await _store.SaveAsync(created with { Name = "Changed" });

        var exception = await Assert.ThrowsAsync<HostRevisionConflictException>(
            () => _store.DeleteAsync(created.Id, created.Revision));
        Assert.AreEqual(updated.Revision, exception.CurrentRevision);

        await _store.DeleteAsync(updated.Id, updated.Revision);
        Assert.IsNull(await _store.GetAsync(updated.Id));
    }

    [TestMethod]
    public async Task Save_UsesParametersAndSchemaHasNoPasswordColumn()
    {
        var hostileText = "Robert'); DROP TABLE HostProfiles;--";
        var host = CreateHost() with
        {
            Name = hostileText,
            Notes = "password=should-not-be-a-column"
        };

        _ = await _store.SaveAsync(host);
        var hosts = await _store.ListAsync();

        Assert.AreEqual(1, hosts.Count);
        Assert.AreEqual(hostileText, hosts[0].Name);

        await using var connection = new SqliteConnection($"Data Source={_databasePath};Mode=ReadOnly");
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*)
            FROM pragma_table_info('HostProfiles')
            WHERE lower(name) LIKE '%password%' OR lower(name) LIKE '%secret%';
            """;
        var secretColumnCount = Convert.ToInt32(await command.ExecuteScalarAsync());
        Assert.AreEqual(0, secretColumnCount);
    }

    [TestMethod]
    public async Task Initialization_RecordsSchemaVersion()
    {
        _ = await _store.ListAsync();

        await using var connection = new SqliteConnection($"Data Source={_databasePath};Mode=ReadOnly");
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Version FROM SchemaMetadata WHERE Component = 'hosts';";
        var version = Convert.ToInt32(await command.ExecuteScalarAsync());

        Assert.AreEqual(14, version);

        using var tableCommand = connection.CreateCommand();
        tableCommand.CommandText = """
            SELECT COUNT(*)
            FROM sqlite_master
            WHERE type = 'table'
              AND name IN (
                  'PendingSecretCleanups',
                  'ImportSourceBindings',
                  'EventLog',
                  'AiHistory',
                  'AiHistoryMessages',
                  'PublicDescriptionTranslations',
                  'AiHistorySshActions',
                  'AiHistorySshPermissions',
                  'HostGroups');
            """;
        Assert.AreEqual(9, Convert.ToInt32(await tableCommand.ExecuteScalarAsync()));
    }

    [TestMethod]
    public async Task Initialization_MigratesVersion1AndPreservesLegacyFields()
    {
        var legacyId = Guid.NewGuid();
        await CreateVersion1DatabaseAsync(legacyId);

        var hosts = await _store.ListAsync();

        Assert.AreEqual(1, hosts.Count);
        var host = hosts[0];
        Assert.AreEqual(legacyId, host.Id);
        Assert.AreEqual("Legacy", host.Name);
        Assert.AreEqual("legacy.example.com", host.Address);
        Assert.AreEqual("legacy-ref", host.CredentialReference);
        Assert.AreEqual("legacy-key", host.PrivateKeyReference);
        Assert.AreEqual(1, host.Revision);
        Assert.AreEqual(CredentialStrategy.AskEveryTime, host.CredentialStrategy);
        Assert.AreEqual(SshAuthenticationMethod.Password, host.SshOptions.AuthenticationMethod);
        Assert.AreEqual(SshDefaultEntry.Terminal, host.SshOptions.DefaultEntry);
        Assert.AreEqual(string.Empty, host.SshOptions.SftpStartupPath);
        Assert.AreEqual(RdpGatewayMode.Direct, host.RdpOptions.GatewayMode);
        Assert.IsTrue(host.RdpOptions.TextClipboardEnabled);
        Assert.AreEqual(14, await ReadSchemaVersionAsync());
        Assert.IsTrue(await TableExistsAsync("PendingSecretCleanups"));
        Assert.IsTrue(await TableExistsAsync("ImportSourceBindings"));
        Assert.IsTrue(await TableExistsAsync("EventLog"));
        Assert.IsTrue(await TableExistsAsync("AiHistory"));
        Assert.IsTrue(await TableExistsAsync("AiHistoryMessages"));

        var updated = await _store.SaveAsync(host with { Name = "Migrated" });
        Assert.AreEqual(2, updated.Revision);
        Assert.AreEqual("Migrated", (await _store.GetAsync(legacyId))?.Name);
    }

    [TestMethod]
    public async Task Initialization_MigratesVersion2AndCreatesCleanupQueue()
    {
        var legacyId = Guid.NewGuid();
        await CreateVersion2DatabaseAsync(legacyId);

        var hosts = await _store.ListAsync();

        Assert.AreEqual(1, hosts.Count);
        Assert.AreEqual(legacyId, hosts[0].Id);
        Assert.AreEqual(14, await ReadSchemaVersionAsync());
        Assert.IsTrue(await TableExistsAsync("PendingSecretCleanups"));
        Assert.IsTrue(await TableExistsAsync("ImportSourceBindings"));
        Assert.IsTrue(await TableExistsAsync("EventLog"));
        Assert.IsTrue(await TableExistsAsync("AiHistory"));
        Assert.IsTrue(await TableExistsAsync("AiHistoryMessages"));
    }

    [TestMethod]
    public async Task Initialization_MigratesVersion3AndCreatesImportBindings()
    {
        var legacyId = Guid.NewGuid();
        await CreateVersion3DatabaseAsync(legacyId);

        var catalog = await _store.GetImportCatalogAsync();

        Assert.AreEqual(1, catalog.Hosts.Count);
        Assert.AreEqual(legacyId, catalog.Hosts[0].Id);
        Assert.AreEqual(0, catalog.SourceBindings.Count);
        Assert.AreEqual(14, await ReadSchemaVersionAsync());
        Assert.IsTrue(await TableExistsAsync("PendingSecretCleanups"));
        Assert.IsTrue(await TableExistsAsync("ImportSourceBindings"));
        Assert.IsTrue(await TableExistsAsync("EventLog"));
        Assert.IsTrue(await TableExistsAsync("AiHistory"));
        Assert.IsTrue(await TableExistsAsync("AiHistoryMessages"));
    }

    [TestMethod]
    public async Task Initialization_MigratesVersion4AndPreservesImportBindings()
    {
        var legacyId = Guid.NewGuid();
        await CreateVersion3DatabaseAsync(legacyId);
        await using (var connection = new SqliteConnection($"Data Source={_databasePath}"))
        {
            await connection.OpenAsync();
            using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE SchemaMetadata SET Version = 4 WHERE Component = 'hosts';

                CREATE TABLE ImportSourceBindings (
                    Format INTEGER NOT NULL,
                    RecordId TEXT NOT NULL,
                    HostId TEXT NOT NULL,
                    PRIMARY KEY (Format, RecordId),
                    FOREIGN KEY (HostId) REFERENCES HostProfiles(Id) ON DELETE CASCADE
                );

                CREATE INDEX IX_ImportSourceBindings_HostId
                ON ImportSourceBindings (HostId);

                INSERT INTO ImportSourceBindings (Format, RecordId, HostId)
                VALUES ($format, 'legacy-record', $hostId);
                """;
            command.Parameters.AddWithValue("$format", (int)ImportFormat.OneRemoteJson);
            command.Parameters.AddWithValue("$hostId", legacyId.ToString("D"));
            await command.ExecuteNonQueryAsync();
        }

        var catalog = await _store.GetImportCatalogAsync();

        Assert.AreEqual(1, catalog.Hosts.Count);
        Assert.AreEqual(legacyId, catalog.Hosts[0].Id);
        Assert.AreEqual(1, catalog.SourceBindings.Count);
        Assert.AreEqual(ImportFormat.OneRemoteJson, catalog.SourceBindings[0].Source.Format);
        Assert.AreEqual("legacy-record", catalog.SourceBindings[0].Source.RecordId);
        Assert.AreEqual(legacyId, catalog.SourceBindings[0].HostId);
        Assert.AreEqual(14, await ReadSchemaVersionAsync());
        Assert.IsTrue(await TableExistsAsync("EventLog"));
        Assert.IsTrue(await TableExistsAsync("AiHistory"));
        Assert.IsTrue(await TableExistsAsync("AiHistoryMessages"));
    }

    [TestMethod]
    public async Task Initialization_MigratesVersion5AndPreservesHostsAndEventLog()
    {
        var legacyId = Guid.NewGuid();
        await CreateVersion5DatabaseAsync(legacyId);

        var hosts = await _store.ListAsync();
        var events = await _store.QueryAsync(new EventLogQuery
        {
            FromUtc = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            ToUtcExclusive = new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero),
        });

        Assert.AreEqual(1, hosts.Count);
        Assert.AreEqual(legacyId, hosts[0].Id);
        Assert.AreEqual("Version five", hosts[0].Name);
        Assert.AreEqual(14, await ReadSchemaVersionAsync());
        Assert.AreEqual(1, events.Count);
        Assert.AreEqual(EventProtocol.Ssh, events[0].Protocol);
        Assert.AreEqual(EventCategory.Connection, events[0].Category);
        Assert.AreEqual(EventStage.Succeeded, events[0].Stage);
        Assert.AreEqual(legacyId, events[0].HostId);
        Assert.IsTrue(await TableExistsAsync("AiHistory"));
        Assert.IsTrue(await TableExistsAsync("AiHistoryMessages"));

        var updated = await _store.SaveAsync(hosts[0] with { Name = "Migrated five" });
        Assert.AreEqual(2, updated.Revision);
    }

    [TestMethod]
    public async Task Initialization_MigratesVersion9GroupPathsAndAncestors()
    {
        var legacyId = Guid.NewGuid();
        await CreateVersion2DatabaseAsync(legacyId);
        await using (var connection = new SqliteConnection($"Data Source={_databasePath}"))
        {
            await connection.OpenAsync();
            using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE SchemaMetadata SET Version = 9 WHERE Component = 'hosts';
                UPDATE HostProfiles SET GroupPath = 'Team/Production' WHERE Id = $id;
                """;
            command.Parameters.AddWithValue("$id", legacyId.ToString("D"));
            await command.ExecuteNonQueryAsync();
        }

        CollectionAssert.AreEqual(
            new[] { "Team", "Team/Production" },
            (await _store.ListGroupsAsync()).ToArray());
        Assert.AreEqual("Team/Production", (await _store.ListAsync()).Single().GroupPath);
        Assert.AreEqual(14, await ReadSchemaVersionAsync());
        Assert.IsTrue(await TableExistsAsync("HostGroups"));
    }

    [TestMethod]
    public async Task Initialization_MigratesVersion12ProtocolConstraintsAndPreservesHistory()
    {
        var hostId = Guid.NewGuid();
        var conversationId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var actionId = Guid.NewGuid();
        var paneId = Guid.NewGuid();
        const long oldEventId = 41;
        await CreateVersion12DatabaseAsync(
            hostId,
            conversationId,
            sessionId,
            oldEventId,
            actionId,
            paneId);

        _ = await _store.ListAsync();

        Assert.AreEqual(14, await ReadSchemaVersionAsync());
        var events = await _store.QueryAsync(new EventLogQuery
        {
            FromUtc = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            ToUtcExclusive = new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero),
        });
        Assert.AreEqual(1, events.Count);
        Assert.AreEqual(oldEventId, events[0].Id);
        Assert.AreEqual(EventProtocol.Ssh, events[0].Protocol);
        Assert.AreEqual(hostId, events[0].HostId);

        var addedEvent = await _store.AddAsync(
            new EventLogDraft
            {
                Protocol = EventProtocol.Vnc,
                Category = EventCategory.Connection,
                Stage = EventStage.Succeeded,
                HostId = hostId,
                SessionId = sessionId,
            },
            new DateTimeOffset(2026, 7, 1, 0, 0, 0, TimeSpan.Zero));
        Assert.IsGreaterThan(oldEventId, addedEvent.Id);

        IAiHistoryStore history = _store;
        var migrated = await history.GetAsync(conversationId);
        Assert.IsNotNull(migrated);
        Assert.AreEqual<ConnectionProtocol?>(
            ConnectionProtocol.Rdp,
            migrated.Summary.Protocol);
        Assert.AreEqual("Legacy AI", migrated.Summary.Title);
        Assert.AreEqual("legacy prompt", migrated.Messages.Single().Content);
        Assert.AreEqual(actionId, migrated.SshActions.Single().Id);
        Assert.AreEqual("permission-hash", migrated.SshPermissionHashes.Single());

        var vncConversationId = Guid.NewGuid();
        var writeStatus = await history.UpsertAsync(new AiHistoryTranscript(
            new AiHistorySummary(
                vncConversationId,
                sessionId,
                hostId,
                ConnectionProtocol.Vnc,
                "VNC session",
                new DateTimeOffset(2026, 8, 1, 0, 0, 0, TimeSpan.Zero)),
            [new AiMessage(AiRole.User, "show desktop")]));
        Assert.AreEqual(AiHistoryWriteStatus.Saved, writeStatus);
        var vncHistory = await history.GetAsync(vncConversationId);
        Assert.IsNotNull(vncHistory);
        Assert.AreEqual(ConnectionProtocol.Vnc, vncHistory.Summary.Protocol);

        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            ForeignKeys = true,
        }.ToString());
        await connection.OpenAsync();
        using (var indexCommand = connection.CreateCommand())
        {
            indexCommand.CommandText = """
                SELECT COUNT(*)
                FROM sqlite_master
                WHERE type = 'index'
                  AND name IN (
                      'IX_EventLog_OccurredUtc_Protocol',
                      'IX_EventLog_HostId_OccurredUtc',
                      'IX_AiHistory_Active_LastActivity',
                      'IX_AiHistory_Session_LastActivity');
                """;
            Assert.AreEqual(4, Convert.ToInt32(await indexCommand.ExecuteScalarAsync()));
        }

        using (var foreignKeyCommand = connection.CreateCommand())
        {
            foreignKeyCommand.CommandText = "PRAGMA foreign_key_check;";
            await using var reader = await foreignKeyCommand.ExecuteReaderAsync();
            Assert.IsFalse(await reader.ReadAsync());
        }

        using (var deleteCommand = connection.CreateCommand())
        {
            deleteCommand.CommandText = """
                DELETE FROM AiHistory WHERE ConversationId = $conversationId;
                SELECT
                    (SELECT COUNT(*) FROM AiHistoryMessages WHERE ConversationId = $conversationId),
                    (SELECT COUNT(*) FROM AiHistorySshActions WHERE ConversationId = $conversationId),
                    (SELECT COUNT(*) FROM AiHistorySshPermissions WHERE ConversationId = $conversationId);
                """;
            deleteCommand.Parameters.AddWithValue(
                "$conversationId",
                conversationId.ToString("D"));
            await using var reader = await deleteCommand.ExecuteReaderAsync();
            Assert.IsTrue(await reader.ReadAsync());
            Assert.AreEqual(0, reader.GetInt32(0));
            Assert.AreEqual(0, reader.GetInt32(1));
            Assert.AreEqual(0, reader.GetInt32(2));
        }
    }

    [TestMethod]
    public async Task Initialization_MigratesVersion13WithoutResettingTerminalOptions()
    {
        var host = CreateHost() with
        {
            TelnetOptions = new TelnetOptions { TerminalType = "vt100" },
            SerialOptions = new SerialOptions { BaudRate = 9600 },
            VncOptions = new VncOptions { Shared = false }
        };
        using (var previous = new SqliteHostStore(_databasePath))
        {
            await previous.SaveAsync(host);
        }

        await using (var connection = new SqliteConnection($"Data Source={_databasePath}"))
        {
            await connection.OpenAsync();
            using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE SchemaMetadata SET Version = 13 WHERE Component = 'hosts';
                UPDATE HostProfiles SET SshOptions =
                    '{"authenticationMethod":"password","openSftpOnConnected":true,"sftpStartupPath":"/srv/application","defaultEntry":"terminal"}';
                """;
            await command.ExecuteNonQueryAsync();
        }

        var migrated = await _store.GetAsync(host.Id);
        Assert.IsNotNull(migrated);
        Assert.AreEqual(14, await ReadSchemaVersionAsync());
        Assert.AreEqual(host.CredentialReference, migrated.CredentialReference);
        Assert.AreEqual(host.SshOptions.SftpStartupPath, migrated.SshOptions.SftpStartupPath);
        Assert.IsNull(migrated.SshOptions.JumpHostId);
        Assert.IsNull(migrated.SshOptions.Proxy);
        Assert.IsNull(migrated.SshOptions.ProxyCredentialReference);
        Assert.IsEmpty(migrated.SshOptions.Tunnels);
        Assert.AreEqual(host.TelnetOptions, migrated.TelnetOptions);
        Assert.AreEqual(host.SerialOptions, migrated.SerialOptions);
        Assert.AreEqual(host.VncOptions, migrated.VncOptions);

        var local = await _store.SaveAsync(CreateHost() with
        {
            Protocol = ConnectionProtocol.Local,
            Address = "PowerShell 7",
            Port = HostProfileRules.GetDefaultPort(ConnectionProtocol.Local)
        });
        Assert.AreEqual(ConnectionProtocol.Local, (await _store.GetAsync(local.Id))?.Protocol);
        Assert.AreEqual(string.Empty, local.Username);
        Assert.IsNull(local.CredentialReference);
        Assert.AreEqual("PowerShell 7", HostProfileRules.FormatEndpoint(local));
        await _store.AddAsync(new EventLogDraft
        {
            Protocol = EventProtocol.Local,
            Category = EventCategory.Connection,
            Stage = EventStage.Succeeded,
            HostId = local.Id,
            SessionId = Guid.NewGuid()
        }, DateTimeOffset.UtcNow);
    }

    [TestMethod]
    public async Task CreateGroup_PersistsEmptyGroupAndAncestors()
    {
        await _store.CreateGroupAsync("Ops/Region/East");
        _store.Dispose();

        using var reopened = new SqliteHostStore(_databasePath);
        CollectionAssert.AreEqual(
            new[] { "Ops", "Ops/Region", "Ops/Region/East" },
            (await reopened.ListGroupsAsync()).ToArray());
        Assert.AreEqual(0, (await reopened.ListAsync()).Count);
    }

    [TestMethod]
    public async Task RenameGroup_RenamesSubtreeHostsAndPreservesOutsideGroups()
    {
        var rootHost = await _store.SaveAsync(CreateHost() with { GroupPath = "Team" });
        var childHost = await _store.SaveAsync(CreateHost() with { GroupPath = "Team/Child" });
        var outside = await _store.SaveAsync(CreateHost() with { GroupPath = "TeamMate" });
        await _store.CreateGroupAsync("Team/Empty");

        await _store.RenameGroupAsync("team", "Ops");

        CollectionAssert.Contains((await _store.ListGroupsAsync()).ToArray(), "Ops");
        CollectionAssert.Contains((await _store.ListGroupsAsync()).ToArray(), "Ops/Child");
        CollectionAssert.Contains((await _store.ListGroupsAsync()).ToArray(), "Ops/Empty");
        CollectionAssert.Contains((await _store.ListGroupsAsync()).ToArray(), "TeamMate");
        Assert.IsFalse((await _store.ListGroupsAsync()).Any(path =>
            path.Equals("Team", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("Team/", StringComparison.OrdinalIgnoreCase)));
        var rootAfter = await _store.GetAsync(rootHost.Id);
        var childAfter = await _store.GetAsync(childHost.Id);
        var outsideAfter = await _store.GetAsync(outside.Id);
        Assert.IsNotNull(rootAfter);
        Assert.IsNotNull(childAfter);
        Assert.IsNotNull(outsideAfter);
        Assert.AreEqual("Ops", rootAfter.GroupPath);
        Assert.AreEqual(rootHost.Revision + 1, rootAfter.Revision);
        Assert.AreEqual("Ops/Child", childAfter.GroupPath);
        Assert.AreEqual(childHost.Revision + 1, childAfter.Revision);
        Assert.AreEqual("TeamMate", outsideAfter.GroupPath);
        Assert.AreEqual(outside.Revision, outsideAfter.Revision);

        await _store.RenameGroupAsync("Ops/Child", "QA");
        Assert.AreEqual("Ops/QA", (await _store.GetAsync(childHost.Id))!.GroupPath);
        Assert.AreEqual("Ops", (await _store.GetAsync(rootHost.Id))!.GroupPath);
        CollectionAssert.Contains((await _store.ListGroupsAsync()).ToArray(), "Ops/QA");

        await _store.RenameGroupAsync("ops/qa", "Release");
        Assert.AreEqual("Ops/Release", (await _store.GetAsync(childHost.Id))!.GroupPath);
        CollectionAssert.Contains((await _store.ListGroupsAsync()).ToArray(), "Ops/Release");

        await _store.RenameGroupAsync("OPS", "ops");
        _store.Dispose();
        using var reopened = new SqliteHostStore(_databasePath);
        CollectionAssert.Contains((await reopened.ListGroupsAsync()).ToArray(), "ops");
        CollectionAssert.Contains((await reopened.ListGroupsAsync()).ToArray(), "ops/Release");
        CollectionAssert.Contains((await reopened.ListGroupsAsync()).ToArray(), "ops/Empty");
        Assert.AreEqual("ops/Release", (await reopened.GetAsync(childHost.Id))!.GroupPath);
        Assert.AreEqual("TeamMate", (await reopened.GetAsync(outside.Id))!.GroupPath);
    }

    [TestMethod]
    public async Task RenameGroup_ExistingTargetFailsWithoutChangingSubtree()
    {
        var host = await _store.SaveAsync(CreateHost() with { GroupPath = "Team/Child" });
        await _store.CreateGroupAsync("Ops");

        var exception = await Assert.ThrowsExactlyAsync<HostValidationException>(() =>
            _store.RenameGroupAsync("Team", "Ops"));

        var error = exception.Errors.Single();
        Assert.AreEqual("groupPath", error.Field);
        Assert.AreEqual("already-exists", error.Code);
        var after = await _store.GetAsync(host.Id);
        Assert.IsNotNull(after);
        Assert.AreEqual("Team/Child", after.GroupPath);
        Assert.AreEqual(host.Revision, after.Revision);
        CollectionAssert.Contains((await _store.ListGroupsAsync()).ToArray(), "Team/Child");
        CollectionAssert.Contains((await _store.ListGroupsAsync()).ToArray(), "Ops");
    }

    [TestMethod]
    public async Task DeleteGroup_ClearsSubtreeMembershipAndPreservesHosts()
    {
        var parent = await _store.SaveAsync(CreateHost() with { GroupPath = "Team" });
        var child = await _store.SaveAsync(CreateHost() with { GroupPath = "Team/Child" });
        var outside = await _store.SaveAsync(CreateHost() with { GroupPath = "TeamMate" });

        await _store.DeleteGroupAsync("Team");

        var parentAfter = await _store.GetAsync(parent.Id);
        var childAfter = await _store.GetAsync(child.Id);
        var outsideAfter = await _store.GetAsync(outside.Id);
        Assert.IsNotNull(parentAfter);
        Assert.IsNotNull(childAfter);
        Assert.IsNotNull(outsideAfter);
        Assert.AreEqual(string.Empty, parentAfter.GroupPath);
        Assert.AreEqual(string.Empty, childAfter.GroupPath);
        Assert.AreEqual(parent.Revision + 1, parentAfter.Revision);
        Assert.AreEqual(child.Revision + 1, childAfter.Revision);
        Assert.AreEqual(parent.CredentialReference, parentAfter.CredentialReference);
        Assert.AreEqual(child.CredentialReference, childAfter.CredentialReference);
        Assert.AreEqual("TeamMate", outsideAfter.GroupPath);
        Assert.AreEqual(outside.Revision, outsideAfter.Revision);
        CollectionAssert.AreEqual(
            new[] { "TeamMate" },
            (await _store.ListGroupsAsync()).ToArray());
    }

    [TestMethod]
    public async Task GroupOrder_PersistsPerParentAndRollsBackMissingGroups()
    {
        var host = await _store.SaveAsync(CreateHost() with { GroupPath = "Ops/A" });
        await _store.CreateGroupAsync("Ops/B");
        await _store.CreateGroupAsync("Lab");
        await _store.SetGroupOrderAsync(["Ops", "Lab"]);
        await _store.SetGroupOrderAsync(["ops/b", "Ops/A"]);
        await Assert.ThrowsAsync<HostValidationException>(() => _store.SetGroupOrderAsync(["Ops/A", "Ops/Missing"]));
        await Assert.ThrowsAsync<ArgumentException>(() => _store.SetGroupOrderAsync(["Lab", "Ops/A"]));
        await Assert.ThrowsAsync<ArgumentException>(() => _store.SetGroupOrderAsync(["Ops", "ops"]));
        using var reopened = new SqliteHostStore(_databasePath);
        await reopened.CreateGroupAsync("Archive");
        var groups = await reopened.ListGroupsAsync();
        CollectionAssert.AreEqual(new[] { "Ops", "Lab", "Archive" }, groups.Where(path => !path.Contains('/')).ToArray());
        CollectionAssert.AreEqual(new[] { "Ops/B", "Ops/A" }, groups.Where(path => path.Contains('/')).ToArray());
        Assert.AreEqual(host.Revision, (await reopened.GetAsync(host.Id))!.Revision);
    }

    [TestMethod]
    public async Task GroupPaths_UseOrdinalIgnoreCaseForNonAsciiDefinitionsAndSubtree()
    {
        var host = await _store.SaveAsync(CreateHost() with
        {
            GroupPath = "Команда/Регион/Производство"
        });

        await _store.CreateGroupAsync("команда/РЕГИОН");

        CollectionAssert.AreEqual(
            new[] { "Команда", "Команда/Регион", "Команда/Регион/Производство" },
            (await _store.ListGroupsAsync()).ToArray());

        await _store.DeleteGroupAsync("КОМАНДА/регион");

        Assert.AreEqual(string.Empty, (await _store.GetAsync(host.Id))?.GroupPath);
        CollectionAssert.AreEqual(
            new[] { "Команда" },
            (await _store.ListGroupsAsync()).ToArray());
    }

    [TestMethod]
    public async Task MoveHostsToGroup_StaleRevisionRollsBackWholeBatch()
    {
        var first = await _store.SaveAsync(CreateHost() with { GroupPath = "First" });
        var stale = await _store.SaveAsync(CreateHost() with { GroupPath = "Second" });
        var current = await _store.SaveAsync(stale with { Notes = "Changed" });
        await _store.CreateGroupAsync("Target/Child");

        var exception = await Assert.ThrowsAsync<HostRevisionConflictException>(() =>
            _store.MoveHostsToGroupAsync(
                [
                    new HostRevision(first.Id, first.Revision),
                    new HostRevision(stale.Id, stale.Revision)
                ],
                "Target/Child"));

        Assert.AreEqual(stale.Id, exception.HostId);
        Assert.AreEqual(stale.Revision, exception.ExpectedRevision);
        Assert.AreEqual(current.Revision, exception.CurrentRevision);

        var firstAfter = await _store.GetAsync(first.Id);
        Assert.IsNotNull(firstAfter);
        Assert.AreEqual("First", firstAfter.GroupPath);
        Assert.AreEqual(first.Revision, firstAfter.Revision);
        Assert.IsTrue((await _store.ListGroupsAsync()).Contains("Target/Child"));

        var moved = await _store.MoveHostsToGroupAsync(
            [
                new HostRevision(first.Id, first.Revision),
                new HostRevision(stale.Id, current.Revision)
            ],
            "Target/Child");
        Assert.AreEqual(2, moved.Count);
        Assert.IsTrue(moved.All(host => host.GroupPath == "Target/Child"));
        Assert.IsTrue((await _store.ListGroupsAsync()).Contains("Target/Child"));
    }

    [TestMethod]
    public async Task MoveHostsToGroup_MissingTargetFailsWithoutCreatingGroup()
    {
        var host = await _store.SaveAsync(CreateHost() with { GroupPath = "Source" });

        var exception = await Assert.ThrowsExactlyAsync<HostValidationException>(() =>
            _store.MoveHostsToGroupAsync(
                [new HostRevision(host.Id, host.Revision)],
                "Missing/Child"));

        var error = exception.Errors.Single();
        Assert.AreEqual("groupPath", error.Field);
        Assert.AreEqual("not-found", error.Code);
        var after = await _store.GetAsync(host.Id);
        Assert.IsNotNull(after);
        Assert.AreEqual(host.GroupPath, after.GroupPath);
        Assert.AreEqual(host.Revision, after.Revision);
        CollectionAssert.DoesNotContain(
            (await _store.ListGroupsAsync()).ToArray(),
            "Missing/Child");
    }

    [TestMethod]
    public async Task Read_MalformedOptionsJson_FailsExplicitly()
    {
        var created = await _store.SaveAsync(CreateHost());
        await WriteSshOptionsJsonAsync(created.Id, "{broken");

        await Assert.ThrowsAsync<JsonException>(() => _store.ListAsync());
    }

    [TestMethod]
    public async Task GetAndDelete_MissingHost_ReportNotFound()
    {
        var missingId = Guid.NewGuid();

        Assert.IsNull(await _store.GetAsync(missingId));
        await Assert.ThrowsAsync<HostNotFoundException>(() => _store.DeleteAsync(missingId, 1));
    }

    [TestMethod]
    public async Task Save_ReplacedSshReferences_AreQueuedForCleanup()
    {
        var host = CreateHost();
        var oldReference = HostSecretReferences.CreateSshLogin(host.Id, Guid.NewGuid());
        var newReference = HostSecretReferences.CreateSshLogin(host.Id, Guid.NewGuid());
        var created = await _store.SaveAsync(host with
        {
            CredentialReference = oldReference.Value
        });

        _ = await _store.SaveAsync(created with
        {
            CredentialReference = newReference.Value
        });

        CollectionAssert.AreEqual(
            new[] { oldReference.Value },
            (await ReadPendingSecretCleanupsAsync()).ToArray());
    }

    [TestMethod]
    public async Task Save_UnchangedSshReference_DoesNotQueueCleanup()
    {
        var host = CreateHost();
        var reference = HostSecretReferences.CreateSshLogin(host.Id, Guid.NewGuid());
        var created = await _store.SaveAsync(host with
        {
            CredentialReference = reference.Value
        });

        _ = await _store.SaveAsync(created with { Name = "Renamed" });

        Assert.AreEqual(0, (await ReadPendingSecretCleanupsAsync()).Count);
    }

    [TestMethod]
    public async Task Save_RevisionConflict_DoesNotQueueCleanup()
    {
        var host = CreateHost();
        var oldReference = HostSecretReferences.CreateSshLogin(host.Id, Guid.NewGuid());
        var newReference = HostSecretReferences.CreateSshLogin(host.Id, Guid.NewGuid());
        var created = await _store.SaveAsync(host with
        {
            CredentialReference = oldReference.Value
        });
        _ = await _store.SaveAsync(created with { Name = "Current edit" });

        await Assert.ThrowsAsync<HostRevisionConflictException>(
            () => _store.SaveAsync(created with
            {
                CredentialReference = newReference.Value,
                Name = "Stale edit"
            }));

        Assert.AreEqual(0, (await ReadPendingSecretCleanupsAsync()).Count);
    }

    [TestMethod]
    public async Task Save_DoesNotQueueForeignUnknownOrFileReferences()
    {
        var passwordHost = CreateHost();
        var foreignLogin = HostSecretReferences.CreateSshLogin(Guid.NewGuid(), Guid.NewGuid());
        var ownLogin = HostSecretReferences.CreateSshLogin(passwordHost.Id, Guid.NewGuid());
        var createdPasswordHost = await _store.SaveAsync(passwordHost with
        {
            CredentialReference = foreignLogin.Value
        });
        _ = await _store.SaveAsync(createdPasswordHost with
        {
            CredentialReference = ownLogin.Value
        });

        var unknownHost = CreateHost() with
        {
            Id = Guid.NewGuid(),
            Address = "unknown.example.com",
            CredentialReference =
                $"ssh/{Guid.NewGuid():N}/unknown/{Guid.NewGuid():N}"
        };
        var createdUnknownHost = await _store.SaveAsync(unknownHost);
        _ = await _store.SaveAsync(createdUnknownHost with
        {
            CredentialReference = HostSecretReferences
                .CreateSshLogin(createdUnknownHost.Id, Guid.NewGuid())
                .Value
        });

        var keyHost = CreateHost() with
        {
            Id = Guid.NewGuid(),
            Address = "key.example.com",
            CredentialReference = null,
            PrivateKeyReference = @"C:\keys\id_ed25519",
            SshOptions = new SshOptions
            {
                AuthenticationMethod = SshAuthenticationMethod.PrivateKey,
                PrivateKeyPassphraseReference = "ssh/not-a-reference"
            }
        };
        var createdKeyHost = await _store.SaveAsync(keyHost);
        _ = await _store.SaveAsync(createdKeyHost with
        {
            SshOptions = createdKeyHost.SshOptions with
            {
                PrivateKeyPassphraseReference =
                    HostSecretReferences.CreateSshPrivateKeyPassphrase(
                        createdKeyHost.Id,
                        Guid.NewGuid()).Value
            }
        });

        Assert.AreEqual(0, (await ReadPendingSecretCleanupsAsync()).Count);
    }

    [TestMethod]
    public async Task Cleanup_NoPendingReferences_DoesNotCallSecretStore()
    {
        var secretStore = new RecordingSecretStore();

        var result = await _store.CleanupPendingSecretsAsync(secretStore);

        Assert.IsFalse(result.HasFailures);
        Assert.AreEqual(0, secretStore.Deleted.Count);
    }

    [TestMethod]
    public async Task Delete_QueuesOnlyCanonicalSshReferences()
    {
        var loginHost = CreateHost();
        var loginReference = HostSecretReferences.CreateSshLogin(loginHost.Id, Guid.NewGuid());
        var createdLoginHost = await _store.SaveAsync(loginHost with
        {
            CredentialReference = loginReference.Value
        });

        var keyHost = CreateHost() with
        {
            Id = Guid.NewGuid(),
            Address = "key.example.com",
            CredentialReference = null,
            PrivateKeyReference = @"C:\keys\id_ed25519",
            SshOptions = new SshOptions
            {
                AuthenticationMethod = SshAuthenticationMethod.PrivateKey,
                PrivateKeyPassphraseReference =
                    HostSecretReferences.CreateSshPrivateKeyPassphrase(
                        Guid.NewGuid(),
                        Guid.NewGuid()).Value
            }
        };
        var passphraseReference = HostSecretReferences.CreateSshPrivateKeyPassphrase(
            keyHost.Id,
            Guid.NewGuid());
        keyHost = keyHost with
        {
            SshOptions = keyHost.SshOptions with
            {
                PrivateKeyPassphraseReference = passphraseReference.Value
            }
        };
        var createdKeyHost = await _store.SaveAsync(keyHost);

        await _store.DeleteAsync(createdLoginHost.Id, createdLoginHost.Revision);
        await _store.DeleteAsync(createdKeyHost.Id, createdKeyHost.Revision);

        var pending = await ReadPendingSecretCleanupsAsync();
        CollectionAssert.Contains(pending, loginReference.Value);
        CollectionAssert.Contains(pending, passphraseReference.Value);
        Assert.IsFalse(pending.Contains(@"C:\keys\id_ed25519", StringComparer.Ordinal));
    }

    [TestMethod]
    public async Task Cleanup_DeletesUnreferencedSshReferenceAndCompletesQueue()
    {
        var host = CreateHost();
        var oldReference = HostSecretReferences.CreateSshLogin(host.Id, Guid.NewGuid());
        var newReference = HostSecretReferences.CreateSshLogin(host.Id, Guid.NewGuid());
        var created = await _store.SaveAsync(host with
        {
            CredentialReference = oldReference.Value
        });
        _ = await _store.SaveAsync(created with
        {
            CredentialReference = newReference.Value
        });
        var secretStore = new RecordingSecretStore();

        var result = await _store.CleanupPendingSecretsAsync(secretStore);

        Assert.IsFalse(result.HasFailures);
        CollectionAssert.AreEqual(
            new[] { oldReference.Value },
            secretStore.Deleted.Select(reference => reference.Value).ToArray());
        Assert.AreEqual(0, (await ReadPendingSecretCleanupsAsync()).Count);
    }

    [TestMethod]
    public async Task Cleanup_SharedReference_RemainsAndIsNotDeleted()
    {
        var firstHost = CreateHost();
        var oldReference = HostSecretReferences.CreateSshLogin(firstHost.Id, Guid.NewGuid());
        var newReference = HostSecretReferences.CreateSshLogin(firstHost.Id, Guid.NewGuid());
        var createdFirstHost = await _store.SaveAsync(firstHost with
        {
            CredentialReference = oldReference.Value
        });
        _ = await _store.SaveAsync(CreateHost() with
        {
            Id = Guid.NewGuid(),
            Address = "shared.example.com",
            CredentialReference = oldReference.Value
        });
        _ = await _store.SaveAsync(createdFirstHost with
        {
            CredentialReference = newReference.Value
        });
        var secretStore = new RecordingSecretStore();

        var result = await _store.CleanupPendingSecretsAsync(secretStore);

        Assert.IsFalse(result.HasFailures);
        Assert.AreEqual(0, secretStore.Deleted.Count);
        Assert.AreEqual(0, (await ReadPendingSecretCleanupsAsync()).Count);
    }

    [TestMethod]
    public async Task Save_ReplacedRdpGatewayReference_IsQueuedForCleanup()
    {
        var host = CreateRdpHost();
        var oldReference = HostSecretReferences.CreateRdpGateway(host.Id, Guid.NewGuid());
        var newReference = HostSecretReferences.CreateRdpGateway(host.Id, Guid.NewGuid());
        var created = await _store.SaveAsync(host with
        {
            RdpOptions = host.RdpOptions with
            {
                GatewayCredentialReference = oldReference.Value
            }
        });

        _ = await _store.SaveAsync(created with
        {
            RdpOptions = created.RdpOptions with
            {
                GatewayCredentialReference = newReference.Value
            }
        });

        CollectionAssert.AreEqual(
            new[] { oldReference.Value },
            (await ReadPendingSecretCleanupsAsync()).ToArray());
    }

    [TestMethod]
    public async Task Save_SwitchingRdpToDirectOrSsh_QueuesGatewayReference()
    {
        var directHost = CreateRdpHost();
        var directReference = HostSecretReferences.CreateRdpGateway(directHost.Id, Guid.NewGuid());
        var directCreated = await _store.SaveAsync(directHost with
        {
            RdpOptions = directHost.RdpOptions with
            {
                GatewayCredentialReference = directReference.Value
            }
        });
        _ = await _store.SaveAsync(directCreated with
        {
            RdpOptions = directCreated.RdpOptions with
            {
                GatewayMode = RdpGatewayMode.Direct
            }
        });

        var sshHost = CreateRdpHost();
        var sshReference = HostSecretReferences.CreateRdpGateway(sshHost.Id, Guid.NewGuid());
        var sshCreated = await _store.SaveAsync(sshHost with
        {
            RdpOptions = sshHost.RdpOptions with
            {
                GatewayCredentialReference = sshReference.Value
            }
        });
        _ = await _store.SaveAsync(sshCreated with
        {
            Protocol = ConnectionProtocol.Ssh,
            Port = 22
        });

        CollectionAssert.AreEquivalent(
            new[] { directReference.Value, sshReference.Value },
            (await ReadPendingSecretCleanupsAsync()).ToArray());
    }

    [TestMethod]
    public async Task Delete_RdpHost_QueuesLoginAndGatewayReferences()
    {
        var host = CreateRdpHost();
        var loginReference = HostSecretReferences.CreateRdpLogin(host.Id, Guid.NewGuid());
        var gatewayReference = HostSecretReferences.CreateRdpGateway(host.Id, Guid.NewGuid());
        var created = await _store.SaveAsync(host with
        {
            CredentialStrategy = CredentialStrategy.StoredReference,
            CredentialReference = loginReference.Value,
            RdpOptions = host.RdpOptions with
            {
                GatewayCredentialReference = gatewayReference.Value
            }
        });

        await _store.DeleteAsync(created.Id, created.Revision);

        CollectionAssert.AreEquivalent(
            new[] { loginReference.Value, gatewayReference.Value },
            (await ReadPendingSecretCleanupsAsync()).ToArray());
    }

    [TestMethod]
    public async Task Cleanup_DeletesUnreferencedRdpGatewayReferenceAndCompletesQueue()
    {
        var host = CreateRdpHost();
        var oldReference = HostSecretReferences.CreateRdpGateway(host.Id, Guid.NewGuid());
        var newReference = HostSecretReferences.CreateRdpGateway(host.Id, Guid.NewGuid());
        var created = await _store.SaveAsync(host with
        {
            RdpOptions = host.RdpOptions with
            {
                GatewayCredentialReference = oldReference.Value
            }
        });
        _ = await _store.SaveAsync(created with
        {
            RdpOptions = created.RdpOptions with
            {
                GatewayCredentialReference = newReference.Value
            }
        });
        var secretStore = new RecordingSecretStore();

        var result = await _store.CleanupPendingSecretsAsync(secretStore);

        Assert.IsFalse(result.HasFailures);
        CollectionAssert.AreEqual(
            new[] { oldReference.Value },
            secretStore.Deleted.Select(reference => reference.Value).ToArray());
        Assert.AreEqual(0, (await ReadPendingSecretCleanupsAsync()).Count);
    }

    [TestMethod]
    public async Task Cleanup_SharedRdpGatewayReference_RemainsAndIsNotDeleted()
    {
        var firstHost = CreateRdpHost();
        var oldReference = HostSecretReferences.CreateRdpGateway(firstHost.Id, Guid.NewGuid());
        var newReference = HostSecretReferences.CreateRdpGateway(firstHost.Id, Guid.NewGuid());
        var createdFirstHost = await _store.SaveAsync(firstHost with
        {
            RdpOptions = firstHost.RdpOptions with
            {
                GatewayCredentialReference = oldReference.Value
            }
        });
        var sharedHost = CreateRdpHost() with
        {
            Address = "shared.example.com",
            RdpOptions = firstHost.RdpOptions with
            {
                GatewayCredentialReference = oldReference.Value
            }
        };
        _ = await _store.SaveAsync(sharedHost);
        _ = await _store.SaveAsync(createdFirstHost with
        {
            RdpOptions = createdFirstHost.RdpOptions with
            {
                GatewayCredentialReference = newReference.Value
            }
        });
        var secretStore = new RecordingSecretStore();

        var result = await _store.CleanupPendingSecretsAsync(secretStore);

        Assert.IsFalse(result.HasFailures);
        Assert.AreEqual(0, secretStore.Deleted.Count);
        Assert.AreEqual(0, (await ReadPendingSecretCleanupsAsync()).Count);
    }

    [TestMethod]
    public async Task Save_DoesNotQueueNonCanonicalOrForeignRdpGatewayReferences()
    {
        var rawHost = CreateRdpHost();
        var rawCreated = await _store.SaveAsync(rawHost with
        {
            RdpOptions = rawHost.RdpOptions with
            {
                GatewayCredentialReference = "gateway-login"
            }
        });
        _ = await _store.SaveAsync(rawCreated with
        {
            RdpOptions = rawCreated.RdpOptions with
            {
                GatewayCredentialReference = null
            }
        });

        var foreignHost = CreateRdpHost();
        var foreignReference = HostSecretReferences.CreateRdpGateway(
            Guid.NewGuid(),
            Guid.NewGuid());
        var foreignCreated = await _store.SaveAsync(foreignHost with
        {
            RdpOptions = foreignHost.RdpOptions with
            {
                GatewayCredentialReference = foreignReference.Value
            }
        });
        _ = await _store.SaveAsync(foreignCreated with
        {
            RdpOptions = foreignCreated.RdpOptions with
            {
                GatewayCredentialReference = null
            }
        });

        Assert.AreEqual(0, (await ReadPendingSecretCleanupsAsync()).Count);
    }

    [TestMethod]
    public async Task Cleanup_DeleteFailure_RetainsQueueForRecovery()
    {
        var host = CreateHost();
        var oldReference = HostSecretReferences.CreateSshLogin(host.Id, Guid.NewGuid());
        var newReference = HostSecretReferences.CreateSshLogin(host.Id, Guid.NewGuid());
        var created = await _store.SaveAsync(host with
        {
            CredentialReference = oldReference.Value
        });
        _ = await _store.SaveAsync(created with
        {
            CredentialReference = newReference.Value
        });
        var secretStore = new RecordingSecretStore
        {
            DeleteFailure = SecretStoreError.Delete
        };

        var failed = await _store.CleanupPendingSecretsAsync(secretStore);

        Assert.IsTrue(failed.HasFailures);
        Assert.AreEqual(1, failed.PendingCount);
        Assert.AreEqual(SecretStoreError.Delete, failed.Failures.Single().Error);
        CollectionAssert.AreEqual(
            new[] { oldReference.Value },
            (await ReadPendingSecretCleanupsAsync()).ToArray());

        secretStore.DeleteFailure = null;
        var recovered = await _store.CleanupPendingSecretsAsync(secretStore);

        Assert.IsFalse(recovered.HasFailures);
        CollectionAssert.AreEqual(
            new[] { oldReference.Value },
            secretStore.Deleted.Select(reference => reference.Value).ToArray());
        Assert.AreEqual(0, (await ReadPendingSecretCleanupsAsync()).Count);
    }

    [TestMethod]
    public async Task SaveWithSecrets_SshReservesBothReferencesBeforeWritingAndRestoresRouteOnReopen()
    {
        var host = CreateHost();
        var login = HostSecretReferences.CreateSshLogin(host.Id, Guid.NewGuid());
        var proxy = HostSecretReferences.CreateSshProxy(host.Id, Guid.NewGuid());
        var route = new SshProxyOptions(SshProxyKind.Socks5, "proxy.example.test", 1080, "proxy-user");
        var tunnel = new SshTunnel(SshTunnelKind.Local, "127.0.0.1", 15432, "db.example.test", 5432, true, "Database");
        var candidate = host with
        {
            CredentialReference = login.Value,
            SshOptions = host.SshOptions with
            {
                JumpHostId = Guid.NewGuid(),
                Proxy = route,
                ProxyCredentialReference = proxy.Value,
                Tunnels = [tunnel]
            }
        };
        var writes = new List<SecretReference>();
        await _store.SaveWithSecretsAsync(candidate,
            async (reference, _) =>
            {
                Assert.AreEqual(login, reference);
                CollectionAssert.AreEquivalent(new[] { login.Value, proxy.Value }, await ReadPendingSecretCleanupsAsync());
                writes.Add(reference);
            },
            (reference, _) =>
            {
                Assert.AreEqual(proxy, reference);
                writes.Add(reference);
                return ValueTask.CompletedTask;
            });

        CollectionAssert.AreEquivalent(new[] { login, proxy }, writes);
        Assert.IsEmpty(await ReadPendingSecretCleanupsAsync());
        _store.Dispose();
        using var reopened = new SqliteHostStore(_databasePath);
        var loaded = await reopened.GetAsync(host.Id);
        Assert.IsNotNull(loaded);
        Assert.AreEqual(login.Value, loaded.CredentialReference);
        Assert.AreEqual(candidate.SshOptions.JumpHostId, loaded.SshOptions.JumpHostId);
        Assert.AreEqual(route, loaded.SshOptions.Proxy);
        Assert.AreEqual(proxy.Value, loaded.SshOptions.ProxyCredentialReference);
        Assert.AreEqual(tunnel, loaded.SshOptions.Tunnels.Single());

        var direct = await reopened.SaveAsync(loaded with { SshOptions = loaded.SshOptions with { Proxy = null } });
        Assert.IsNull(direct.SshOptions.ProxyCredentialReference);
        Assert.AreEqual(login.Value, direct.CredentialReference);
        var secrets = new RecordingSecretStore();
        Assert.IsFalse((await reopened.CleanupPendingSecretsAsync(secrets)).HasFailures);
        CollectionAssert.AreEqual(new[] { proxy }, secrets.Deleted);
    }

    [TestMethod]
    public async Task LegacyTunnelsAllowOptionalAndRepeatedNamesWithoutChangingTheListener()
    {
        var host = await _store.SaveAsync(CreateHost());
        await WriteSshOptionsJsonAsync(host.Id, """
            {"tunnels":[{"kind":"dynamic","bindAddress":"127.0.0.1","bindPort":1080,"autoStart":true}]}
            """);

        var loaded = (await _store.GetAsync(host.Id))!;
        var original = loaded.SshOptions.Tunnels.Single();
        Assert.AreEqual(string.Empty, original.Name);
        Assert.IsTrue(original.AutoStart);
        var labeled = original with { Name = "  数据服务  " };
        Assert.IsTrue(labeled.UsesSameListener(original));
        await _store.SaveAsync(loaded with
        {
            SshOptions = loaded.SshOptions with
            {
                Tunnels = [labeled, labeled with { BindPort = 1081 }, original with { BindPort = 1082, Name = "   " }]
            }
        });
        var updated = (await _store.GetAsync(host.Id))!;
        CollectionAssert.AreEqual(new[] { "数据服务", "数据服务", string.Empty },
            updated.SshOptions.Tunnels.Select(rule => rule.Name).ToArray());
    }

    [TestMethod]
    public async Task SaveWithSecrets_ProxyOnlySupportsPromptedLoginAndProtectsActiveReference()
    {
        var host = CreateHost();
        var proxy = HostSecretReferences.CreateSshProxy(host.Id, Guid.NewGuid());
        var candidate = host with
        {
            CredentialStrategy = CredentialStrategy.AskEveryTime,
            CredentialReference = null,
            SshOptions = host.SshOptions with
            {
                Proxy = new SshProxyOptions(SshProxyKind.HttpConnect, "proxy.example.test", 8080, "proxy-user"),
                ProxyCredentialReference = proxy.Value
            }
        };
        var secrets = new RecordingSecretStore();
        using var secret = SecretMaterial.FromString(Guid.NewGuid().ToString("N"));
        var saved = await _store.SaveWithSecretsAsync(candidate, null,
            (reference, token) => secrets.SaveAsync(reference, secret, token));

        var loaded = await _store.GetAsync(saved.Id);
        Assert.IsNotNull(loaded);
        Assert.AreEqual(CredentialStrategy.AskEveryTime, loaded.CredentialStrategy);
        Assert.IsNull(loaded.CredentialReference);
        Assert.AreEqual(proxy.Value, loaded.SshOptions.ProxyCredentialReference);
        var error = await Assert.ThrowsExactlyAsync<HostValidationException>(() =>
            _store.SaveWithSecretsAsync(loaded, null, (reference, token) => secrets.SaveAsync(reference, secret, token)));
        Assert.AreEqual("active-reference", error.Errors.Single().Code);
        CollectionAssert.AreEqual(new[] { proxy }, secrets.Saved);
        Assert.IsEmpty(await ReadPendingSecretCleanupsAsync());

        await _store.DeleteAsync(saved.Id, saved.Revision);
        Assert.IsFalse((await _store.CleanupPendingSecretsAsync(secrets)).HasFailures);
        CollectionAssert.AreEqual(new[] { proxy }, secrets.Deleted);
    }

    [TestMethod]
    public async Task SaveWithSecrets_SecondWriteFailsRestoresOldReferencesAndCleansBothCandidatesAfterRestart()
    {
        var host = CreateHost();
        var saved = await _store.SaveAsync(host with
        {
            CredentialReference = HostSecretReferences.CreateSshLogin(host.Id, Guid.NewGuid()).Value,
            SshOptions = host.SshOptions with
            {
                Proxy = new SshProxyOptions(SshProxyKind.Socks5, "proxy.example.test", 1080, "proxy-user"),
                ProxyCredentialReference = HostSecretReferences.CreateSshProxy(host.Id, Guid.NewGuid()).Value
            }
        });
        var login = HostSecretReferences.CreateSshLogin(host.Id, Guid.NewGuid());
        var proxy = HostSecretReferences.CreateSshProxy(host.Id, Guid.NewGuid());
        var candidate = saved with
        {
            CredentialReference = login.Value,
            SshOptions = saved.SshOptions with { ProxyCredentialReference = proxy.Value }
        };
        var secrets = new RecordingSecretStore();
        using var secret = SecretMaterial.FromString(Guid.NewGuid().ToString("N"));
        await Assert.ThrowsExactlyAsync<SecretStoreException>(() => _store.SaveWithSecretsAsync(candidate,
            (reference, token) => secrets.SaveAsync(reference, secret, token),
            async (reference, token) =>
            {
                await secrets.SaveAsync(reference, secret, token);
                throw new SecretStoreException(SecretStoreError.Write, "Proxy write failed.");
            }));
        CollectionAssert.AreEqual(new[] { login, proxy }, secrets.Saved);
        _store.Dispose();
        using var reopened = new SqliteHostStore(_databasePath);
        var loaded = await reopened.GetAsync(host.Id);
        Assert.IsNotNull(loaded);
        Assert.AreEqual(saved.Revision, loaded.Revision);
        Assert.AreEqual(saved.CredentialReference, loaded.CredentialReference);
        Assert.AreEqual(saved.SshOptions.ProxyCredentialReference, loaded.SshOptions.ProxyCredentialReference);
        CollectionAssert.AreEquivalent(new[] { login.Value, proxy.Value }, await ReadPendingSecretCleanupsAsync());
        Assert.IsFalse((await reopened.CleanupPendingSecretsAsync(secrets)).HasFailures);
        CollectionAssert.AreEquivalent(new[] { login, proxy }, secrets.Deleted);
        Assert.IsEmpty(await ReadPendingSecretCleanupsAsync());
    }

    [TestMethod]
    public async Task SaveWithLoginSecret_CreateSsh_ReservesBeforeWriteAndCommitsReference()
    {
        var host = CreateHost();
        var reference = HostSecretReferences.CreateSshLogin(host.Id, Guid.NewGuid());
        var secretStore = new RecordingSecretStore
        {
            BeforeSave = async (savedReference, _) =>
            {
                CollectionAssert.Contains(
                    await ReadPendingSecretCleanupsAsync(),
                    savedReference.Value);
            }
        };
        using var secret = SecretMaterial.FromString("test-value");

        var saved = await _store.SaveWithLoginSecretAsync(
            host with { CredentialReference = reference.Value },
            (savedReference, token) =>
                secretStore.SaveAsync(savedReference, secret, token));

        Assert.AreEqual(reference.Value, saved.CredentialReference);
        CollectionAssert.AreEqual(new[] { reference }, secretStore.Saved.ToArray());
        Assert.AreEqual(0, (await ReadPendingSecretCleanupsAsync()).Count);
        var loaded = await _store.GetAsync(saved.Id);
        Assert.IsNotNull(loaded);
        Assert.AreEqual(saved.Id, loaded.Id);
        Assert.AreEqual(saved.Name, loaded.Name);
        Assert.AreEqual(saved.Address, loaded.Address);
        Assert.AreEqual(saved.Port, loaded.Port);
        Assert.AreEqual(saved.Username, loaded.Username);
        Assert.AreEqual(saved.Protocol, loaded.Protocol);
        Assert.AreEqual(saved.Revision, loaded.Revision);
        Assert.AreEqual(saved.CredentialStrategy, loaded.CredentialStrategy);
        Assert.AreEqual(saved.CredentialReference, loaded.CredentialReference);
        CollectionAssert.AreEqual(saved.Tags.ToArray(), loaded.Tags.ToArray());
    }

    [TestMethod]
    public async Task SaveWithLoginSecret_CreateRdp_DeletesReferenceAfterDelete()
    {
        var host = CreateHost() with
        {
            Port = 3389,
            Protocol = ConnectionProtocol.Rdp
        };
        var reference = HostSecretReferences.CreateRdpLogin(host.Id, Guid.NewGuid());
        var secretStore = new RecordingSecretStore();
        using var secret = SecretMaterial.FromString("test-value");

        var saved = await _store.SaveWithLoginSecretAsync(
            host with { CredentialReference = reference.Value },
            (savedReference, token) =>
                secretStore.SaveAsync(savedReference, secret, token));
        await _store.DeleteAsync(saved.Id, saved.Revision);
        var cleanup = await _store.CleanupPendingSecretsAsync(secretStore);

        Assert.IsFalse(cleanup.HasFailures);
        CollectionAssert.AreEqual(new[] { reference }, secretStore.Deleted.ToArray());
    }

    [TestMethod]
    public async Task SaveWithLoginSecret_ActiveReference_RejectsWithoutWriting()
    {
        var host = CreateHost();
        var reference = HostSecretReferences.CreateSshLogin(host.Id, Guid.NewGuid());
        var created = await _store.SaveAsync(host with
        {
            CredentialReference = reference.Value
        });
        var secretStore = new RecordingSecretStore();
        using var secret = SecretMaterial.FromString("test-value");

        var exception = await Assert.ThrowsExactlyAsync<HostValidationException>(
            () => _store.SaveWithLoginSecretAsync(
                created with { Name = "Changed" },
                (savedReference, token) =>
                    secretStore.SaveAsync(savedReference, secret, token)));

        Assert.AreEqual("active-reference", exception.Errors.Single().Code);
        Assert.AreEqual(0, secretStore.Saved.Count);
        Assert.AreEqual(0, (await ReadPendingSecretCleanupsAsync()).Count);
    }

    [TestMethod]
    public async Task SaveWithLoginSecret_ReferenceReferencedByAnotherRow_RejectsWithoutWriting()
    {
        var targetId = Guid.NewGuid();
        var reference = HostSecretReferences.CreateSshLogin(targetId, Guid.NewGuid());
        _ = await _store.SaveAsync(CreateHost() with
        {
            Address = "legacy.example.com",
            CredentialReference = reference.Value
        });
        var secretStore = new RecordingSecretStore();
        using var secret = SecretMaterial.FromString("test-value");

        var exception = await Assert.ThrowsExactlyAsync<HostValidationException>(
            () => _store.SaveWithLoginSecretAsync(
                CreateHost() with
                {
                    Id = targetId,
                    Address = "target.example.com",
                    CredentialReference = reference.Value
                },
                (savedReference, token) =>
                    secretStore.SaveAsync(savedReference, secret, token)));

        Assert.AreEqual("active-reference", exception.Errors.Single().Code);
        Assert.AreEqual(0, secretStore.Saved.Count);
        Assert.AreEqual(0, (await ReadPendingSecretCleanupsAsync()).Count);
    }

    [TestMethod]
    public async Task SaveWithLoginSecret_ExistingPendingCandidate_FailsWithoutWriting()
    {
        _ = await _store.ListAsync();
        var host = CreateHost();
        var reference = HostSecretReferences.CreateSshLogin(host.Id, Guid.NewGuid());
        await InsertPendingCleanupAsync(reference.Value);
        var secretStore = new RecordingSecretStore();
        using var secret = SecretMaterial.FromString("test-value");

        await Assert.ThrowsExactlyAsync<HostSecretReservationLostException>(
            () => _store.SaveWithLoginSecretAsync(
                host with { CredentialReference = reference.Value },
                (savedReference, token) =>
                    secretStore.SaveAsync(savedReference, secret, token)));

        Assert.AreEqual(0, secretStore.Saved.Count);
        CollectionAssert.AreEqual(
            new[] { reference.Value },
            (await ReadPendingSecretCleanupsAsync()).ToArray());
    }

    [TestMethod]
    public async Task SaveWithLoginSecret_RevisionConflict_DoesNotWriteAndRetainsCandidate()
    {
        var host = CreateHost();
        var oldReference = HostSecretReferences.CreateSshLogin(host.Id, Guid.NewGuid());
        var newReference = HostSecretReferences.CreateSshLogin(host.Id, Guid.NewGuid());
        var created = await _store.SaveAsync(host with
        {
            CredentialReference = oldReference.Value
        });
        _ = await _store.SaveAsync(created with { Name = "Current" });
        var secretStore = new RecordingSecretStore();
        using var secret = SecretMaterial.FromString("test-value");

        await Assert.ThrowsExactlyAsync<HostRevisionConflictException>(
            () => _store.SaveWithLoginSecretAsync(
                created with
                {
                    Name = "Stale",
                    CredentialReference = newReference.Value
                },
                (savedReference, token) =>
                    secretStore.SaveAsync(savedReference, secret, token)));

        Assert.AreEqual(0, secretStore.Saved.Count);
        CollectionAssert.AreEqual(
            new[] { newReference.Value },
            (await ReadPendingSecretCleanupsAsync()).ToArray());
        Assert.AreEqual(oldReference.Value, (await _store.GetAsync(host.Id))!.CredentialReference);

        _ = await _store.CleanupPendingSecretsAsync(secretStore);
        Assert.AreEqual(0, (await ReadPendingSecretCleanupsAsync()).Count);
    }

    [TestMethod]
    public async Task SaveWithLoginSecret_WriteFailure_RetainsCandidateForRecovery()
    {
        var host = CreateHost();
        var oldReference = HostSecretReferences.CreateSshLogin(host.Id, Guid.NewGuid());
        var newReference = HostSecretReferences.CreateSshLogin(host.Id, Guid.NewGuid());
        var created = await _store.SaveAsync(host with
        {
            CredentialReference = oldReference.Value
        });
        var secretStore = new RecordingSecretStore
        {
            SaveFailure = new SecretStoreException(SecretStoreError.Write, "backend failure")
        };
        using var secret = SecretMaterial.FromString("test-value");

        await Assert.ThrowsExactlyAsync<SecretStoreException>(
            () => _store.SaveWithLoginSecretAsync(
                created with { CredentialReference = newReference.Value },
                (savedReference, token) =>
                    secretStore.SaveAsync(savedReference, secret, token)));

        Assert.AreEqual(oldReference.Value, (await _store.GetAsync(host.Id))!.CredentialReference);
        CollectionAssert.AreEqual(
            new[] { newReference.Value },
            (await ReadPendingSecretCleanupsAsync()).ToArray());

        secretStore.SaveFailure = null;
        var cleanup = await _store.CleanupPendingSecretsAsync(secretStore);
        Assert.IsFalse(cleanup.HasFailures);
        CollectionAssert.AreEqual(new[] { newReference }, secretStore.Deleted.ToArray());
        Assert.AreEqual(0, (await ReadPendingSecretCleanupsAsync()).Count);
    }

    [TestMethod]
    public async Task SaveWithLoginSecret_CallbackIgnoresCancellation_StillRollsBack()
    {
        var host = CreateHost();
        var oldReference = HostSecretReferences.CreateSshLogin(host.Id, Guid.NewGuid());
        var newReference = HostSecretReferences.CreateSshLogin(host.Id, Guid.NewGuid());
        var created = await _store.SaveAsync(host with
        {
            CredentialReference = oldReference.Value
        });
        var secretStore = new RecordingSecretStore();
        using var secret = SecretMaterial.FromString("test-value");
        using var cancellation = new CancellationTokenSource();

        await Assert.ThrowsExactlyAsync<OperationCanceledException>(
            () => _store.SaveWithLoginSecretAsync(
                created with { CredentialReference = newReference.Value },
                (savedReference, token) =>
                {
                    cancellation.Cancel();
                    return secretStore.SaveAsync(savedReference, secret, CancellationToken.None);
                },
                cancellation.Token));

        Assert.AreEqual(oldReference.Value, (await _store.GetAsync(host.Id))!.CredentialReference);
        CollectionAssert.AreEqual(
            new[] { newReference.Value },
            (await ReadPendingSecretCleanupsAsync()).ToArray());
    }

    [TestMethod]
    public async Task Cleanup_TwoStores_SerializePendingReference()
    {
        _ = await _store.ListAsync();
        using var secondStore = new SqliteHostStore(_databasePath);
        _ = await secondStore.ListAsync();
        var reference = HostSecretReferences.CreateSshLogin(Guid.NewGuid(), Guid.NewGuid());
        await InsertPendingCleanupAsync(reference.Value);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secretStore = new RecordingSecretStore
        {
            BeforeDelete = async (_, _) =>
            {
                entered.TrySetResult();
                await release.Task;
            }
        };

        var first = _store.CleanupPendingSecretsAsync(secretStore);
        Task? second = null;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            second = Task.Run(async () =>
            {
                secondStarted.TrySetResult();
                await secondStore.CleanupPendingSecretsAsync(secretStore);
            });
            await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var completed = await Task.WhenAny(second, Task.Delay(TimeSpan.FromMilliseconds(250)));
            Assert.AreNotSame(second, completed);
            Assert.IsFalse(second.IsCompleted);

            release.TrySetResult();
            await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            release.TrySetResult();
            await first.WaitAsync(TimeSpan.FromSeconds(5));
            if (second is not null)
            {
                await second.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }

        CollectionAssert.AreEqual(new[] { reference }, secretStore.Deleted.ToArray());
        Assert.AreEqual(0, (await ReadPendingSecretCleanupsAsync()).Count);
    }

    [TestMethod]
    public async Task Dispose_ReleasesInitializationLockAndRejectsFurtherUse()
    {
        _store.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => _store.ListAsync());
    }

    private async Task WriteSshOptionsJsonAsync(Guid id, string options)
    {
        await using var connection = new SqliteConnection($"Data Source={_databasePath}");
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE HostProfiles SET SshOptions = $options WHERE Id = $id;";
        command.Parameters.AddWithValue("$options", options);
        command.Parameters.AddWithValue("$id", id.ToString("D"));
        await command.ExecuteNonQueryAsync();
    }

    private async Task InsertPendingCleanupAsync(string reference)
    {
        await using var connection = new SqliteConnection($"Data Source={_databasePath}");
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO PendingSecretCleanups (Reference, CreatedUtc)
            VALUES ($reference, $createdUtc);
            """;
        command.Parameters.AddWithValue("$reference", reference);
        command.Parameters.AddWithValue("$createdUtc", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync();
    }

    private async Task<int> ReadSchemaVersionAsync()
    {
        await using var connection = new SqliteConnection($"Data Source={_databasePath};Mode=ReadOnly");
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Version FROM SchemaMetadata WHERE Component = 'hosts';";
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private async Task<bool> TableExistsAsync(string tableName)
    {
        await using var connection = new SqliteConnection($"Data Source={_databasePath};Mode=ReadOnly");
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*)
            FROM sqlite_master
            WHERE type = 'table' AND name = $name;
            """;
        command.Parameters.AddWithValue("$name", tableName);
        return Convert.ToInt32(await command.ExecuteScalarAsync()) == 1;
    }

    private async Task<List<string>> ReadPendingSecretCleanupsAsync()
    {
        await using var connection = new SqliteConnection($"Data Source={_databasePath};Mode=ReadOnly");
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Reference
            FROM PendingSecretCleanups
            ORDER BY Reference;
            """;
        var references = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            references.Add(reader.GetString(0));
        }

        return references;
    }

    private static HostProfile CreateHost()
    {
        return new HostProfile
        {
            Id = Guid.NewGuid(),
            Name = "Production",
            Address = "prod.example.com",
            Port = 22,
            Username = "operator",
            Protocol = ConnectionProtocol.Ssh,
            GroupPath = "Prod/DB",
            Tags = ["database", "critical"],
            Notes = "Primary database",
            IsPinned = false,
            Revision = 0,
            CredentialStrategy = CredentialStrategy.StoredReference,
            CredentialReference = Guid.NewGuid().ToString("N"),
            PrivateKeyReference = "stale-key",
            SshOptions = new SshOptions
            {
                AuthenticationMethod = SshAuthenticationMethod.Password,
                OpenSftpOnConnected = true,
                SftpStartupPath = "/srv/application",
                DefaultEntry = SshDefaultEntry.Terminal
            }
        };
    }

    private static HostProfile CreateRdpHost()
    {
        return CreateHost() with
        {
            Protocol = ConnectionProtocol.Rdp,
            Port = 3389,
            CredentialStrategy = CredentialStrategy.AskEveryTime,
            CredentialReference = null,
            PrivateKeyReference = null,
            SshOptions = new SshOptions(),
            RdpOptions = new RdpOptions
            {
                GatewayMode = RdpGatewayMode.Required,
                GatewayHost = "gw.example.com",
                GatewayPort = 443,
                GatewayUsername = "GatewayAdmin"
            }
        };
    }

    private async Task CreateVersion1DatabaseAsync(Guid hostId)
    {
        Directory.CreateDirectory(_testDirectory);
        await using var connection = new SqliteConnection($"Data Source={_databasePath}");
        await connection.OpenAsync();

        using var schemaCommand = connection.CreateCommand();
        schemaCommand.CommandText = """
            CREATE TABLE SchemaMetadata (
                Component TEXT NOT NULL PRIMARY KEY,
                Version INTEGER NOT NULL
            );
            INSERT INTO SchemaMetadata (Component, Version) VALUES ('hosts', 1);

            CREATE TABLE HostProfiles (
                Id TEXT NOT NULL PRIMARY KEY,
                Name TEXT NOT NULL,
                Address TEXT NOT NULL,
                Port INTEGER NOT NULL CHECK (Port BETWEEN 1 AND 65535),
                Username TEXT NOT NULL,
                Protocol INTEGER NOT NULL CHECK (Protocol IN (1, 2)),
                GroupPath TEXT NOT NULL,
                Tags TEXT NOT NULL,
                Notes TEXT NOT NULL,
                IsPinned INTEGER NOT NULL CHECK (IsPinned IN (0, 1)),
                LastConnectedUtc TEXT NULL,
                Revision INTEGER NOT NULL CHECK (Revision >= 1),
                CredentialReference TEXT NULL,
                PrivateKeyReference TEXT NULL
            );
            """;
        await schemaCommand.ExecuteNonQueryAsync();

        using var insertCommand = connection.CreateCommand();
        insertCommand.CommandText = """
            INSERT INTO HostProfiles (
                Id, Name, Address, Port, Username, Protocol, GroupPath, Tags,
                Notes, IsPinned, LastConnectedUtc, Revision,
                CredentialReference, PrivateKeyReference)
            VALUES (
                $id, 'Legacy', 'legacy.example.com', 22, 'operator', 1, 'Legacy', '["legacy"]',
                '', 0, NULL, 1, 'legacy-ref', 'legacy-key');
            """;
        insertCommand.Parameters.AddWithValue("$id", hostId.ToString("D"));
        await insertCommand.ExecuteNonQueryAsync();
    }

    private async Task CreateVersion2DatabaseAsync(Guid hostId)
    {
        Directory.CreateDirectory(_testDirectory);
        await using var connection = new SqliteConnection($"Data Source={_databasePath}");
        await connection.OpenAsync();

        using var schemaCommand = connection.CreateCommand();
        schemaCommand.CommandText = """
            CREATE TABLE SchemaMetadata (
                Component TEXT NOT NULL PRIMARY KEY,
                Version INTEGER NOT NULL
            );
            INSERT INTO SchemaMetadata (Component, Version) VALUES ('hosts', 2);

            CREATE TABLE HostProfiles (
                Id TEXT NOT NULL PRIMARY KEY,
                Name TEXT NOT NULL,
                Address TEXT NOT NULL,
                Port INTEGER NOT NULL CHECK (Port BETWEEN 1 AND 65535),
                Username TEXT NOT NULL,
                Protocol INTEGER NOT NULL CHECK (Protocol IN (1, 2)),
                GroupPath TEXT NOT NULL,
                Tags TEXT NOT NULL,
                Notes TEXT NOT NULL,
                IsPinned INTEGER NOT NULL CHECK (IsPinned IN (0, 1)),
                LastConnectedUtc TEXT NULL,
                Revision INTEGER NOT NULL CHECK (Revision >= 1),
                CredentialReference TEXT NULL,
                PrivateKeyReference TEXT NULL,
                CredentialStrategy INTEGER NOT NULL DEFAULT 1
                    CHECK (CredentialStrategy IN (1, 2)),
                SshOptions TEXT NOT NULL DEFAULT '{}',
                RdpOptions TEXT NOT NULL DEFAULT '{}'
            );
            """;
        await schemaCommand.ExecuteNonQueryAsync();

        using var insertCommand = connection.CreateCommand();
        insertCommand.CommandText = """
            INSERT INTO HostProfiles (
                Id, Name, Address, Port, Username, Protocol, GroupPath, Tags,
                Notes, IsPinned, LastConnectedUtc, Revision, CredentialReference,
                PrivateKeyReference, CredentialStrategy, SshOptions, RdpOptions)
            VALUES (
                $id, 'Version two', 'v2.example.com', 22, 'operator', 1, 'Legacy', '[]',
                '', 0, NULL, 1, NULL, NULL, 1, '{}', '{}');
            """;
        insertCommand.Parameters.AddWithValue("$id", hostId.ToString("D"));
        await insertCommand.ExecuteNonQueryAsync();
    }

    private async Task CreateVersion3DatabaseAsync(Guid hostId)
    {
        await CreateVersion2DatabaseAsync(hostId);
        await using var connection = new SqliteConnection($"Data Source={_databasePath}");
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE SchemaMetadata SET Version = 3 WHERE Component = 'hosts';
            CREATE TABLE PendingSecretCleanups (
                Reference TEXT NOT NULL PRIMARY KEY,
                CreatedUtc TEXT NOT NULL
            );
            """;
        await command.ExecuteNonQueryAsync();
    }

    private async Task CreateVersion5DatabaseAsync(Guid hostId)
    {
        await CreateVersion3DatabaseAsync(hostId);
        await using var connection = new SqliteConnection($"Data Source={_databasePath}");
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE HostProfiles
            SET Name = 'Version five'
            WHERE Id = $hostId;

            UPDATE SchemaMetadata SET Version = 5 WHERE Component = 'hosts';

            CREATE TABLE ImportSourceBindings (
                Format INTEGER NOT NULL,
                RecordId TEXT NOT NULL,
                HostId TEXT NOT NULL,
                PRIMARY KEY (Format, RecordId),
                FOREIGN KEY (HostId) REFERENCES HostProfiles(Id) ON DELETE CASCADE
            );

            CREATE INDEX IX_ImportSourceBindings_HostId
            ON ImportSourceBindings (HostId);

            CREATE TABLE EventLog (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                OccurredUtcTicks INTEGER NOT NULL,
                Protocol INTEGER NOT NULL CHECK (Protocol IN (1, 2, 3)),
                Category INTEGER NOT NULL CHECK (Category IN (1, 2, 3, 4, 5, 6)),
                Stage INTEGER NOT NULL CHECK (Stage IN (1, 2, 3, 4, 5)),
                FailureReason INTEGER NULL
                    CHECK (FailureReason IS NULL OR FailureReason BETWEEN 1 AND 10),
                HostId TEXT NULL,
                SessionId TEXT NULL,
                TaskId TEXT NULL
            );

            INSERT INTO EventLog (
                OccurredUtcTicks, Protocol, Category, Stage, FailureReason,
                HostId, SessionId, TaskId)
            VALUES (
                $occurredUtcTicks, 1, 1, 1, NULL,
                $hostId, NULL, NULL);
            """;
        command.Parameters.AddWithValue("$hostId", hostId.ToString("D"));
        command.Parameters.AddWithValue(
            "$occurredUtcTicks",
            new DateTimeOffset(2026, 6, 7, 8, 9, 10, TimeSpan.Zero).UtcTicks);
        await command.ExecuteNonQueryAsync();
    }

    private async Task CreateVersion12DatabaseAsync(
        Guid hostId,
        Guid conversationId,
        Guid sessionId,
        long eventId,
        Guid actionId,
        Guid paneId)
    {
        using (var seedStore = new SqliteHostStore(_databasePath))
        {
            _ = await seedStore.ListAsync();
        }

        await using var connection = new SqliteConnection($"Data Source={_databasePath}");
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA foreign_keys = OFF;
            UPDATE SchemaMetadata SET Version = 12 WHERE Component = 'hosts';

            DROP TABLE EventLog;
            CREATE TABLE EventLog (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                OccurredUtcTicks INTEGER NOT NULL,
                Protocol INTEGER NOT NULL CHECK (Protocol IN (1, 2, 3)),
                Category INTEGER NOT NULL CHECK (Category IN (1, 2, 3, 4, 5, 6)),
                Stage INTEGER NOT NULL CHECK (Stage IN (1, 2, 3, 4, 5)),
                FailureReason INTEGER NULL
                    CHECK (FailureReason IS NULL OR FailureReason BETWEEN 1 AND 10),
                HostId TEXT NULL,
                SessionId TEXT NULL,
                TaskId TEXT NULL
            );
            CREATE INDEX IX_EventLog_OccurredUtc_Protocol
            ON EventLog (OccurredUtcTicks DESC, Protocol, Id DESC);
            CREATE INDEX IX_EventLog_HostId_OccurredUtc
            ON EventLog (HostId, OccurredUtcTicks DESC, Id DESC);
            INSERT INTO EventLog (
                Id, OccurredUtcTicks, Protocol, Category, Stage, FailureReason,
                HostId, SessionId, TaskId)
            VALUES (
                $eventId, $eventTicks, 1, 1, 1, NULL,
                $hostId, NULL, NULL);

            DROP TABLE AiHistory;
            CREATE TABLE AiHistory (
                ConversationId TEXT NOT NULL PRIMARY KEY,
                SessionId TEXT NULL,
                HostId TEXT NULL,
                Protocol INTEGER NULL CHECK (Protocol IS NULL OR Protocol IN (1, 2)),
                Title TEXT NOT NULL,
                LastActivityUtcTicks INTEGER NOT NULL,
                IsDeleted INTEGER NOT NULL DEFAULT 0 CHECK (IsDeleted IN (0, 1))
            );
            CREATE INDEX IX_AiHistory_Active_LastActivity
            ON AiHistory (LastActivityUtcTicks DESC, ConversationId ASC)
            WHERE IsDeleted = 0;
            CREATE INDEX IX_AiHistory_Session_LastActivity
            ON AiHistory (SessionId, LastActivityUtcTicks DESC, ConversationId ASC)
            WHERE IsDeleted = 0;
            INSERT INTO AiHistory (
                ConversationId, SessionId, HostId, Protocol, Title,
                LastActivityUtcTicks, IsDeleted)
            VALUES (
                $conversationId, $sessionId, $hostId, 2, 'Legacy AI',
                $historyTicks, 0);
            INSERT INTO AiHistoryMessages (
                ConversationId, Sequence, Role, Content)
            VALUES ($conversationId, 0, 0, 'legacy prompt');
            INSERT INTO AiHistorySshActions (
                ConversationId, Sequence, Id, MessageSequence, Kind, ToolTarget,
                TargetIdentity, Label, Input, SessionId, HostId, Generation,
                PaneId, Host, Account, WorkingDirectory, Name, Command,
                TimeoutSeconds, Purpose, Impact, CreatedAtUtcTicks, Status,
                Summary, Output, CanUseResult)
            VALUES (
                $conversationId, 0, $actionId, 0, 0, 'ssh',
                'legacy-target', 'Legacy action', '{}', $sessionId, $hostId, 1,
                $paneId, 'legacy.example.com', 'operator', '/srv', NULL, NULL,
                NULL, NULL, 'read-only', $historyTicks, 0,
                'Legacy summary', NULL, 1);
            INSERT INTO AiHistorySshPermissions (
                ConversationId, PermissionHash)
            VALUES ($conversationId, 'permission-hash');
            """;
        command.Parameters.AddWithValue("$eventId", eventId);
        command.Parameters.AddWithValue(
            "$eventTicks",
            new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero).UtcTicks);
        command.Parameters.AddWithValue(
            "$historyTicks",
            new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero).UtcTicks);
        command.Parameters.AddWithValue("$hostId", hostId.ToString("D"));
        command.Parameters.AddWithValue("$sessionId", sessionId.ToString("D"));
        command.Parameters.AddWithValue("$conversationId", conversationId.ToString("D"));
        command.Parameters.AddWithValue("$actionId", actionId.ToString("D"));
        command.Parameters.AddWithValue("$paneId", paneId.ToString("D"));
        await command.ExecuteNonQueryAsync();
    }

    private sealed class RecordingSecretStore : ISecretStore
    {
        public List<SecretReference> Saved { get; } = [];

        public List<SecretReference> Deleted { get; } = [];

        public Func<SecretReference, CancellationToken, ValueTask>? BeforeSave { get; set; }

        public Func<SecretReference, CancellationToken, ValueTask>? BeforeDelete { get; set; }

        public SecretStoreException? SaveFailure { get; set; }

        public SecretStoreError? DeleteFailure { get; set; }

        public ValueTask<SecretMaterial?> ResolveAsync(
            SecretReference reference,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult<SecretMaterial?>(null);
        }

        public ValueTask<bool> ExistsAsync(
            SecretReference reference,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(false);
        }

        public async ValueTask SaveAsync(
            SecretReference reference,
            SecretMaterial value,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (BeforeSave is not null)
            {
                await BeforeSave(reference, cancellationToken);
            }

            Saved.Add(reference);
            if (SaveFailure is not null)
            {
                throw SaveFailure;
            }
        }

        public async ValueTask DeleteAsync(
            SecretReference reference,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (BeforeDelete is not null)
            {
                await BeforeDelete(reference, cancellationToken);
            }

            if (DeleteFailure is { } error)
            {
                throw new SecretStoreException(error, "Cleanup failed.");
            }

            Deleted.Add(reference);
        }
    }
}
