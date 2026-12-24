using System.Security.Cryptography;
using System.Text;
using NestDeck.Core.Connections;
using NestDeck.Security;

namespace NestDeck.Security.Tests;

[TestClass]
public sealed class HostKeyTrustServiceTests
{
    private static readonly NetworkEndpoint Endpoint = NetworkEndpoint.Create("host.example", 22);
    private static readonly string UnknownFingerprint = CreateFingerprint("unknown");
    private static readonly string ExistingFingerprint = CreateFingerprint("existing");
    private static readonly string ChangedFingerprint = CreateFingerprint("changed");

    [TestMethod]
    public async Task UnknownKey_IsRejectedUntilTheUserRemembersIt()
    {
        var repository = new MemoryTrustRepository();
        var service = new HostKeyTrustService(repository);
        await service.PrepareAsync(Endpoint, CancellationToken.None);

        var first = service.Evaluate(Endpoint, "ssh-ed25519", UnknownFingerprint);
        await service.ApplyDecisionAsync(first.Challenge, HostKeyDecision.Trust, CancellationToken.None);
        var second = service.Evaluate(Endpoint, "ssh-ed25519", UnknownFingerprint);

        Assert.IsFalse(first.CanConnect);
        Assert.AreEqual(HostKeyTrustState.Unknown, first.State);
        Assert.IsTrue(second.CanConnect);
        Assert.AreEqual(HostKeyTrustState.Trusted, second.State);
        Assert.AreEqual(1, repository.SaveCount);
    }

    [TestMethod]
    public async Task ChangedKey_ShowsPreviousValueAndRequiresReplace()
    {
        var repository = new MemoryTrustRepository();
        var existing = new HostKeyRecord("ssh-ed25519", ExistingFingerprint);
        await repository.SaveAsync(Endpoint, existing, CancellationToken.None);
        var service = new HostKeyTrustService(repository);
        await service.PrepareAsync(Endpoint, CancellationToken.None);

        var changed = service.Evaluate(Endpoint, "ssh-ed25519", ChangedFingerprint);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            async () => await service.ApplyDecisionAsync(changed.Challenge, HostKeyDecision.Trust, CancellationToken.None));
        await service.ApplyDecisionAsync(changed.Challenge, HostKeyDecision.Replace, CancellationToken.None);

