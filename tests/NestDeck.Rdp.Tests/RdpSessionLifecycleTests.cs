using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Connections;
using NestDeck.Rdp;
using NestDeck.Rdp.Tests.Fakes;
using NestDeck.Protocols.Rdp;

namespace NestDeck.Rdp.Tests;

[TestClass]
public sealed class RdpSessionLifecycleTests
{
    [TestMethod]
    public async Task Start_ReturnsBeforeConnectCompletesAndPublishesConnecting()
    {
        var entered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new FakeRdpManagedSessionFactory();
        factory.ConnectHandler = async (_, _, cancellationToken) =>
        {
            entered.SetResult();
            await release.Task
                .WaitAsync(cancellationToken)
                .ConfigureAwait(false);
            return factory.CreateConnection();
        };
        await using var fixture = RdpTestFixtures.CreateSession(factory: factory);

        fixture.Session.Start();

        Assert.AreEqual(RdpSessionState.Connecting, fixture.Session.State);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(1, factory.Attempts.Count);
        Assert.IsFalse(fixture.Session.Completion.IsCompleted);

        release.SetResult();
        await fixture.WaitForStateAsync(RdpSessionState.Connected);
        Assert.AreEqual(1, factory.Sessions.Count);
    }

    [TestMethod]
    public async Task Start_IsInvokedExactlyOnce()
    {
        await using var fixture =
            await RdpTestFixtures.CreateConnectedSessionAsync();

        Assert.Throws<InvalidOperationException>(fixture.Session.Start);
        Assert.AreEqual(1, fixture.Factory.Attempts.Count);
    }

    [TestMethod]
    public async Task DisposeBeforeStart_CompletesShutdownWithoutConnecting()
    {
        await using var fixture = RdpTestFixtures.CreateSession();

        await fixture.Session.DisposeAsync();

        Assert.AreEqual(0, fixture.Factory.Attempts.Count);
        Assert.IsTrue(fixture.Session.IsDisposed);
        var terminal = await fixture.Session.Completion;
        Assert.AreEqual(RdpSessionState.Cancelled, terminal.State);
        Assert.AreEqual(RdpCancelReason.Shutdown, terminal.CancelReason);
    }

    [TestMethod]
    public async Task ConnectFailure_CompletesFailedAndPublishesFaultWithoutThrowing()
    {
        var expected = new RdpAuthenticationException(
            "The server rejected the credentials.",
            0xC000006D);
        var factory = new FakeRdpManagedSessionFactory
        {
            ConnectHandler = (_, _, _) =>
                Task.FromException<RdpManagedConnection>(expected)
        };
        await using var fixture = RdpTestFixtures.CreateSession(factory: factory);
        var faulted = new TaskCompletionSource<RdpSessionFault>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Session.Faulted += value => faulted.TrySetResult(value);

        fixture.Session.Start();

        var terminal = await fixture.Session.Completion
            .WaitAsync(TimeSpan.FromSeconds(5));
        var fault = await faulted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(RdpSessionState.Failed, terminal.State);
        Assert.IsInstanceOfType<HostConnectionException>(terminal.Failure);
        var failure = (HostConnectionException)terminal.Failure!;
        Assert.AreEqual(HostConnectionError.Authentication, failure.Error);
        Assert.AreSame(expected, failure.InnerException);
        Assert.AreEqual(nameof(RdpAuthenticationException), terminal.ErrorName);
        Assert.AreEqual(
            HostConnectionError.Authentication.ToString(),
            terminal.ErrorCategory);
        Assert.AreSame(failure, fault.Exception);
    }

    [TestMethod]
    public async Task ManagedDisconnectBeforeAttach_CompletesNetworkFailureWithoutConnectedStatus()
    {
        FakeRdpManagedSession? managed = null;
        var factory = new FakeRdpManagedSessionFactory();
        factory.ConnectHandler = (_, _, _) =>
        {
            managed = new FakeRdpManagedSession();
            managed.AbortConnection(
                "The server closed the connection before it was attached.");
            return Task.FromResult(factory.CreateConnection(managed));
        };
        await using var fixture = RdpTestFixtures.CreateSession(factory: factory);

        fixture.Session.Start();

        var terminal = await fixture.Session.Completion
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsNotNull(managed);
        Assert.AreEqual(RdpSessionState.Failed, terminal.State);
        Assert.IsInstanceOfType<HostConnectionException>(terminal.Failure);
        var failure = (HostConnectionException)terminal.Failure!;
        Assert.AreEqual(HostConnectionError.Network, failure.Error);
        Assert.AreEqual(nameof(HostConnectionError.Network), terminal.ErrorName);
        Assert.AreEqual(
            HostConnectionError.Network.ToString(),
            terminal.ErrorCategory);
        Assert.IsFalse(fixture.Statuses.Any(status =>
            status.State == RdpSessionState.Connected));
        Assert.AreEqual(1, managed.DisposeCalls);
    }

