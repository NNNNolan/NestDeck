using NestDeck.Core.Security;
using NestDeck.Rdp;
using NestDeck.Rdp.Tests.Fakes;

namespace NestDeck.Rdp.Tests;

internal sealed class RdpSessionFixture : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly List<RdpSessionStatus> _statuses = [];
    private readonly SemaphoreSlim _statusSignal = new(0);

    internal RdpSessionFixture(
        RdpConnectionPlan plan,
        FakeRdpManagedSessionFactory factory,
        RdpSession session)
    {
        Plan = plan;
        Factory = factory;
        Session = session;
        Session.StatusChanged += OnStatusChanged;
    }

    internal RdpConnectionPlan Plan { get; }

    internal FakeRdpManagedSessionFactory Factory { get; }

    internal RdpSession Session { get; }

    internal FakeRdpManagedSession Managed =>
        Factory.Session ??
        throw new InvalidOperationException(
            "The managed session has not connected.");

    internal IReadOnlyList<RdpSessionStatus> Statuses
    {
        get
        {
            lock (_gate)
            {
                return _statuses.ToArray();
            }
        }
    }

    internal void StartAndWaitConnected()
    {
        Session.Start();
        WaitForState(RdpSessionState.Connected);
    }

    internal async Task StartAndWaitConnectedAsync()
    {
        Session.Start();
        await WaitForStateAsync(RdpSessionState.Connected)
            .ConfigureAwait(false);
    }

    internal RdpSessionStatus WaitForState(RdpSessionState state) =>
        WaitForStateAsync(state).GetAwaiter().GetResult();

    internal async Task<RdpSessionStatus> WaitForStateAsync(
        RdpSessionState state,
        TimeSpan? timeout = null)
    {
        var maximum = timeout ?? TimeSpan.FromSeconds(5);
        using var cancellation = new CancellationTokenSource(maximum);
        while (true)
        {
            lock (_gate)
            {
                var found = _statuses.LastOrDefault(value =>
                    value.State == state);
                if (found is not null)
                {
                    return found;
                }
            }

            await _statusSignal
                .WaitAsync(cancellation.Token)
                .ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        Session.StatusChanged -= OnStatusChanged;
        await Session.DisposeAsync().ConfigureAwait(false);
    }

    private void OnStatusChanged(RdpSessionStatus status)
    {
        lock (_gate)
        {
            _statuses.Add(status);
        }

        _statusSignal.Release();
    }
}

internal static class RdpTestFixtures
{
    internal static RdpConnectionPlan CreatePlan() =>
        new(
            "desktop.example.com",
            3389,
            "operator",
            "EXAMPLE");

    internal static RdpSessionFixture CreateSession(
        RdpConnectionPlan? plan = null,
        string loginSecret = "test-secret",
        string? gatewaySecret = null,
        TimeSpan? certificateVerificationTimeout = null,
        FakeRdpManagedSessionFactory? factory = null)
    {
        factory ??= new FakeRdpManagedSessionFactory();
        using var login = SecretMaterial.FromString(loginSecret);
        using var gateway = gatewaySecret is null
            ? null
            : SecretMaterial.FromString(gatewaySecret);
        var effectivePlan = plan ?? CreatePlan();
        var session = new RdpSession(
            effectivePlan,
            login,
            gateway,
            factory,
            certificateVerificationTimeout);
        return new RdpSessionFixture(
            effectivePlan,
            factory,
            session);
    }

    internal static async Task<RdpSessionFixture> CreateConnectedSessionAsync(
        RdpConnectionPlan? plan = null,
        bool supportsFileClipboard = false)
    {
        var factory = new FakeRdpManagedSessionFactory
        {
            SupportsFileClipboard = supportsFileClipboard
        };
        var fixture = CreateSession(plan, factory: factory);
        await fixture.StartAndWaitConnectedAsync().ConfigureAwait(false);
        return fixture;
    }
}
