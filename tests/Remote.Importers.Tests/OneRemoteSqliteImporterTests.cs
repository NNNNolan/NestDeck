using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Remote.Core.Hosts;
using Remote.Core.Importing;

namespace Remote.Importers.Tests;

[TestClass]
public sealed class OneRemoteSqliteImporterTests
{
    [TestMethod]
    public async Task ImportsKnownRowsWithoutReturningSecretsAndLeavesSourceUntouched()
    {
        const string sshId = "00000000000000000000000001";
        const string rdpId = "00000000000000000000000002";
        const string sftpId = "00000000000000000000000003";
        const string markersId = "00000000000000000000000004";
        const string conflictId = "00000000000000000000000005";
        const string badJsonId = "00000000000000000000000006";
        const string unsupportedId = "00000000000000000000000007";
        const string invalidId = "bad\nid";

        var sshSecret = $"ssh-{Guid.NewGuid():N}";
        var gatewaySecret = $"gateway-{Guid.NewGuid():N}";
        var privateKeySecret = $"C:/synthetic/{Guid.NewGuid():N}.pem";
        var inheritedSecret = $"inherited-{Guid.NewGuid():N}";
        var alternateSecret = $"alternate-{Guid.NewGuid():N}";
        var commandSecret = $"command-{Guid.NewGuid():N}";
        var credentialsSecret = $"credentials-{Guid.NewGuid():N}";

        using var workspace = new TestWorkspace();
        var path = Path.Combine(workspace.DirectoryPath, "1remote.db");
        SyntheticDatabase.Create(path, connection =>
        {
            SyntheticDatabase.AddConfig(connection, "EncryptionTest", "false");
            SyntheticDatabase.AddCredential(connection, credentialsSecret);
            SyntheticDatabase.AddServer(
                connection,
                sshId,
                "SSH",
                "Putty.SSH.V1",
                """
                {
                  "Protocol": "SSH",
                  "ClassVersion": "Putty.SSH.V1",
                  "DisplayName": "Synthetic SSH",
                  "Address": "ssh.example.test",
                  "Port": "2222",
                  "UserName": "alice",
                  "Password": "__SSH_SECRET__",
                  "CommandBeforeConnected": "__COMMAND_SECRET__",
                  "TreeNodes": ["Lab", "Unix"],
                  "Tags": ["prod"],
                  "Note": "safe note"
                }
                """.Replace("__SSH_SECRET__", sshSecret, StringComparison.Ordinal)
                   .Replace("__COMMAND_SECRET__", commandSecret, StringComparison.Ordinal));
            SyntheticDatabase.AddServer(
                connection,
                rdpId,
                "RDP",
                "RDP.V1",
                """
                {
                  "Protocol": "RDP",
                  "ClassVersion": "RDP.V1",
                  "DisplayName": "Synthetic RDP",
                  "Address": "rdp.example.test",
                  "Port": "3389",
                  "UserName": "alice",
                  "GatewayMode": 1,
                  "GatewayHostName": "gateway.example.test",
                  "GatewayUserName": "gateway-user",
                  "GatewayPort": 443,
                  "GatewayPassword": "__GATEWAY_SECRET__"
                }
                """.Replace("__GATEWAY_SECRET__", gatewaySecret, StringComparison.Ordinal));
            SyntheticDatabase.AddServer(
                connection,
                sftpId,
                "SFTP",
                "SFTP.V1",
                """
                {
                  "Protocol": "SFTP",
                  "ClassVersion": "SFTP.V1",
                  "DisplayName": "Synthetic SFTP",
                  "Address": "sftp.example.test",
                  "Port": "22",
                  "UserName": "deploy",
                  "UsePrivateKeyForConnect": false,
                  "PrivateKey": "__PRIVATE_KEY__",
                  "StartupPath": "/srv/app"
                }
                """.Replace("__PRIVATE_KEY__", privateKeySecret, StringComparison.Ordinal));
            SyntheticDatabase.AddServer(
                connection,
                markersId,
                "SSH",
                "Putty.SSH.V1",
                """
                {
                  "Protocol": "SSH",
                  "ClassVersion": "Putty.SSH.V1",
                  "DisplayName": "Credential markers",
                  "Address": "markers.example.test",
                  "Port": "22",
                  "UserName": "bob",
                  "InheritedCredentialName": "__INHERITED_SECRET__",
                  "AlternateCredentials": [
                    { "Name": "__ALTERNATE_SECRET__", "UserName": "backup" }
                  ]
                }
                """.Replace("__INHERITED_SECRET__", inheritedSecret, StringComparison.Ordinal)
                   .Replace("__ALTERNATE_SECRET__", alternateSecret, StringComparison.Ordinal));
            SyntheticDatabase.AddServer(
                connection,
                conflictId,
                "SSH",
                "Putty.SSH.V1",
                """
                {
                  "Protocol": "RDP",
                  "ClassVersion": "RDP.V1",
                  "DisplayName": "Metadata conflict",
                  "Address": "conflict.example.test"
                }
                """);
            SyntheticDatabase.AddServer(
                connection,
                badJsonId,
                "SSH",
                "Putty.SSH.V1",
                "{not-json");
            SyntheticDatabase.AddServer(
                connection,
                unsupportedId,
                "FTP",
                "FTP.V1",
                """
                {
                  "Protocol": "FTP",
                  "ClassVersion": "FTP.V1",
                  "DisplayName": "Unsupported",
                  "Address": "ftp.example.test"
                }
                """);
            SyntheticDatabase.AddServer(
                connection,
                invalidId,
                "SSH",
                "Putty.SSH.V1",
                """
                {
                  "Protocol": "SSH",
                  "ClassVersion": "Putty.SSH.V1",
                  "DisplayName": "Invalid id",
                  "Address": "invalid-id.example.test"
                }
                """);
        });

        var bytesBefore = File.ReadAllBytes(path);
        var writeTimeBefore = File.GetLastWriteTimeUtc(path);

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.OneRemoteSqlite);

