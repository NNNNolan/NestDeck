using NestDeck.Core.Hosts;

namespace NestDeck.Services.Hosts;

internal sealed record SshRoute(IReadOnlyList<HostProfile> JumpHosts, HostProfile? ProxyOwner)
{
    private const int MaxJumps = 8;

    public static async ValueTask<SshRoute> ResolveAsync(
        HostProfile target,
        IHostStore? hosts,
        CancellationToken cancellationToken)
    {
        var proxyOwner = target.SshOptions?.Proxy is null ? null : target;
        var jumps = new List<HostProfile>();
        var current = target;
        while (current.SshOptions?.JumpHostId is { } id)
        {
            if (id == Guid.Empty || id == target.Id || jumps.Count >= MaxJumps || jumps.Any(h => h.Id == id))
            {
                throw new HostValidationException([new("sshJumpHost", "invalid")]);
            }

            var jump = hosts is null ? null : await hosts.GetAsync(id, cancellationToken).ConfigureAwait(false);
            if (jump?.Protocol != ConnectionProtocol.Ssh)
            {
                throw new HostValidationException([new("sshJumpHost", "missing")]);
            }

            if (jump.SshOptions?.Proxy is not null)
            {
                if (proxyOwner is not null)
                {
                    throw new HostValidationException([new("sshProxy", "duplicate")]);
                }

                proxyOwner = jump;
            }

            jumps.Add(jump);
            current = jump;
        }

        // The proxy reaches the first jump. The closest jump to the destination is dialed last.
        jumps.Reverse();
        return new SshRoute(jumps, proxyOwner);
    }
}
