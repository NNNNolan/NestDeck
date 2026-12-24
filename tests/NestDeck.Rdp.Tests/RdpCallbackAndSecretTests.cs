using System.Net.Sockets;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Connections;
using NestDeck.Rdp;
using NestDeck.Rdp.Tests.Fakes;
using NestDeck.Protocols.Rdp;

namespace NestDeck.Rdp.Tests;

[TestClass]
public sealed class RdpCallbackAndSecretTests
{
    [TestMethod]
    public async Task ConnectFailure_MapsProtocolAuthenticationWithoutLosingTheCause()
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

        fixture.Session.Start();

        var terminal = await fixture.Session.Completion
            .WaitAsync(TimeSpan.FromSeconds(5));
        var failure = terminal.Failure as HostConnectionException;
        Assert.IsNotNull(failure);
        Assert.AreEqual(HostConnectionError.Authentication, failure.Error);
        Assert.AreSame(expected, failure.InnerException);
        Assert.AreEqual(nameof(RdpAuthenticationException), terminal.ErrorName);
        Assert.AreEqual(
            HostConnectionError.Authentication.ToString(),
            terminal.ErrorCategory);
    }

    [TestMethod]
    public async Task ConnectFailure_MapsProtocolTransportStageToNetwork()
    {
        var cause = new SocketException((int)SocketError.ConnectionRefused);
        var expected = new RdpConnectionException(
            RdpConnectStage.Tcp,
            cause);
        var factory = new FakeRdpManagedSessionFactory
        {
            ConnectHandler = (_, _, _) =>
                Task.FromException<RdpManagedConnection>(expected)
        };
        await using var fixture = RdpTestFixtures.CreateSession(factory: factory);

        fixture.Session.Start();

        var terminal = await fixture.Session.Completion
            .WaitAsync(TimeSpan.FromSeconds(5));
        var failure = terminal.Failure as HostConnectionException;
        Assert.IsNotNull(failure);
        Assert.AreEqual(HostConnectionError.Network, failure.Error);
        Assert.AreSame(expected, failure.InnerException);
        Assert.AreEqual(
            $"{nameof(RdpConnectionException)}.{RdpConnectStage.Tcp}",
            terminal.ErrorName);
        Assert.AreEqual(
            HostConnectionError.Network.ToString(),
            terminal.ErrorCategory);
    }

    [TestMethod]
    public async Task FaultedSubscriberFailures_AreAggregatedWithoutRedelivery()
    {
        var expected = new IOException("connect failed");
        var firstObserverFailure =
            new InvalidOperationException("first observer failed");
        var secondObserverFailure =
            new InvalidOperationException("second observer failed");
        var firstCalls = 0;
        var secondCalls = 0;
        var delivered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new FakeRdpManagedSessionFactory
        {
            ConnectHandler = (_, _, _) =>
                Task.FromException<RdpManagedConnection>(expected)
        };
        await using var fixture = RdpTestFixtures.CreateSession(factory: factory);
        fixture.Session.Faulted += _ =>
        {
            firstCalls++;
            throw firstObserverFailure;
        };
        fixture.Session.Faulted += _ =>
        {
            secondCalls++;
            delivered.TrySetResult();
            throw secondObserverFailure;
        };

        fixture.Session.Start();
        await delivered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        _ = await fixture.Session.Completion.WaitAsync(
            TimeSpan.FromSeconds(5));
        while (fixture.Session.FaultNotificationFailures is null)
        {
            await Task.Delay(10);
        }

        Assert.AreEqual(1, firstCalls);
        Assert.AreEqual(1, secondCalls);
        var failures = fixture.Session.FaultNotificationFailures;
        Assert.IsNotNull(failures);
        CollectionAssert.Contains(
            failures.InnerExceptions.ToArray(),
            firstObserverFailure);
        CollectionAssert.Contains(
            failures.InnerExceptions.ToArray(),
            secondObserverFailure);
    }

    [TestMethod]
    public async Task FrameSubscriberFailure_IsReportedWithoutEndingTheSession()
    {
        await using var fixture =
            await RdpTestFixtures.CreateConnectedSessionAsync();
        var expected = new InvalidOperationException("frame view failed");
        var faulted = new TaskCompletionSource<RdpSessionFault>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Session.FrameUpdated += _ => throw expected;
        fixture.Session.Faulted += fault => faulted.TrySetResult(fault);

        fixture.Managed.SetFrame(4, 3);

        var fault = await faulted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreSame(expected, fault.Exception);
        Assert.AreEqual("frame subscriber", fault.Context);
        Assert.AreEqual(RdpSessionState.Connected, fixture.Session.State);
        Assert.IsFalse(fixture.Session.Completion.IsCompleted);
    }
}