        Assert.AreEqual(ImportFormat.OneRemoteSqlite, result.Format);
        Assert.IsTrue(result.IsComplete);
        Assert.AreEqual(8, result.Candidates.Count);
        Assert.IsTrue(result.Candidates.All(candidate =>
            candidate.SourceFormat == ImportFormat.OneRemoteSqlite));

        var ssh = CandidateWithId(result, sshId);
        Assert.AreEqual(ImportCandidateState.NeedsConfiguration, ssh.State);
        Assert.IsTrue(ssh.CanSubmit);
        Assert.AreEqual("ssh.example.test", ssh.Host.Address);
        Assert.AreEqual(2222, ssh.Host.Port);
        Assert.AreEqual("Lab/Unix", ssh.Host.GroupPath);
        CollectionAssert.Contains(ssh.PendingFields.ToArray(), "credential");
        CollectionAssert.Contains(ssh.IgnoredFields.ToArray(), "CommandBeforeConnected");
        Assert.AreEqual(
            ImportCredentialPresence.Password | ImportCredentialPresence.Encrypted,
            ssh.Credentials);
        Assert.IsNull(ssh.Host.PrivateKeyReference);
        Assert.IsNull(ssh.Host.CredentialReference);

        var rdp = CandidateWithId(result, rdpId);
        Assert.AreEqual(ImportCandidateState.NeedsConfiguration, rdp.State);
        Assert.IsTrue(rdp.CanSubmit);
        Assert.AreEqual(ConnectionProtocol.Rdp, rdp.Host.Protocol);
        Assert.AreEqual(RdpGatewayMode.Required, rdp.Host.RdpOptions.GatewayMode);
        Assert.AreEqual("gateway.example.test", rdp.Host.RdpOptions.GatewayHost);
        Assert.AreEqual(443, rdp.Host.RdpOptions.GatewayPort);
        Assert.IsNull(rdp.Host.RdpOptions.GatewayCredentialReference);
        CollectionAssert.Contains(rdp.PendingFields.ToArray(), "gatewayCredential");
        Assert.AreEqual(
            ImportCredentialPresence.GatewayPassword | ImportCredentialPresence.Encrypted,
            rdp.Credentials);