        Assert.AreEqual(HostKeyTrustState.Changed, changed.State);
        Assert.AreEqual(ExistingFingerprint, changed.PreviousSha256Fingerprint);
        Assert.IsFalse(changed.CanConnect);
        Assert.IsTrue(service.Evaluate(Endpoint, "ssh-ed25519", ChangedFingerprint).CanConnect);
    }

    [TestMethod]
    public async Task ChangedKey_CannotBeTrustedOnce()
    {
        var repository = new MemoryTrustRepository();
        repository.Seed("ssh-ed25519", ExistingFingerprint);
        var service = new HostKeyTrustService(repository);
        await service.PrepareAsync(Endpoint, CancellationToken.None);

        var changed = service.Evaluate(Endpoint, "ssh-ed25519", ChangedFingerprint);

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            async () => await service.ApplyDecisionAsync(
                changed.Challenge,
                HostKeyDecision.TrustOnce,
                CancellationToken.None));

        var previous = service.Evaluate(Endpoint, "ssh-ed25519", ExistingFingerprint);
        var evaluation = service.Evaluate(Endpoint, "ssh-ed25519", ChangedFingerprint);
        Assert.AreEqual(HostKeyTrustState.Trusted, previous.State);
        Assert.IsTrue(previous.CanConnect);
        Assert.AreEqual(HostKeyTrustState.Changed, evaluation.State);
        Assert.IsFalse(evaluation.CanConnect);
        Assert.AreEqual(ExistingFingerprint, evaluation.PreviousSha256Fingerprint);
        Assert.AreEqual(0, repository.SaveCount);
    }

    [TestMethod]
    public async Task StaleUnknownChallenge_CannotBypassARecordedKey()
    {
        var service = new HostKeyTrustService(new MemoryTrustRepository());
        await service.PrepareAsync(Endpoint, CancellationToken.None);
        var firstFingerprint = CreateFingerprint("stale-first");
        var staleFingerprint = CreateFingerprint("stale-second");
        var first = service.Evaluate(Endpoint, "ssh-ed25519", firstFingerprint);
        var stale = service.Evaluate(Endpoint, "ssh-ed25519", staleFingerprint);

        await service.ApplyDecisionAsync(first.Challenge, HostKeyDecision.TrustOnce, CancellationToken.None);

        Assert.AreEqual(HostKeyTrustState.Unknown, stale.State);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            async () => await service.ApplyDecisionAsync(
                stale.Challenge,
                HostKeyDecision.Trust,
                CancellationToken.None));
        Assert.AreEqual(
            HostKeyTrustState.Trusted,
            service.Evaluate(Endpoint, "ssh-ed25519", firstFingerprint).State);
    }

    [TestMethod]
    public async Task TrustOnce_DoesNotPersistForANewTrustService()
    {
        var repository = new MemoryTrustRepository();
        var service = new HostKeyTrustService(repository);
        await service.PrepareAsync(Endpoint, CancellationToken.None);
        var onceFingerprint = CreateFingerprint("once");
        var evaluation = service.Evaluate(Endpoint, "rsa-sha2-512", onceFingerprint);

        await service.ApplyDecisionAsync(evaluation.Challenge, HostKeyDecision.TrustOnce, CancellationToken.None);
        var nextService = new HostKeyTrustService(repository);
        await nextService.PrepareAsync(Endpoint, CancellationToken.None);

        Assert.IsTrue(service.Evaluate(Endpoint, "rsa-sha2-512", onceFingerprint).CanConnect);
        Assert.IsFalse(nextService.Evaluate(Endpoint, "rsa-sha2-512", onceFingerprint).CanConnect);
        Assert.AreEqual(0, repository.SaveCount);
    }

    [TestMethod]
    public async Task Replacement_ClearsEarlierTrustOnceRecord()
    {
        var repository = new MemoryTrustRepository();
        var service = new HostKeyTrustService(repository);
        await service.PrepareAsync(Endpoint, CancellationToken.None);
        var onceFingerprint = CreateFingerprint("once-before-change");
        var replacementFingerprint = CreateFingerprint("replacement");
        var once = service.Evaluate(Endpoint, "ssh-ed25519", onceFingerprint);
        await service.ApplyDecisionAsync(once.Challenge, HostKeyDecision.TrustOnce, CancellationToken.None);

        var changed = service.Evaluate(Endpoint, "ssh-ed25519", replacementFingerprint);
        await service.ApplyDecisionAsync(changed.Challenge, HostKeyDecision.Replace, CancellationToken.None);

        Assert.IsTrue(service.Evaluate(Endpoint, "ssh-ed25519", replacementFingerprint).CanConnect);
        Assert.IsFalse(service.Evaluate(Endpoint, "ssh-ed25519", onceFingerprint).CanConnect);
    }

    [TestMethod]
    public async Task RepositoryFailure_DoesNotCreateAnInMemoryTrustRecord()
    {
        var repository = new MemoryTrustRepository { FailSave = true };
        var service = new HostKeyTrustService(repository);
        await service.PrepareAsync(Endpoint, CancellationToken.None);
        var failFingerprint = CreateFingerprint("save-failure");
        var evaluation = service.Evaluate(Endpoint, "ssh-ed25519", failFingerprint);

        await Assert.ThrowsExactlyAsync<IOException>(
            async () => await service.ApplyDecisionAsync(evaluation.Challenge, HostKeyDecision.Trust, CancellationToken.None));

        Assert.AreEqual(
            HostKeyTrustState.Unknown,
            service.Evaluate(Endpoint, "ssh-ed25519", failFingerprint).State);
    }

    [TestMethod]
    public async Task RememberWithoutRepository_FailsExplicitly()
    {
        var service = new HostKeyTrustService();
        await service.PrepareAsync(Endpoint, CancellationToken.None);
        var evaluation = service.Evaluate(Endpoint, "ssh-ed25519", CreateFingerprint("no-store"));

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            async () => await service.ApplyDecisionAsync(evaluation.Challenge, HostKeyDecision.Trust, CancellationToken.None));
    }

    [TestMethod]
    public void Fingerprint_RequiresExactlyOneSha256Digest()
    {
        var padded = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes("strict")));
        var canonical = "SHA256:" + padded.TrimEnd('=');

        Assert.AreEqual(canonical, HostKeyTrustService.NormalizeFingerprint($" sha256:{padded} "));
        Assert.AreEqual(canonical, HostKeyTrustService.NormalizeFingerprint(padded.TrimEnd('=')));
        Assert.AreEqual(canonical, HostKeyTrustService.NormalizeFingerprint($"SHA256:{padded.TrimEnd('=')}"));
        Assert.ThrowsExactly<FormatException>(() => HostKeyTrustService.NormalizeFingerprint("abc"));
        Assert.ThrowsExactly<FormatException>(
            () => HostKeyTrustService.NormalizeFingerprint(Convert.ToBase64String(new byte[31])));
        Assert.ThrowsExactly<FormatException>(
            () => HostKeyTrustService.NormalizeFingerprint(Convert.ToBase64String(new byte[33])));
        Assert.ThrowsExactly<FormatException>(
            () => HostKeyTrustService.NormalizeFingerprint(padded + "="));
        Assert.ThrowsExactly<FormatException>(
            () => HostKeyTrustService.NormalizeFingerprint("SHA256:" + new string('!', 43)));
        Assert.ThrowsExactly<FormatException>(() => HostKeyTrustService.NormalizeFingerprint("MD5:aa:bb"));
        Assert.ThrowsExactly<FormatException>(() => HostKeyTrustService.NormalizeFingerprint("SHA256:"));
    }

    [TestMethod]
    public async Task PrepareAsync_StoresCanonicalFingerprint()
    {
        var padded = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes("repository")));
        var repository = new MemoryTrustRepository();
        repository.Seed("ssh-ed25519", $"sha256:{padded}");
        var service = new HostKeyTrustService(repository);
        await service.PrepareAsync(Endpoint, CancellationToken.None);

        var evaluation = service.Evaluate(
            Endpoint,
            "ssh-ed25519",
            "SHA256:" + padded.TrimEnd('='));

        Assert.AreEqual(HostKeyTrustState.Trusted, evaluation.State);
        Assert.IsTrue(evaluation.CanConnect);
    }

    private static string CreateFingerprint(string seed) =>
        "SHA256:" + Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(seed))).TrimEnd('=');

    private sealed class MemoryTrustRepository : IHostKeyTrustRepository
    {
        private readonly Dictionary<(NetworkEndpoint, string), HostKeyRecord> _records = [];

        public bool FailSave { get; init; }

        public int SaveCount { get; private set; }

        public void Seed(string algorithm, string fingerprint) =>
            _records[(Endpoint, algorithm)] = new HostKeyRecord(algorithm, fingerprint);

        public ValueTask<IReadOnlyList<KeyValuePair<string, HostKeyRecord>>> ListAsync(
            NetworkEndpoint endpoint,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IReadOnlyList<KeyValuePair<string, HostKeyRecord>> result = _records
                .Where(entry => entry.Key.Item1 == endpoint)
                .Select(entry => new KeyValuePair<string, HostKeyRecord>(entry.Key.Item2, entry.Value))
                .ToArray();
            return ValueTask.FromResult(result);
        }

        public ValueTask SaveAsync(
            NetworkEndpoint endpoint,
            HostKeyRecord record,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (FailSave)
            {
                throw new IOException("Save failed.");
            }

            _records[(endpoint, record.Algorithm)] = record;
            SaveCount++;
            return ValueTask.CompletedTask;
        }

        public ValueTask RemoveAsync(
            NetworkEndpoint endpoint,
            string algorithm,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _records.Remove((endpoint, algorithm));
            return ValueTask.CompletedTask;
        }
    }
}