    [TestMethod]
    public async Task CancelWhileConnecting_CancelsFactoryAndCompletesCancelled()
    {
        var entered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new FakeRdpManagedSessionFactory();
        factory.ConnectHandler = async (_, _, cancellationToken) =>
        {
            entered.SetResult();
            try
            {
                await Task.Delay(
                        Timeout.InfiniteTimeSpan,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                cancelled.SetResult();
                throw;
            }

            throw new InvalidOperationException("The delay completed.");
        };
        await using var fixture = RdpTestFixtures.CreateSession(factory: factory);
        fixture.Session.Start();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        fixture.Session.Cancel(RdpCancelReason.User);

        var terminal = await fixture.Session.Completion
            .WaitAsync(TimeSpan.FromSeconds(5));
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(RdpSessionState.Cancelled, terminal.State);
        Assert.AreEqual(RdpCancelReason.User, terminal.CancelReason);
    }

    [TestMethod]
    public async Task CancelConnected_AbortsManagedSessionAndCompletesCancelled()
    {
        await using var fixture =
            await RdpTestFixtures.CreateConnectedSessionAsync();

        fixture.Session.Cancel(RdpCancelReason.Timeout);

        Assert.AreEqual(
            "The RDP session was cancelled.",
            fixture.Managed.AbortReason);
        var terminal = await fixture.Session.Completion
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(RdpSessionState.Cancelled, terminal.State);
        Assert.AreEqual(RdpCancelReason.Timeout, terminal.CancelReason);
    }

    [TestMethod]
    public async Task ManagedDisconnect_CompletesOnceWithDisconnected()
    {
        await using var fixture =
            await RdpTestFixtures.CreateConnectedSessionAsync();

        fixture.Managed.RaiseDisconnected(null);

        var terminal = await fixture.Session.Completion
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(RdpSessionState.Disconnected, terminal.State);
        fixture.Managed.RaiseDisconnected(
            new IOException("late duplicate"));
        Assert.AreSame(
            terminal,
            await fixture.Session.Completion.WaitAsync(
                TimeSpan.FromSeconds(5)));
    }

    [TestMethod]
    [DataRow(0x0B)]
    [DataRow(0x0C)]
    public async Task RemoteUserDisconnect_EndsNormally(int code)
    {
        await using var fixture = await RdpTestFixtures.CreateConnectedSessionAsync();
        fixture.Managed.RaiseDisconnected(new RdpDisconnectException((uint)code));

        var status = await fixture.Session.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(RdpSessionState.Disconnected, status.State);
        Assert.AreEqual(RdpCancelReason.User, status.CancelReason);
        Assert.IsNull(status.Failure);
    }

    [TestMethod]
    public async Task ManagedFailure_CompletesFailedWithCause()
    {
        await using var fixture =
            await RdpTestFixtures.CreateConnectedSessionAsync();
        var expected = new RdpConnectionLostException("network lost");

        fixture.Managed.RaiseDisconnected(expected);

        var terminal = await fixture.Session.Completion
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(RdpSessionState.Failed, terminal.State);
        Assert.AreSame(expected, terminal.Failure);
    }

    [TestMethod]
    public async Task DisposeAfterConnected_DisposesManagedSessionOnce()
    {
        var fixture =
            await RdpTestFixtures.CreateConnectedSessionAsync();

        await fixture.Session.DisposeAsync();
        await fixture.Session.DisposeAsync();

        Assert.AreEqual(1, fixture.Managed.DisposeCalls);
        Assert.IsTrue(fixture.Session.IsDisposed);
        var terminal = await fixture.Session.Completion;
        Assert.AreEqual(RdpSessionState.Cancelled, terminal.State);
        Assert.AreEqual(RdpCancelReason.Shutdown, terminal.CancelReason);
    }

    [TestMethod]
    public async Task DisposeDuringConnect_CancelsAndWaitsForConnectTask()
    {
        var entered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new FakeRdpManagedSessionFactory();
        factory.ConnectHandler = async (_, _, cancellationToken) =>
        {
            entered.SetResult();
            try
            {
                await Task.Delay(
                        Timeout.InfiniteTimeSpan,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                cancelled.SetResult();
                throw;
            }

            throw new InvalidOperationException("The delay completed.");
        };
        await using var fixture = RdpTestFixtures.CreateSession(factory: factory);
        fixture.Session.Start();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await fixture.Session.DisposeAsync();

        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(fixture.Session.IsDisposed);
        Assert.AreEqual(0, factory.Sessions.Count);
    }
}