        var sftp = CandidateWithId(result, sftpId);
        Assert.AreEqual(ImportCandidateState.Blocked, sftp.State);
        Assert.IsFalse(sftp.CanSubmit);
        Assert.IsNull(sftp.Host.PrivateKeyReference);
        Assert.IsTrue(sftp.Diagnostics.Any(item => item.Code == "unsupported-type"));

        var markers = CandidateWithId(result, markersId);
        Assert.AreEqual(ImportCandidateState.NeedsConfiguration, markers.State);
        Assert.IsFalse(markers.CanSubmit);
        CollectionAssert.Contains(markers.PendingFields.ToArray(), "inheritedCredential");
        CollectionAssert.Contains(markers.PendingFields.ToArray(), "alternateCredentials");
        Assert.IsTrue(markers.Diagnostics.Any(item =>
            item.Code == "inherited-credential-unresolved"));
        Assert.IsTrue(markers.Diagnostics.Any(item =>
            item.Code == "alternate-credentials-unresolved"));
        Assert.AreEqual(ImportCredentialPresence.Encrypted, markers.Credentials);

        foreach (var (id, code) in new[]
                 {
                     (conflictId, "one-remote-metadata-conflict"),
                     (badJsonId, "one-remote-json-invalid"),
                     (unsupportedId, "unsupported-type")
                 })
        {
            var blocked = CandidateWithId(result, id);
            Assert.AreEqual(ImportCandidateState.Blocked, blocked.State);
            Assert.IsFalse(blocked.CanSubmit);
            Assert.IsTrue(blocked.Diagnostics.Any(item => item.Code == code));
        }

        var invalid = result.Candidates.Single(candidate =>
            candidate.StableSourceKey is null &&
            candidate.Diagnostics.Any(item => item.Code == "one-remote-id-invalid"));
        Assert.AreEqual(ImportCandidateState.Blocked, invalid.State);
        Assert.IsFalse(invalid.CanSubmit);
        Assert.IsFalse(invalid.Location.ToString().Contains('\n'));

        var serialized = JsonSerializer.Serialize(result);
        foreach (var secret in new[]
                 {
                     sshSecret,
                     gatewaySecret,
                     privateKeySecret,
                     inheritedSecret,
                     alternateSecret,
                     commandSecret,
                     credentialsSecret
                 })
        {
            Assert.IsFalse(
                serialized.Contains(secret, StringComparison.Ordinal),
                "Imported data exposed a synthetic secret.");
        }

