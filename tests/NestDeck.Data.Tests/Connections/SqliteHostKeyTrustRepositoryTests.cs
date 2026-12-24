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
public sealed class SqliteHostKeyTrustRepositoryTests : IDisposable
{
    private string _testDirectory = null!;
    private string _databasePath = null!;
    private SqliteHostKeyTrustRepository _repository = null!;

    [TestInitialize]
    public void Initialize()
    {
        _testDirectory = Path.Combine(Path.GetTempPath(), "NestDeck.Tests", Guid.NewGuid().ToString("N"));
        _databasePath = Path.Combine(_testDirectory, "remote.db");
        _repository = new SqliteHostKeyTrustRepository(_databasePath);
    }

    [TestCleanup]
    public void Cleanup()
    {
        Dispose();
    }

    public void Dispose()
    {
        _repository.Dispose();
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_testDirectory))
        {
            Directory.Delete(_testDirectory, recursive: true);
        }

        GC.SuppressFinalize(this);
    }

    [TestMethod]
    public async Task SaveListUpdateAndRemove_UsesCanonicalEndpointAndAlgorithm()
    {
        var endpoint = NetworkEndpoint.Create("EXAMPLE.com.", 22);
        var ed25519 = CreateFingerprint("ed25519");
        var rsa = CreateFingerprint("rsa-sha2-512");
        await _repository.SaveAsync(
            endpoint,
            new HostKeyRecord("ssh-ed25519", ed25519),
            CancellationToken.None);
        await _repository.SaveAsync(
            endpoint,
            new HostKeyRecord("rsa-sha2-512", rsa),
            CancellationToken.None);

        var records = await _repository.ListAsync(
            NetworkEndpoint.Create("example.com", 22),
            CancellationToken.None);
        Assert.AreEqual(2, records.Count);
        var byAlgorithm = records.ToDictionary(item => item.Key, StringComparer.Ordinal);
        Assert.AreEqual("ssh-ed25519", byAlgorithm["ssh-ed25519"].Value.Algorithm);
        Assert.AreEqual(ed25519, byAlgorithm["ssh-ed25519"].Value.Sha256Fingerprint);
        Assert.AreEqual(rsa, byAlgorithm["rsa-sha2-512"].Value.Sha256Fingerprint);

        var replacement = CreateFingerprint("replacement");
        await _repository.SaveAsync(
            endpoint,
            new HostKeyRecord("SSH-ED25519", replacement),
            CancellationToken.None);
        records = await _repository.ListAsync(endpoint, CancellationToken.None);
        Assert.AreEqual(2, records.Count);
        Assert.AreEqual(
            replacement,
            records.Single(item => item.Key == "ssh-ed25519").Value.Sha256Fingerprint);

        await _repository.RemoveAsync(endpoint, "SSH-ED25519", CancellationToken.None);
        records = await _repository.ListAsync(endpoint, CancellationToken.None);
        Assert.AreEqual(1, records.Count);
        Assert.AreEqual("rsa-sha2-512", records[0].Key);
    }

    [TestMethod]
    public async Task Save_InvalidRecord_FailsExplicitly()
    {
        var endpoint = NetworkEndpoint.Create("example.com", 22);

        await Assert.ThrowsAsync<FormatException>(async () =>
            await _repository.SaveAsync(
                endpoint,
                new HostKeyRecord("bad algorithm", "SHA256:abc"),
                CancellationToken.None));
        await Assert.ThrowsAsync<FormatException>(async () =>
            await _repository.SaveAsync(
                endpoint,
                new HostKeyRecord("ssh-ed25519", "SHA256:abc"),
                CancellationToken.None));
    }

    [TestMethod]
    public async Task Save_PersistsAcrossRepositoryRestart()
    {
        var endpoint = NetworkEndpoint.Create("example.com", 22);
        var fingerprint = CreateFingerprint("persisted");
        await _repository.SaveAsync(
            endpoint,
            new HostKeyRecord("ssh-ed25519", fingerprint),
            CancellationToken.None);

        _repository.Dispose();
        _repository = new SqliteHostKeyTrustRepository(_databasePath);

        var records = await _repository.ListAsync(endpoint, CancellationToken.None);
        Assert.AreEqual(1, records.Count);
        Assert.AreEqual(fingerprint, records[0].Value.Sha256Fingerprint);
    }

    [TestMethod]
    public async Task HostLibraryAndTrust_ShareDatabaseWithoutOverwritingSchemas()
    {
        var endpoint = NetworkEndpoint.Create("example.com", 22);
        await _repository.SaveAsync(
            endpoint,
            new HostKeyRecord("ssh-ed25519", CreateFingerprint("shared")),
            CancellationToken.None);

        using var hostStore = new SqliteHostStore(_databasePath);
        var host = await hostStore.SaveAsync(new HostProfile
        {
            Id = Guid.NewGuid(),
            Name = "Example",
            Address = "example.com",
            Port = 22,
            Username = "operator",
            Protocol = ConnectionProtocol.Ssh,
            Revision = 0
        });

        Assert.AreEqual("Example", (await hostStore.GetAsync(host.Id))?.Name);
        Assert.AreEqual(1, (await _repository.ListAsync(endpoint, CancellationToken.None)).Count);
    }

    [TestMethod]
    public async Task Dispose_RejectsFurtherUse()
    {
        _repository.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
            await _repository.ListAsync(
                NetworkEndpoint.Create("example.com", 22),
                CancellationToken.None));
    }

    private static string CreateFingerprint(string seed) =>
        "SHA256:" + Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(seed))).TrimEnd('=');
}
