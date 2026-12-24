using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Security;

namespace NestDeck.Core.Tests;

[TestClass]
public sealed class HostSecretReferencesTests
{
    [TestMethod]
    public void RdpGateway_UsesCanonicalHostAndPurpose()
    {
        var hostId = Guid.NewGuid();
        var secretId = Guid.NewGuid();
        var gateway = HostSecretReferences.CreateRdpGateway(hostId, secretId);
        var login = HostSecretReferences.CreateRdpLogin(hostId, secretId);

        Assert.AreEqual($"rdp/{hostId:N}/gateway/{secretId:N}", gateway.Value);
        Assert.IsTrue(HostSecretReferences.IsHostSecretReference(gateway.Value));
        Assert.IsFalse(HostSecretReferences.IsSshSecretReference(gateway.Value));
        Assert.IsTrue(HostSecretReferences.TryGetRdpGateway(hostId, gateway.Value, out var parsed));
        Assert.AreEqual(gateway, parsed);
        Assert.IsFalse(HostSecretReferences.TryGetRdpLogin(hostId, gateway.Value, out _));
        Assert.IsFalse(HostSecretReferences.TryGetRdpGateway(hostId, login.Value, out _));
        Assert.IsFalse(HostSecretReferences.TryGetRdpGateway(Guid.NewGuid(), gateway.Value, out _));
        Assert.IsFalse(HostSecretReferences.TryGetRdpGateway(
            hostId,
            gateway.Value.ToUpperInvariant(),
            out _));
        Assert.IsFalse(HostSecretReferences.IsHostSecretReference(
            $"rdp/{hostId:N}/unknown/{secretId:N}"));
    }

    [TestMethod]
    public void CreateRdpGateway_RejectsEmptyIdentifiers()
    {
        var hostId = Guid.NewGuid();
        var secretId = Guid.NewGuid();

        Assert.ThrowsExactly<ArgumentException>(
            () => HostSecretReferences.CreateRdpGateway(Guid.Empty, secretId));
        Assert.ThrowsExactly<ArgumentException>(
            () => HostSecretReferences.CreateRdpGateway(hostId, Guid.Empty));
    }
}