        CollectionAssert.AreEqual(bytesBefore, File.ReadAllBytes(path));
        Assert.AreEqual(writeTimeBefore, File.GetLastWriteTimeUtc(path));
        Assert.IsFalse(File.Exists(path + "-wal"));
        Assert.IsFalse(File.Exists(path + "-shm"));
        Assert.IsFalse(File.Exists(path + "-journal"));
    }

    [TestMethod]
    public async Task InvalidJsonAndMetadataTypesBlockOnlyTheirOwnRows()
    {
        const string nullJsonId = "null-json";
        const string arrayJsonId = "array-json";
        const string nullProtocolId = "null-protocol";
        const string numericProtocolId = "numeric-protocol";
        const string nullVersionId = "null-version";
        const string unsupportedId = "unsupported";
        var unsupportedProtocol = $"protocol-{Guid.NewGuid():N}";
        var unsupportedVersion = $"version-{Guid.NewGuid():N}";

        using var workspace = new TestWorkspace();
        var path = Path.Combine(workspace.DirectoryPath, "loose.db");
        SyntheticDatabase.CreateLoose(path, connection =>
        {
            SyntheticDatabase.AddServerValues(
                connection,
                nullJsonId,
                "SSH",
                "Putty.SSH.V1",
                null);
            SyntheticDatabase.AddServerValues(
                connection,
                arrayJsonId,
                "SSH",
                "Putty.SSH.V1",
                "[]");
            SyntheticDatabase.AddServerValues(
                connection,
                42,
                "SSH",
                "Putty.SSH.V1",
                "{}");
            SyntheticDatabase.AddServerValues(
                connection,
                null,
                "SSH",
                "Putty.SSH.V1",
                "{}");
            SyntheticDatabase.AddServerValues(
                connection,
                nullProtocolId,
                null,
                "Putty.SSH.V1",
                "{}");
            SyntheticDatabase.AddServerValues(
                connection,
                numericProtocolId,
                1,
                "Putty.SSH.V1",
                "{}");
            SyntheticDatabase.AddServerValues(
                connection,
                nullVersionId,
                "SSH",
                null,
                "{}");
            SyntheticDatabase.AddServerValues(
                connection,
                unsupportedId,
                unsupportedProtocol,
                unsupportedVersion,
                "{}");
        });

        var result = await TestWorkspace.ImportAsync(
            path,
            ImportFormat.OneRemoteSqlite);

        Assert.AreEqual(8, result.Candidates.Count);
        Assert.IsTrue(result.Candidates.All(candidate =>
            candidate.State == ImportCandidateState.Blocked));
        Assert.AreEqual(
            2,
            result.Candidates.Count(candidate =>
                candidate.StableSourceKey is null &&
                candidate.Diagnostics.Any(item =>
                    item.Code == "one-remote-id-invalid")));
        Assert.AreEqual(
            2,
            result.Candidates.Count(candidate =>
                candidate.StableSourceKey?.RecordId == nullJsonId ||
                candidate.StableSourceKey?.RecordId == arrayJsonId));
        Assert.IsTrue(CandidateWithId(result, nullJsonId)
            .Diagnostics.Any(item => item.Code == "one-remote-json-invalid"));
        Assert.IsTrue(CandidateWithId(result, arrayJsonId)
            .Diagnostics.Any(item => item.Code == "one-remote-json-invalid"));
        Assert.AreEqual(
            3,
            result.Candidates.Count(candidate =>
                candidate.Diagnostics.Any(item =>
                    item.Code == "one-remote-metadata-invalid")));
        Assert.IsTrue(CandidateWithId(result, nullProtocolId)
            .Diagnostics.Any(item => item.Code == "one-remote-metadata-invalid"));
        Assert.IsTrue(CandidateWithId(result, numericProtocolId)
            .Diagnostics.Any(item => item.Code == "one-remote-metadata-invalid"));
        Assert.IsTrue(CandidateWithId(result, nullVersionId)
            .Diagnostics.Any(item => item.Code == "one-remote-metadata-invalid"));
        Assert.IsTrue(CandidateWithId(result, unsupportedId)
            .Diagnostics.Any(item => item.Code == "unsupported-type"));

        var serialized = JsonSerializer.Serialize(result);
        Assert.IsFalse(serialized.Contains(unsupportedProtocol, StringComparison.Ordinal));
        Assert.IsFalse(serialized.Contains(unsupportedVersion, StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task LimitPlusOneMarksIncompleteWhenNextRowIsInvalid()
    {
        using var workspace = new TestWorkspace();
        var path = Path.Combine(workspace.DirectoryPath, "limit.db");
        SyntheticDatabase.Create(path, connection =>
        {
            SyntheticDatabase.AddServer(
                connection,
                "00000000000000000000000051",
                "SSH",
                "Putty.SSH.V1",
                """
                {
                  "Protocol": "SSH",
                  "ClassVersion": "Putty.SSH.V1",
                  "DisplayName": "First",
                  "Address": "first.example.test",
                  "Port": "22",
                  "UserName": "alice"
                }
                """);
            SyntheticDatabase.AddServer(
                connection,
                "00000000000000000000000052",
                "SSH",
                "Putty.SSH.V1",
                """
                {
                  "Protocol": "SSH",
                  "ClassVersion": "Putty.SSH.V1",
                  "DisplayName": "Second",
                  "Address": "second.example.test",
                  "Port": "22",
                  "UserName": "alice"
                }
                """);
            SyntheticDatabase.AddServer(
                connection,
                "00000000000000000000000053",
                "SSH",
                "Putty.SSH.V1",
                "{bad-json");
        });

        var result = await new ImportEngine().ImportAsync(
            new ImportRequest(
                [path],
                ImportFormat.OneRemoteSqlite,
                new ImportLimits(MaxEntries: 2)));

        Assert.AreEqual(2, result.Candidates.Count);
        Assert.IsFalse(result.IsComplete);
        Assert.IsTrue(result.Diagnostics.Any(item => item.Code == "entry-limit"));
    }

    [TestMethod]
    public async Task AutoRoutesDatabaseWithoutReadingItAsText()
    {
        const string autoId = "00000000000000000000000011";

        using var workspace = new TestWorkspace();
        var databasePath = Path.Combine(workspace.DirectoryPath, "1remote.db");
        CreateMinimalDatabase(databasePath, autoId);

        var automatic = await TestWorkspace.ImportAsync(databasePath, ImportFormat.Auto);

        Assert.AreEqual(ImportFormat.OneRemoteSqlite, automatic.Format);
        var automaticCandidate = automatic.Candidates.Single();
        Assert.AreEqual(ImportFormat.OneRemoteSqlite, automaticCandidate.SourceFormat);
        Assert.AreEqual(
            new ImportSourceKey(ImportFormat.OneRemoteSqlite, autoId),
            automaticCandidate.StableSourceKey);
    }

    [TestMethod]
    public async Task ExistingWalAndSharedMemoryAreRejectedWithoutChangingAnyFile()
    {
        using var workspace = new TestWorkspace();
        var path = Path.Combine(workspace.DirectoryPath, "locked.db");
        CreateMinimalDatabase(path, "00000000000000000000000021");
        var walPath = path + "-wal";
        var shmPath = path + "-shm";
        File.WriteAllBytes(walPath, Encoding.ASCII.GetBytes("synthetic-wal"));
        File.WriteAllBytes(shmPath, Encoding.ASCII.GetBytes("synthetic-shm"));

        var databaseBefore = File.ReadAllBytes(path);
        var walBefore = File.ReadAllBytes(walPath);
        var shmBefore = File.ReadAllBytes(shmPath);
        var databaseWriteBefore = File.GetLastWriteTimeUtc(path);
        var walWriteBefore = File.GetLastWriteTimeUtc(walPath);
        var shmWriteBefore = File.GetLastWriteTimeUtc(shmPath);

        var exception = await Assert.ThrowsAsync<ImportFormatException>(
            () => TestWorkspace.ImportAsync(path, ImportFormat.OneRemoteSqlite));

        Assert.AreEqual("one-remote-database-sidecar", exception.Code);
        CollectionAssert.AreEqual(databaseBefore, File.ReadAllBytes(path));
        CollectionAssert.AreEqual(walBefore, File.ReadAllBytes(walPath));
        CollectionAssert.AreEqual(shmBefore, File.ReadAllBytes(shmPath));
        Assert.AreEqual(databaseWriteBefore, File.GetLastWriteTimeUtc(path));
        Assert.AreEqual(walWriteBefore, File.GetLastWriteTimeUtc(walPath));
        Assert.AreEqual(shmWriteBefore, File.GetLastWriteTimeUtc(shmPath));
    }

    [TestMethod]
    public async Task WalHeaderNonSqliteLegacyAndUnknownSchemasAreRejectedReadOnly()
    {
        using var workspace = new TestWorkspace();

        var walPath = Path.Combine(workspace.DirectoryPath, "wal.db");
        var walBytes = new byte[512];
        Encoding.ASCII.GetBytes("SQLite format 3\0").CopyTo(walBytes, 0);
        walBytes[18] = 2;
        walBytes[19] = 2;
        File.WriteAllBytes(walPath, walBytes);
        var walHash = Hash(walPath);
        var walException = await Assert.ThrowsAsync<ImportFormatException>(
            () => TestWorkspace.ImportAsync(walPath, ImportFormat.OneRemoteSqlite));
        Assert.AreEqual("one-remote-database-sidecar", walException.Code);
        Assert.AreEqual(walHash, Hash(walPath));
        Assert.IsFalse(File.Exists(walPath + "-shm"));

        var plainPath = Path.Combine(workspace.DirectoryPath, "plain.db");
        File.WriteAllBytes(plainPath, new byte[512]);
        var plainHash = Hash(plainPath);
        var plainException = await Assert.ThrowsAsync<ImportFormatException>(
            () => TestWorkspace.ImportAsync(plainPath, ImportFormat.OneRemoteSqlite));
        Assert.AreEqual("one-remote-database-not-plain", plainException.Code);
        Assert.AreEqual(plainHash, Hash(plainPath));

        var legacyPath = Path.Combine(workspace.DirectoryPath, "legacy.db");
        SyntheticDatabase.CreateRaw(
            legacyPath,
            """
            CREATE TABLE Config (
                Key TEXT NOT NULL PRIMARY KEY,
                Value TEXT NOT NULL
            );
            CREATE TABLE Server (
                Id TEXT NOT NULL PRIMARY KEY,
                Json TEXT NOT NULL
            );
            """);
        var legacyException = await Assert.ThrowsAsync<ImportFormatException>(
            () => TestWorkspace.ImportAsync(legacyPath, ImportFormat.OneRemoteSqlite));
        Assert.AreEqual("one-remote-database-legacy-schema", legacyException.Code);

        var unknownPath = Path.Combine(workspace.DirectoryPath, "unknown.db");
        SyntheticDatabase.CreateRaw(
            unknownPath,
            """
            CREATE TABLE Configs (
                Key TEXT NOT NULL PRIMARY KEY,
                Value TEXT NOT NULL
            );
            CREATE TABLE Servers (
                Id TEXT NOT NULL PRIMARY KEY,
                Protocol TEXT NOT NULL,
                ClassVersion TEXT NOT NULL,
                Json TEXT NOT NULL,
                Extra TEXT
            );
            """);
        var unknownException = await Assert.ThrowsAsync<ImportFormatException>(
            () => TestWorkspace.ImportAsync(unknownPath, ImportFormat.OneRemoteSqlite));
        Assert.AreEqual("one-remote-database-schema", unknownException.Code);
    }

    [TestMethod]
    public async Task ExclusivelyLockedDatabaseIsReportedWithoutChangingIt()
    {
        using var workspace = new TestWorkspace();
        var path = Path.Combine(workspace.DirectoryPath, "in-use.db");
        CreateMinimalDatabase(path, "00000000000000000000000031");
        var hashBefore = Hash(path);
        var writeBefore = File.GetLastWriteTimeUtc(path);

        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var exception = await Assert.ThrowsAsync<ImportFormatException>(
                () => TestWorkspace.ImportAsync(path, ImportFormat.OneRemoteSqlite));

            Assert.AreEqual("one-remote-database-locked", exception.Code);
        }

        Assert.AreEqual(hashBefore, Hash(path));
        Assert.AreEqual(writeBefore, File.GetLastWriteTimeUtc(path));
    }

    [TestMethod]
    public async Task ViewWithExpectedServerNameIsRejectedReadOnly()
    {
        using var workspace = new TestWorkspace();
        var path = Path.Combine(workspace.DirectoryPath, "view.db");
        SyntheticDatabase.CreateRaw(
            path,
            """
            CREATE TABLE Configs (
                Key TEXT NOT NULL PRIMARY KEY,
                Value TEXT NOT NULL
            );
            CREATE VIEW Servers AS
            SELECT
                '00000000000000000000000071' AS Id,
                'SSH' AS Protocol,
                'Putty.SSH.V1' AS ClassVersion,
                '{}' AS Json;
            """);
        var hashBefore = Hash(path);
        var writeBefore = File.GetLastWriteTimeUtc(path);

        var exception = await Assert.ThrowsAsync<ImportFormatException>(
            () => TestWorkspace.ImportAsync(path, ImportFormat.OneRemoteSqlite));

        Assert.AreEqual("one-remote-database-schema", exception.Code);
        Assert.AreEqual(hashBefore, Hash(path));
        Assert.AreEqual(writeBefore, File.GetLastWriteTimeUtc(path));
        Assert.IsFalse(File.Exists(path + "-wal"));
        Assert.IsFalse(File.Exists(path + "-shm"));
        Assert.IsFalse(File.Exists(path + "-journal"));
    }

    [TestMethod]
    public async Task MalformedBooleanFieldsBlockRowsWithoutExposingValues()
    {
        const string sshId = "00000000000000000000000081";
        const string rdpId = "00000000000000000000000082";
        const string authSentinel = "auth-mode-sentinel";
        const string sftpSentinel = "sftp-mode-sentinel";
        const string clipboardSentinel = "clipboard-mode-sentinel";

        using var workspace = new TestWorkspace();
        var path = Path.Combine(workspace.DirectoryPath, "malformed-bools.db");
        SyntheticDatabase.Create(path, connection =>
        {
            SyntheticDatabase.AddServer(
                connection,
                sshId,
                "SSH",
                "Putty.SSH.V1",
                """
                {
                  "Protocol": "SSH",
                  "ClassVersion": "Putty.SSH.V1",
                  "DisplayName": "Malformed authentication",
                  "Address": "auth.example.test",
                  "Port": "22",
                  "UserName": "alice",
                  "UsePrivateKeyForConnect": "auth-mode-sentinel",
                  "AskPasswordWhenConnect": 7,
                  "OpenSftpOnConnected": "sftp-mode-sentinel"
                }
                """);
            SyntheticDatabase.AddServer(
                connection,
                rdpId,
                "RDP",
                "RDP.V1",
                """
                {
                  "Protocol": "RDP",
                  "ClassVersion": "RDP.V1",
                  "DisplayName": "Malformed clipboard mode",
                  "Address": "clipboard.example.test",
                  "Port": "3389",
                  "UserName": "alice",
                  "EnableClipboard": ["clipboard-mode-sentinel"]
                }
                """);
        });

        var result = await TestWorkspace.ImportAsync(
            path,
            ImportFormat.OneRemoteSqlite);

        var ssh = CandidateWithId(result, sshId);
        Assert.AreEqual(ImportCandidateState.Blocked, ssh.State);
        Assert.IsFalse(ssh.CanSubmit);
        Assert.IsTrue(ssh.Diagnostics.Any(item => item.Code == "use-private-key-invalid"));
        Assert.IsTrue(ssh.Diagnostics.Any(item => item.Code == "ask-password-invalid"));
        Assert.IsTrue(ssh.Diagnostics.Any(item => item.Code == "open-sftp-invalid"));

        var rdp = CandidateWithId(result, rdpId);
        Assert.AreEqual(ImportCandidateState.Blocked, rdp.State);
        Assert.IsFalse(rdp.CanSubmit);
        Assert.IsTrue(rdp.Diagnostics.Any(item => item.Code == "clipboard-invalid"));

        var serialized = JsonSerializer.Serialize(result);
        Assert.IsFalse(serialized.Contains(authSentinel, StringComparison.Ordinal));
        Assert.IsFalse(serialized.Contains(sftpSentinel, StringComparison.Ordinal));
        Assert.IsFalse(serialized.Contains(clipboardSentinel, StringComparison.Ordinal));
    }

    private static ImportCandidate CandidateWithId(ImportResult result, string id)
    {
        return result.Candidates.Single(candidate =>
            candidate.StableSourceKey is { } key &&
            key.Format == ImportFormat.OneRemoteSqlite &&
            key.RecordId == id);
    }

    private static string Hash(string path)
    {
        return Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
    }

    private static void CreateMinimalDatabase(string path, string id)
    {
        SyntheticDatabase.Create(path, connection =>
        {
            SyntheticDatabase.AddServer(
                connection,
                id,
                "SSH",
                "Putty.SSH.V1",
                """
                {
                  "Protocol": "SSH",
                  "ClassVersion": "Putty.SSH.V1",
                  "DisplayName": "Synthetic",
                  "Address": "synthetic.example.test",
                  "Port": "22",
                  "UserName": "alice"
                }
                """);
        });
    }

    private static class SyntheticDatabase
    {
        private const string BaseSchema = """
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
            CREATE TABLE Credentials (
                Name TEXT NOT NULL PRIMARY KEY,
                UserName TEXT,
                Password TEXT,
                PrivateKey TEXT,
                AlternateCredentials TEXT
            );
            """;

        private const string LooseSchema = """
            CREATE TABLE Configs (
                Key TEXT NOT NULL PRIMARY KEY,
                Value TEXT NOT NULL
            );
            CREATE TABLE Servers (
                Id,
                Protocol,
                ClassVersion,
                Json
            );
            """;

        public static void Create(
            string path,
            Action<SqliteConnection> populate)
        {
            ArgumentNullException.ThrowIfNull(populate);
            using var connection = Open(path);
            Execute(connection, BaseSchema);
            populate(connection);
        }

        public static void CreateLoose(
            string path,
            Action<SqliteConnection> populate)
        {
            ArgumentNullException.ThrowIfNull(populate);
            using var connection = Open(path);
            Execute(connection, LooseSchema);
            populate(connection);
        }

        public static void CreateRaw(string path, string schema)
        {
            using var connection = Open(path);
            Execute(connection, schema);
        }

        public static void AddConfig(
            SqliteConnection connection,
            string key,
            string value)
        {
            Execute(
                connection,
                "INSERT INTO Configs (Key, Value) VALUES ($key, $value);",
                ("$key", key),
                ("$value", value));
        }

        public static void AddCredential(
            SqliteConnection connection,
            string secret)
        {
            Execute(
                connection,
                """
                INSERT INTO Credentials
                    (Name, UserName, Password, PrivateKey, AlternateCredentials)
                VALUES
                    ($secret, $secret, $secret, $secret, $secret);
                """,
                ("$secret", secret));
        }

        public static void AddServer(
            SqliteConnection connection,
            string id,
            string protocol,
            string classVersion,
            string json)
        {
            Execute(
                connection,
                """
                INSERT INTO Servers (Id, Protocol, ClassVersion, Json)
                VALUES ($id, $protocol, $classVersion, $json);
                """,
                ("$id", id),
                ("$protocol", protocol),
                ("$classVersion", classVersion),
                ("$json", json));
        }

        public static void AddServerValues(
            SqliteConnection connection,
            object? id,
            object? protocol,
            object? classVersion,
            object? json)
        {
            Execute(
                connection,
                """
                INSERT INTO Servers (Id, Protocol, ClassVersion, Json)
                VALUES ($id, $protocol, $classVersion, $json);
                """,
                ("$id", id ?? DBNull.Value),
                ("$protocol", protocol ?? DBNull.Value),
                ("$classVersion", classVersion ?? DBNull.Value),
                ("$json", json ?? DBNull.Value));
        }

        private static SqliteConnection Open(string path)
        {
            var connection = new SqliteConnection(
                new SqliteConnectionStringBuilder
                {
                    DataSource = path,
                    Mode = SqliteOpenMode.ReadWriteCreate,
                    Cache = SqliteCacheMode.Private,
                    Pooling = false
                }.ToString());
            connection.Open();
            Execute(connection, "PRAGMA journal_mode=DELETE;");
            return connection;
        }

        private static void Execute(
            SqliteConnection connection,
            string sql,
            params (string Name, object Value)[] parameters)
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            foreach (var (name, value) in parameters)
            {
                command.Parameters.AddWithValue(name, value);
            }

            command.ExecuteNonQuery();
        }
    }
}
