using NestDeck.Security;

namespace NestDeck.Security.Tests;

[TestClass]
public sealed class SshKeyExchangePolicyTests
{
    [TestMethod]
    public void Apply_OnWindows_MovesPreferredAlgorithmFirstAndPreservesEntries()
    {
        var curve25519 = new object();
        var preferred = new object();
        var hybrid = new object();
        var algorithms = new Dictionary<string, object>
        {
            ["curve25519-sha256"] = curve25519,
            [SshKeyExchangePolicy.PreferredAlgorithm] = preferred,
            ["mlkem768x25519-sha256"] = hybrid,
        };

        SshKeyExchangePolicy.Apply(algorithms, windows: true);

        CollectionAssert.AreEqual(
            new[]
            {
                SshKeyExchangePolicy.PreferredAlgorithm,
                "curve25519-sha256",
                "mlkem768x25519-sha256",
            },
            algorithms.Keys.ToArray());
        Assert.AreSame(preferred, algorithms[SshKeyExchangePolicy.PreferredAlgorithm]);
        Assert.AreSame(curve25519, algorithms["curve25519-sha256"]);
        Assert.AreSame(hybrid, algorithms["mlkem768x25519-sha256"]);
    }

    [TestMethod]
    public void Apply_OutsideWindows_LeavesOrderAndValuesUnchanged()
    {
        var curve25519 = new object();
        var preferred = new object();
        var hybrid = new object();
        var algorithms = new Dictionary<string, object>
        {
            ["curve25519-sha256"] = curve25519,
            [SshKeyExchangePolicy.PreferredAlgorithm] = preferred,
            ["mlkem768x25519-sha256"] = hybrid,
        };
        var originalKeys = algorithms.Keys.ToArray();

        SshKeyExchangePolicy.Apply(algorithms, windows: false);

        CollectionAssert.AreEqual(originalKeys, algorithms.Keys.ToArray());
        Assert.AreSame(curve25519, algorithms["curve25519-sha256"]);
        Assert.AreSame(preferred, algorithms[SshKeyExchangePolicy.PreferredAlgorithm]);
        Assert.AreSame(hybrid, algorithms["mlkem768x25519-sha256"]);
    }

    [TestMethod]
    public void Apply_OnWindowsWithoutPreferredAlgorithm_FailsWithoutChangingEntries()
    {
        var algorithms = new Dictionary<string, int>
        {
            ["curve25519-sha256"] = 1,
            ["mlkem768x25519-sha256"] = 2,
        };

        Assert.ThrowsExactly<InvalidOperationException>(
            () => SshKeyExchangePolicy.Apply(algorithms, windows: true));
        CollectionAssert.AreEqual(
            new[] { "curve25519-sha256", "mlkem768x25519-sha256" },
            algorithms.Keys.ToArray());
    }
}
