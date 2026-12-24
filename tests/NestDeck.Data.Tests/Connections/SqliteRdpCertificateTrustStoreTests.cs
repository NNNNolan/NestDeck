using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Connections;
using NestDeck.Core.Hosts;
using NestDeck.Data.Connections;
using NestDeck.Data.Hosts;

namespace NestDeck.Data.Tests.Connections;

[TestClass]
public sealed class SqliteRdpCertificateTrustStoreTests : IDisposable
{
    private string _testDirectory = null!;
    private string _databasePath = null!;
    private SqliteRdpCertificateTrustStore _store = null!;

    [TestInitialize]
    public void Initialize()
    {
        _testDirectory = Path.Combine(Path.GetTempPath(), "NestDeck.Tests", Guid.NewGuid().ToString("N"));
        _databasePath = Path.Combine(_testDirectory, "remote.db");
        _store = new SqliteRdpCertificateTrustStore(_databasePath);
    }

    [TestCleanup]
    public void Cleanup() => Dispose();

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
    public async Task RememberPersistsAcrossRestartAndCanonicalizesFingerprintAndEndpoint()
    {
        var endpoint = NetworkEndpoint.Create("EXAMPLE.com.", 3389);
        var compact = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("persisted"))).ToLowerInvariant();
        Assert.IsTrue(await _store.TryRememberAsync(
            endpoint, RdpCertificateTarget.Desktop, null, " " + compact + " ", CancellationToken.None));

        _store.Dispose();
        _store = new SqliteRdpCertificateTrustStore(_databasePath);

        Assert.AreEqual(Fingerprint("persisted"), await _store.FindFingerprintAsync(
            NetworkEndpoint.Create("example.com", 3389), RdpCertificateTarget.Desktop, CancellationToken.None));
    }

    [TestMethod]
    public async Task HostPortAndDesktopGatewayTargetsHaveIndependentTrust()
    {
        var desktop = NetworkEndpoint.Create("rdp.example.test", 3389);
        var otherPort = NetworkEndpoint.Create("rdp.example.test", 3390);
        var otherHost = NetworkEndpoint.Create("other.example.test", 3389);
        Assert.IsTrue(await _store.TryRememberAsync(
            desktop, RdpCertificateTarget.Desktop, null, Fingerprint("desktop"), CancellationToken.None));
        Assert.IsTrue(await _store.TryRememberAsync(
            desktop, RdpCertificateTarget.Gateway, null, Fingerprint("gateway"), CancellationToken.None));
        Assert.IsTrue(await _store.TryRememberAsync(
            otherPort, RdpCertificateTarget.Desktop, null, Fingerprint("port"), CancellationToken.None));
        Assert.IsTrue(await _store.TryRememberAsync(
            otherHost, RdpCertificateTarget.Desktop, null, Fingerprint("host"), CancellationToken.None));

        Assert.AreEqual(Fingerprint("desktop"), await _store.FindFingerprintAsync(
            desktop, RdpCertificateTarget.Desktop, CancellationToken.None));
        Assert.AreEqual(Fingerprint("gateway"), await _store.FindFingerprintAsync(
            desktop, RdpCertificateTarget.Gateway, CancellationToken.None));
        Assert.AreEqual(Fingerprint("port"), await _store.FindFingerprintAsync(
            otherPort, RdpCertificateTarget.Desktop, CancellationToken.None));
        Assert.AreEqual(Fingerprint("host"), await _store.FindFingerprintAsync(
            otherHost, RdpCertificateTarget.Desktop, CancellationToken.None));
        Assert.IsNull(await _store.FindFingerprintAsync(
            otherPort, RdpCertificateTarget.Gateway, CancellationToken.None));
    }

    [TestMethod]
    public async Task CompareAndSwapRejectsStaleOrAbsentExpectationsWithoutOverwriting()
    {
        var endpoint = NetworkEndpoint.Create("rdp.example.test", 3389);
        var original = Fingerprint("original");
        var replacement = Fingerprint("replacement");
        Assert.IsFalse(await _store.TryRememberAsync(
            endpoint, RdpCertificateTarget.Desktop, original, replacement, CancellationToken.None));
        Assert.IsNull(await _store.FindFingerprintAsync(endpoint, RdpCertificateTarget.Desktop, CancellationToken.None));
        Assert.IsTrue(await _store.TryRememberAsync(
            endpoint, RdpCertificateTarget.Desktop, null, original, CancellationToken.None));
        Assert.IsFalse(await _store.TryRememberAsync(
            endpoint, RdpCertificateTarget.Desktop, null, replacement, CancellationToken.None));
        Assert.IsFalse(await _store.TryRememberAsync(
            endpoint, RdpCertificateTarget.Desktop, Fingerprint("stale"), replacement, CancellationToken.None));
        Assert.AreEqual(original, await _store.FindFingerprintAsync(
            endpoint, RdpCertificateTarget.Desktop, CancellationToken.None));
        Assert.IsTrue(await _store.TryRememberAsync(
            endpoint, RdpCertificateTarget.Desktop, original.ToLowerInvariant(), replacement, CancellationToken.None));
        Assert.AreEqual(replacement, await _store.FindFingerprintAsync(
            endpoint, RdpCertificateTarget.Desktop, CancellationToken.None));
    }

    [TestMethod]
    public async Task CompetingStoreInstancesCannotBothReplaceTheSameFingerprint()
    {
        var endpoint = NetworkEndpoint.Create("rdp.example.test", 3389);
        var original = Fingerprint("original");
        Assert.IsTrue(await _store.TryRememberAsync(
            endpoint, RdpCertificateTarget.Desktop, null, original, CancellationToken.None));
        using var second = new SqliteRdpCertificateTrustStore(_databasePath);
        await second.FindFingerprintAsync(endpoint, RdpCertificateTarget.Desktop, CancellationToken.None);

        var results = await Task.WhenAll(
            Task.Run(async () => await _store.TryRememberAsync(
                endpoint, RdpCertificateTarget.Desktop, original, Fingerprint("first"), CancellationToken.None)),
            Task.Run(async () => await second.TryRememberAsync(
                endpoint, RdpCertificateTarget.Desktop, original, Fingerprint("second"), CancellationToken.None)));

        Assert.AreEqual(1, results.Count(result => result));
        Assert.AreEqual(Fingerprint(results[0] ? "first" : "second"), await _store.FindFingerprintAsync(
            endpoint, RdpCertificateTarget.Desktop, CancellationToken.None));
    }

    [TestMethod]
    public async Task SeparateInstancesCanInitializeTheSameFreshDatabaseConcurrently()
    {
        var endpoint = NetworkEndpoint.Create("example.com", 3389);
        using var second = new SqliteRdpCertificateTrustStore(_databasePath);

        var results = await Task.WhenAll(
            Task.Run(async () => await _store.TryRememberAsync(
                endpoint, RdpCertificateTarget.Desktop, null, Fingerprint("desktop"), CancellationToken.None)),
            Task.Run(async () => await second.TryRememberAsync(
                endpoint, RdpCertificateTarget.Gateway, null, Fingerprint("gateway"), CancellationToken.None)));

        Assert.IsTrue(results.All(result => result));
        Assert.AreEqual(Fingerprint("desktop"), await second.FindFingerprintAsync(
            endpoint, RdpCertificateTarget.Desktop, CancellationToken.None));
        Assert.AreEqual(Fingerprint("gateway"), await _store.FindFingerprintAsync(
            endpoint, RdpCertificateTarget.Gateway, CancellationToken.None));
    }

    [TestMethod]
    public async Task RdpSshTrustAndHostLibraryShareDatabaseWithoutChangingEachOther()
    {
        var endpoint = NetworkEndpoint.Create("example.com", 3389);
        Assert.IsTrue(await _store.TryRememberAsync(
            endpoint, RdpCertificateTarget.Desktop, null, Fingerprint("rdp"), CancellationToken.None));
        using var hostStore = new SqliteHostStore(_databasePath);
        var host = await hostStore.SaveAsync(new HostProfile
        {
            Id = Guid.NewGuid(),
            Name = "Desktop",
            Address = "example.com",
            Port = 3389,
            Username = "operator",
            Protocol = ConnectionProtocol.Rdp
        });
        using var sshTrust = new SqliteHostKeyTrustRepository(_databasePath);
        var sshEndpoint = NetworkEndpoint.Create("example.com", 22);
        var sshFingerprint = "SHA256:" + Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes("ssh"))).TrimEnd('=');
        await sshTrust.SaveAsync(sshEndpoint, new HostKeyRecord("ssh-ed25519", sshFingerprint), CancellationToken.None);

        Assert.AreEqual("Desktop", (await hostStore.GetAsync(host.Id))?.Name);
        Assert.AreEqual(sshFingerprint, (await sshTrust.ListAsync(sshEndpoint, CancellationToken.None)).Single().Value.Sha256Fingerprint);
        Assert.AreEqual(Fingerprint("rdp"), await _store.FindFingerprintAsync(
            endpoint, RdpCertificateTarget.Desktop, CancellationToken.None));
    }

    [TestMethod]
    [DataRow("not-a-fingerprint")]
    [DataRow("AA:BB")]
    [DataRow("SHA256:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [DataRow("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAG")]
    public async Task InvalidNewOrExpectedFingerprintFailsBeforeCreatingDatabase(string fingerprint)
    {
        var endpoint = NetworkEndpoint.Create("example.com", 3389);
        await Assert.ThrowsAsync<FormatException>(async () =>
            await _store.TryRememberAsync(endpoint, RdpCertificateTarget.Desktop, null, fingerprint, CancellationToken.None));
        await Assert.ThrowsAsync<FormatException>(async () =>
            await _store.TryRememberAsync(endpoint, RdpCertificateTarget.Desktop, fingerprint, Fingerprint("valid"), CancellationToken.None));
        Assert.IsFalse(File.Exists(_databasePath));
    }

    [TestMethod]
    public async Task MissingEndpointFingerprintAndUnknownTargetFailExplicitly()
    {
        var endpoint = NetworkEndpoint.Create("example.com", 3389);
        await Assert.ThrowsAsync<ArgumentNullException>(async () =>
            await _store.FindFingerprintAsync(null!, RdpCertificateTarget.Desktop, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await _store.TryRememberAsync(endpoint, RdpCertificateTarget.Desktop, null, " ", CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await _store.FindFingerprintAsync(endpoint, (RdpCertificateTarget)0, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await _store.TryRememberAsync(endpoint, (RdpCertificateTarget)3, null, Fingerprint("valid"), CancellationToken.None));
        Assert.IsFalse(File.Exists(_databasePath));
    }

    [TestMethod]
    [DataRow(2)]
    [DataRow(0)]
    [DataRow(-1)]
    public async Task UnknownSchemaIsRejectedWithoutReplacingVersion(int version)
    {
        Directory.CreateDirectory(_testDirectory);
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _databasePath }.ToString());
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE SchemaMetadata (Component TEXT NOT NULL PRIMARY KEY, Version INTEGER NOT NULL);
            INSERT INTO SchemaMetadata (Component, Version) VALUES ('rdp-certificate-trust', $version);
            """;
        command.Parameters.AddWithValue("$version", version);
        await command.ExecuteNonQueryAsync();

        var endpoint = NetworkEndpoint.Create("example.com", 3389);
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await _store.FindFingerprintAsync(endpoint, RdpCertificateTarget.Desktop, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await _store.TryRememberAsync(endpoint, RdpCertificateTarget.Desktop, null, Fingerprint("valid"), CancellationToken.None));
        command.CommandText = "SELECT Version FROM SchemaMetadata WHERE Component = 'rdp-certificate-trust';";
        Assert.AreEqual((long)version, await command.ExecuteScalarAsync());
        command.CommandText = "SELECT COUNT(*) FROM sqlite_schema WHERE name = 'RdpCertificateTrust';";
        Assert.AreEqual(0L, await command.ExecuteScalarAsync());
    }

    [TestMethod]
    public async Task DatabaseWriteFailureThrowsAndPreservesPreviouslyTrustedFingerprint()
    {
        var endpoint = NetworkEndpoint.Create("example.com", 3389);
        var original = Fingerprint("original");
        Assert.IsTrue(await _store.TryRememberAsync(
            endpoint, RdpCertificateTarget.Desktop, null, original, CancellationToken.None));
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _databasePath }.ToString());
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TRIGGER RejectRdpTrustWrite BEFORE UPDATE ON RdpCertificateTrust
            BEGIN SELECT RAISE(ABORT, 'fixture write failure'); END;
            """;
        await command.ExecuteNonQueryAsync();

        await Assert.ThrowsAsync<SqliteException>(async () =>
            await _store.TryRememberAsync(endpoint, RdpCertificateTarget.Desktop, original, Fingerprint("replacement"), CancellationToken.None));
        Assert.AreEqual(original, await _store.FindFingerprintAsync(
            endpoint, RdpCertificateTarget.Desktop, CancellationToken.None));
    }

    [TestMethod]
    public async Task InvalidStoredFingerprintFailsExplicitlyInsteadOfBeingTrusted()
    {
        var endpoint = NetworkEndpoint.Create("example.com", 3389);
        Assert.IsTrue(await _store.TryRememberAsync(
            endpoint, RdpCertificateTarget.Desktop, null, Fingerprint("valid"), CancellationToken.None));
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _databasePath }.ToString());
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE RdpCertificateTrust SET Sha256Fingerprint = $invalid;";
        command.Parameters.AddWithValue("$invalid", new string('Z', 95));
        await command.ExecuteNonQueryAsync();

        await Assert.ThrowsAsync<FormatException>(async () =>
            await _store.FindFingerprintAsync(endpoint, RdpCertificateTarget.Desktop, CancellationToken.None));
    }

    [TestMethod]
    public async Task CanceledOrDisposedStoreCannotRememberACertificate()
    {
        var endpoint = NetworkEndpoint.Create("example.com", 3389);
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await _store.TryRememberAsync(endpoint, RdpCertificateTarget.Desktop, null, Fingerprint("valid"), new CancellationToken(canceled: true)));
        Assert.IsFalse(File.Exists(_databasePath));
        _store.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
            await _store.TryRememberAsync(endpoint, RdpCertificateTarget.Desktop, null, Fingerprint("valid"), CancellationToken.None));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CancellationWhileWaitingForWriterLockCannotPersistTheCertificate(bool replaceExisting)
    {
        var endpoint = NetworkEndpoint.Create("example.com", 3389);
        var original = replaceExisting ? Fingerprint("original") : null;
        if (original is not null)
        {
            Assert.IsTrue(await _store.TryRememberAsync(
                endpoint, RdpCertificateTarget.Desktop, null, original, CancellationToken.None));
        }
        else
        {
            await _store.FindFingerprintAsync(endpoint, RdpCertificateTarget.Desktop, CancellationToken.None);
        }

        await using var writer = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _databasePath }.ToString());
        await writer.OpenAsync();
        using var writerLock = writer.BeginTransaction(deferred: false);
        using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var remember = Task.Run(async () =>
        {
            entered.SetResult();
            return await _store.TryRememberAsync(
                endpoint, RdpCertificateTarget.Desktop, original, Fingerprint("replacement"), cancellation.Token);
        });

        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(100);
        Assert.IsFalse(remember.IsCompleted, "The held writer lock must prevent the certificate write from finishing.");
        cancellation.Cancel();
        writerLock.Rollback();

        await Assert.ThrowsAsync<OperationCanceledException>(async () => await remember.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.AreEqual(original, await _store.FindFingerprintAsync(
            endpoint, RdpCertificateTarget.Desktop, CancellationToken.None));
    }

    private static string Fingerprint(string seed) =>
        RdpCertificateTrustRules.NormalizeFingerprint(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(seed))));
}
