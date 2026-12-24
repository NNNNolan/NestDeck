using System.Threading.Channels;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Connections;
using NestDeck.Core.Hosts;
using NestDeck.Services.Sessions;
using NestDeck.Services.Tests.Fakes;

namespace NestDeck.Services.Tests.Sessions;

[TestClass]
public sealed class SshSessionRuntimeTests
{
    [TestMethod]
    public async Task StartAsync_ConnectsInitialPaneAndReportsPhases()
    {
        var channel = new FakeSshTerminalChannel();
        var connection = CreateConnection(channel);
        var interaction = new FakeSshConnectionInteraction();
        var factory = new FakeSshConnectionFactory
        {
            Connect = (_, _, progress, _) =>
            {
                progress?.Report(SshConnectionPhase.EstablishingTransport);
                progress?.Report(SshConnectionPhase.Authenticating);
                return ValueTask.FromResult<ISshSessionConnection>(connection);
            }
        };
        var host = CreateHost();
        var size = new PtySize(100, 40, 800, 600);
        await using var runtime = new SshSessionRuntime(host, factory, interaction);

        var panes = await runtime.StartAsync(size, CancellationToken.None);

        Assert.AreEqual(SshSessionState.Connected, runtime.State);
        Assert.AreEqual(1, runtime.Generation);
        Assert.AreEqual(1, panes.Count);
        Assert.AreEqual(1, panes[0].Generation);
        Assert.AreEqual(size, connection.OpenSizes[0]);
        Assert.IsFalse(connection.IsDisposed);
        Assert.AreSame(host, factory.LastHost);
        Assert.AreSame(interaction, factory.LastInteraction);
        Assert.IsNotNull(factory.LastProgress);

        var changes = Drain(runtime.Changes);
        CollectionAssert.AreEqual(
            new[]
            {
                SshSessionState.AwaitingCredentials,
                SshSessionState.Connecting,
                SshSessionState.Authenticating,
                SshSessionState.Connected,
            },
            changes.Select(change => change.State).ToArray());
        Assert.IsTrue(changes.All(change => change.SessionId == runtime.Id && change.Generation == 1));
    }

    [TestMethod]
    public async Task OpenPaneAsync_CreatesIndependentTerminalAndRetainsBothPanes()
    {
        var firstChannel = new FakeSshTerminalChannel();
        var secondChannel = new FakeSshTerminalChannel();
        var connection = CreateConnection(firstChannel, secondChannel);
        var factory = CreateFactory(connection);
        await using var runtime = new SshSessionRuntime(
            CreateHost(),
            factory,
            new FakeSshConnectionInteraction());
        var first = (await runtime.StartAsync(new PtySize(100, 40), CancellationToken.None)).Single();

        var second = await runtime.OpenPaneAsync(new PtySize(80, 24), CancellationToken.None);

        Assert.AreNotEqual(first.Id, second.Id);
        Assert.AreEqual(1, first.Generation);
        Assert.AreEqual(1, second.Generation);
        Assert.AreEqual(new PtySize(80, 24), connection.OpenSizes[1]);
        CollectionAssert.AreEquivalent(
            new[] { first.Id, second.Id },
            runtime.Panes.Select(pane => pane.Id).ToArray());

        await first.WriteAsync(new byte[] { 1 }, CancellationToken.None);
        await second.WriteAsync(new byte[] { 2 }, CancellationToken.None);

        CollectionAssert.AreEqual(new byte[] { 1 }, firstChannel.Writes.Single());
        CollectionAssert.AreEqual(new byte[] { 2 }, secondChannel.Writes.Single());
    }

    [TestMethod]
    public async Task ReconnectAsync_PreservesPaneIdsAdvancesGenerationAndReplacesHandles()
    {
        var initialFirst = new FakeSshTerminalChannel();
        var initialSecond = new FakeSshTerminalChannel();
        var reconnectedFirst = new FakeSshTerminalChannel();
        var reconnectedSecond = new FakeSshTerminalChannel();
        var reconnectedConnection = new FakeSshSessionConnection
        {
            OpenTerminal = (size, _) =>
                ValueTask.FromResult<ISshTerminalChannel>(
                    size == new PtySize(150, 50) ? reconnectedFirst : reconnectedSecond)
        };
        var connections = new Queue<FakeSshSessionConnection>(
            new[]
            {
                CreateConnection(initialFirst, initialSecond),
                reconnectedConnection,
            });
        var factory = new FakeSshConnectionFactory
        {
            Connect = (_, _, _, _) =>
                ValueTask.FromResult<ISshSessionConnection>(connections.Dequeue())
        };
        await using var runtime = new SshSessionRuntime(
            CreateHost(),
            factory,
            new FakeSshConnectionInteraction());
        var first = (await runtime.StartAsync(new PtySize(100, 40), CancellationToken.None)).Single();
        var second = await runtime.OpenPaneAsync(new PtySize(80, 24), CancellationToken.None);
        first.Resize(new PtySize(150, 50));
        Assert.AreEqual(new PtySize(150, 50), initialFirst.Resizes.Single());

        var reconnected = await runtime.ReconnectAsync(CancellationToken.None);

        Assert.AreEqual(SshSessionState.Connected, runtime.State);
        Assert.AreEqual(2, runtime.Generation);
        Assert.AreEqual(2, reconnected.Count);
        CollectionAssert.AreEquivalent(
            new[] { first.Id, second.Id },
            reconnected.Select(pane => pane.Id).ToArray());
        Assert.IsTrue(reconnected.All(pane => pane.Generation == 2));
        CollectionAssert.AreEquivalent(
            new[] { new PtySize(150, 50), new PtySize(80, 24) },
            reconnectedConnection.OpenSizes.ToArray());
        Assert.IsTrue(initialFirst.IsDisposed);
        Assert.IsTrue(initialSecond.IsDisposed);
        Assert.IsFalse(reconnectedFirst.IsDisposed);
        Assert.IsFalse(reconnectedSecond.IsDisposed);

        var byId = reconnected.ToDictionary(pane => pane.Id);
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(
            async () => await first.WriteAsync(new byte[] { 3 }, CancellationToken.None));
        await byId[first.Id].WriteAsync(new byte[] { 4 }, CancellationToken.None);
        await byId[second.Id].WriteAsync(new byte[] { 5 }, CancellationToken.None);

        CollectionAssert.AreEqual(new byte[] { 4 }, reconnectedFirst.Writes.Single());
        CollectionAssert.AreEqual(new byte[] { 5 }, reconnectedSecond.Writes.Single());
        Assert.IsTrue(Drain(runtime.Changes).Any(change => change.State == SshSessionState.Reconnecting));
    }

    [TestMethod]
    public async Task ReconnectAsync_FailureDisposesPreparedGenerationAndEndsOldHandles()
    {
        var initialFirst = new FakeSshTerminalChannel();
        var initialSecond = new FakeSshTerminalChannel();
        var replacementFirst = new FakeSshTerminalChannel();
        var initialConnection = CreateConnection(initialFirst, initialSecond);
        var opened = 0;
        var replacementConnection = new FakeSshSessionConnection
        {
            OpenTerminal = (_, _) =>
            {
                if (Interlocked.Increment(ref opened) == 1)
                {
                    return ValueTask.FromResult<ISshTerminalChannel>(replacementFirst);
                }

                throw new HostConnectionException(
                    HostConnectionError.Protocol,
                    "Terminal creation failed.");
            }
        };
        var connections = new Queue<FakeSshSessionConnection>(
            new[] { initialConnection, replacementConnection });
        var factory = new FakeSshConnectionFactory
        {
            Connect = (_, _, _, _) =>
                ValueTask.FromResult<ISshSessionConnection>(connections.Dequeue())
        };
        await using var runtime = new SshSessionRuntime(
            CreateHost(),
            factory,
            new FakeSshConnectionInteraction());
        var first = (await runtime.StartAsync(new PtySize(100, 40), CancellationToken.None)).Single();
        _ = await runtime.OpenPaneAsync(new PtySize(80, 24), CancellationToken.None);

        var failure = await Assert.ThrowsExactlyAsync<HostConnectionException>(
            async () => await runtime.ReconnectAsync(CancellationToken.None));

        Assert.AreEqual(HostConnectionError.Protocol, failure.Error);
        Assert.AreEqual(SshSessionState.Failed, runtime.State);
        Assert.AreEqual(2, runtime.Generation);
        Assert.AreEqual(0, runtime.Panes.Count);
        Assert.IsTrue(initialConnection.IsDisposed);
        Assert.IsTrue(initialFirst.IsDisposed);
        Assert.IsTrue(initialSecond.IsDisposed);
        Assert.IsTrue(replacementConnection.IsDisposed);
        Assert.IsTrue(replacementFirst.IsDisposed);
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(
            async () => await first.WriteAsync(new byte[] { 1 }, CancellationToken.None));
    }

    [TestMethod]
    public async Task ClosePaneAsync_ReleasesOnlyThatPaneWhileSessionContinues()
    {
        var firstChannel = new FakeSshTerminalChannel();
        var secondChannel = new FakeSshTerminalChannel();
        var connection = CreateConnection(firstChannel, secondChannel);
        await using var runtime = new SshSessionRuntime(
            CreateHost(),
            CreateFactory(connection),
            new FakeSshConnectionInteraction());
        var first = (await runtime.StartAsync(new PtySize(100, 40), CancellationToken.None)).Single();
        var second = await runtime.OpenPaneAsync(new PtySize(80, 24), CancellationToken.None);

        await runtime.ClosePaneAsync(first.Id);

        Assert.AreEqual(SshSessionState.Connected, runtime.State);
        Assert.IsFalse(connection.IsDisposed);
        Assert.IsTrue(firstChannel.IsDisposed);
        Assert.IsFalse(secondChannel.IsDisposed);
        Assert.AreEqual(1, runtime.Panes.Count);
        Assert.AreEqual(second.Id, runtime.Panes[0].Id);
    }

    [TestMethod]
    public async Task ClosePaneAsync_LastPaneClosesConnectionAndSession()
    {
        var channel = new FakeSshTerminalChannel();
        var connection = CreateConnection(channel);
        await using var runtime = new SshSessionRuntime(
            CreateHost(),
            CreateFactory(connection),
            new FakeSshConnectionInteraction());
        var pane = (await runtime.StartAsync(new PtySize(100, 40), CancellationToken.None)).Single();

        await runtime.ClosePaneAsync(pane.Id);

        Assert.AreEqual(SshSessionState.Closed, runtime.State);
        Assert.AreEqual(0, runtime.Panes.Count);
        Assert.IsTrue(channel.IsDisposed);
        Assert.IsTrue(connection.IsDisposed);
        Assert.AreEqual(SshSessionState.Closed, Drain(runtime.Changes).Last().State);
    }

    [TestMethod]
    public async Task ClosePaneAsync_LastPaneDisposesConnectionBeforeTerminal()
    {
        var disposalOrder = new List<string>();
        var channel = new FakeSshTerminalChannel
        {
            Dispose = () =>
            {
                disposalOrder.Add("terminal");
                return ValueTask.CompletedTask;
            }
        };
        var connection = CreateConnection(channel);
        connection.Dispose = () =>
        {
            disposalOrder.Add("connection");
            return ValueTask.CompletedTask;
        };
        await using var runtime = new SshSessionRuntime(
            CreateHost(),
            CreateFactory(connection),
            new FakeSshConnectionInteraction());
        var pane = (await runtime.StartAsync(new PtySize(100, 40), CancellationToken.None)).Single();

        await runtime.ClosePaneAsync(pane.Id);

        CollectionAssert.AreEqual(
            new[] { "connection", "terminal" },
            disposalOrder);
    }

    [TestMethod]
    public async Task ClosePaneAsync_LastPaneAfterDisconnectClosesSession()
    {
        var channel = new FakeSshTerminalChannel();
        var connection = CreateConnection(channel);
        await using var runtime = new SshSessionRuntime(
            CreateHost(),
            CreateFactory(connection),
            new FakeSshConnectionInteraction());
        var pane = (await runtime.StartAsync(new PtySize(100, 40), CancellationToken.None)).Single();
        await runtime.DisconnectAsync();
        Assert.AreEqual(SshSessionState.Disconnected, runtime.State);
        Assert.AreEqual(0, runtime.Panes.Count);

        await runtime.ClosePaneAsync(pane.Id);

        Assert.AreEqual(SshSessionState.Closed, runtime.State);
        var changes = Drain(runtime.Changes);
        Assert.AreEqual(SshSessionState.Closed, changes.Last().State);
        Assert.IsTrue(runtime.Changes.Completion.IsCompleted);
    }

    [TestMethod]
    public async Task ClosePaneAsync_LastPaneAfterFailedReconnectClosesSession()
    {
        var initialConnection = CreateConnection(new FakeSshTerminalChannel());
        var failedConnection = new FakeSshSessionConnection
        {
            OpenTerminal = static (_, _) =>
                throw new HostConnectionException(
                    HostConnectionError.Protocol,
                    "Terminal creation failed.")
        };
        var connections = new Queue<FakeSshSessionConnection>(
            new[] { initialConnection, failedConnection });
        var factory = new FakeSshConnectionFactory
        {
            Connect = (_, _, _, _) =>
                ValueTask.FromResult<ISshSessionConnection>(connections.Dequeue())
        };
        await using var runtime = new SshSessionRuntime(
            CreateHost(),
            factory,
            new FakeSshConnectionInteraction());
        var pane = (await runtime.StartAsync(new PtySize(100, 40), CancellationToken.None)).Single();
        await Assert.ThrowsExactlyAsync<HostConnectionException>(
            async () => await runtime.ReconnectAsync(CancellationToken.None));
        Assert.AreEqual(SshSessionState.Failed, runtime.State);
        Assert.AreEqual(0, runtime.Panes.Count);

        await runtime.ClosePaneAsync(pane.Id);

        Assert.AreEqual(SshSessionState.Closed, runtime.State);
        var changes = Drain(runtime.Changes);
        Assert.AreEqual(SshSessionState.Closed, changes.Last().State);
        Assert.IsTrue(runtime.Changes.Completion.IsCompleted);
    }

    [TestMethod]
    public async Task DisconnectAsync_RetainsLayoutAndReconnectUsesNewConnection()
    {
        var firstChannel = new FakeSshTerminalChannel();
        var secondChannel = new FakeSshTerminalChannel();
        var firstConnection = CreateConnection(firstChannel);
        var secondConnection = CreateConnection(secondChannel);
        var connections = new Queue<FakeSshSessionConnection>(
            new[] { firstConnection, secondConnection });
        var factory = new FakeSshConnectionFactory
        {
            Connect = (_, _, _, _) =>
                ValueTask.FromResult<ISshSessionConnection>(connections.Dequeue())
        };
        await using var runtime = new SshSessionRuntime(
            CreateHost(),
            factory,
            new FakeSshConnectionInteraction());
        var pane = (await runtime.StartAsync(new PtySize(100, 40), CancellationToken.None)).Single();
        pane.Resize(new PtySize(120, 48));

        await runtime.DisconnectAsync();

        Assert.AreEqual(SshSessionState.Disconnected, runtime.State);
        Assert.AreEqual(0, runtime.Panes.Count);
        Assert.IsTrue(firstConnection.IsDisposed);
        Assert.IsTrue(firstChannel.IsDisposed);
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(
            async () => await pane.WriteAsync(new byte[] { 1 }, CancellationToken.None));

        var reconnected = await runtime.ReconnectAsync(CancellationToken.None);

        Assert.AreEqual(SshSessionState.Connected, runtime.State);
        Assert.AreEqual(2, runtime.Generation);
        Assert.AreEqual(pane.Id, reconnected.Single().Id);
        Assert.AreEqual(new PtySize(120, 48), secondConnection.OpenSizes.Single());
    }

    [TestMethod]
    public async Task StartAsync_CancellationReclaimsConnectionThatArrivesLate()
    {
        var lateConnection = CreateConnection(new FakeSshTerminalChannel());
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new FakeSshConnectionFactory
        {
            Connect = async (_, _, _, _) =>
            {
                entered.TrySetResult();
                await release.Task.ConfigureAwait(false);
                return lateConnection;
            }
        };
        await using var runtime = new SshSessionRuntime(
            CreateHost(),
            factory,
            new FakeSshConnectionInteraction());
        using var cancellation = new CancellationTokenSource();

        var startTask = runtime.StartAsync(new PtySize(100, 40), cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        release.TrySetResult();

        await Assert.ThrowsAsync<OperationCanceledException>(
            async () => await startTask);
        Assert.AreEqual(SshSessionState.Canceled, runtime.State);
        Assert.AreEqual(0, runtime.Panes.Count);
        Assert.IsTrue(lateConnection.IsDisposed);
        Assert.AreEqual(SshSessionState.Canceled, Drain(runtime.Changes).Last().State);
    }

    [TestMethod]
    public async Task StartAsync_CancellationAfterTerminalOpenDisposesPreparedResources()
    {
        using var cancellation = new CancellationTokenSource();
        var channel = new FakeSshTerminalChannel();
        var connection = new FakeSshSessionConnection
        {
            OpenTerminal = (_, _) =>
            {
                cancellation.Cancel();
                return ValueTask.FromResult<ISshTerminalChannel>(channel);
            }
        };
        await using var runtime = new SshSessionRuntime(
            CreateHost(),
            CreateFactory(connection),
            new FakeSshConnectionInteraction());

        await Assert.ThrowsAsync<OperationCanceledException>(
            async () => await runtime.StartAsync(new PtySize(100, 40), cancellation.Token));

        Assert.AreEqual(SshSessionState.Canceled, runtime.State);
        Assert.AreEqual(0, runtime.Panes.Count);
        Assert.IsTrue(channel.IsDisposed);
        Assert.IsTrue(connection.IsDisposed);
    }

    [TestMethod]
    public async Task DisposeAsync_SlowTerminalOpenIsInterruptedAndAllDisposeCallsAwaitCleanup()
    {
        var openEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposeRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var channel = new FakeSshTerminalChannel();
        var connection = new FakeSshSessionConnection
        {
            OpenTerminal = async (_, _) =>
            {
                openEntered.TrySetResult();
                await disposeStarted.Task.ConfigureAwait(false);
                return (ISshTerminalChannel)channel;
            },
            Dispose = async () =>
            {
                disposeStarted.TrySetResult();
                await disposeRelease.Task.ConfigureAwait(false);
            }
        };
        await using var runtime = new SshSessionRuntime(
            CreateHost(),
            CreateFactory(connection),
            new FakeSshConnectionInteraction());

        var startTask = runtime.StartAsync(new PtySize(100, 40), CancellationToken.None);
        await openEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        try
        {
            var firstDispose = runtime.DisposeAsync().AsTask();
            await disposeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var secondDispose = runtime.DisposeAsync().AsTask();

            Assert.IsFalse(firstDispose.IsCompleted);
            Assert.IsFalse(secondDispose.IsCompleted);

            disposeRelease.TrySetResult();
            await Task.WhenAll(firstDispose, secondDispose).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(SshSessionState.Closed, runtime.State);
            Assert.IsTrue(connection.IsDisposed);
            Assert.IsTrue(channel.IsDisposed);
        }
        finally
        {
            disposeRelease.TrySetResult();
        }

        await Assert.ThrowsAsync<OperationCanceledException>(
            async () => await startTask);
    }

    [TestMethod]
    public async Task DisposeAsync_PreemptsReconnectAndWaitsForLifecycleDrain()
    {
        var initialChannel = new FakeSshTerminalChannel();
        var initialConnection = CreateConnection(initialChannel);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connectionCount = 0;
        var factory = new FakeSshConnectionFactory
        {
            Connect = async (_, _, _, cancellationToken) =>
            {
                if (Interlocked.Increment(ref connectionCount) == 1)
                {
                    return initialConnection;
                }

                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
                throw new InvalidOperationException("The reconnect delay completed unexpectedly.");
            }
        };
        await using var runtime = new SshSessionRuntime(
            CreateHost(),
            factory,
            new FakeSshConnectionInteraction());
        _ = await runtime.StartAsync(new PtySize(100, 40), CancellationToken.None);
        var reconnectTask = runtime.ReconnectAsync(CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await runtime.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.AreEqual(SshSessionState.Closed, runtime.State);
        Assert.IsTrue(initialConnection.IsDisposed);
        Assert.IsTrue(initialChannel.IsDisposed);
        await Assert.ThrowsAsync<OperationCanceledException>(
            async () => await reconnectTask);
    }

    [TestMethod]
    public async Task ClosePaneAsync_DuringReportedReconnectPhaseFreezesKnownPaneAndIgnoresUnknown()
    {
        var initialChannel = new FakeSshTerminalChannel();
        var reconnectChannel = new FakeSshTerminalChannel();
        var initialConnection = CreateConnection(initialChannel);
        var reconnectConnection = CreateConnection(reconnectChannel);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connectionCount = 0;
        var factory = new FakeSshConnectionFactory
        {
            Connect = async (_, _, progress, _) =>
            {
                if (Interlocked.Increment(ref connectionCount) == 1)
                {
                    return initialConnection;
                }

                progress?.Report(SshConnectionPhase.EstablishingTransport);
                progress?.Report(SshConnectionPhase.Authenticating);
                entered.TrySetResult();
                await release.Task.ConfigureAwait(false);
                return reconnectConnection;
            }
        };
        await using var runtime = new SshSessionRuntime(
            CreateHost(),
            factory,
            new FakeSshConnectionInteraction());
        var pane = (await runtime.StartAsync(new PtySize(100, 40), CancellationToken.None)).Single();

        var reconnectTask = runtime.ReconnectAsync(CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(SshSessionState.Authenticating, runtime.State);

        try
        {
            await runtime.ClosePaneAsync(Guid.NewGuid());
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                async () => await runtime.ClosePaneAsync(pane.Id));
        }
        finally
        {
            release.TrySetResult();
        }

        var reconnected = await reconnectTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.AreEqual(SshSessionState.Connected, runtime.State);
        Assert.AreEqual(pane.Id, reconnected.Single().Id);
        Assert.IsTrue(initialChannel.IsDisposed);
        Assert.IsFalse(reconnectChannel.IsDisposed);
        Assert.IsFalse(reconnectConnection.IsDisposed);
        Assert.AreEqual(1, runtime.Panes.Count);
    }

    [TestMethod]
    public async Task DisposeAsync_PendingReconnectConnectionAwaitsAllCleanup()
    {
        var initialChannel = new FakeSshTerminalChannel();
        var reconnectChannel = new FakeSshTerminalChannel();
        var initialConnection = CreateConnection(initialChannel);
        var connectionDisposeStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var connectionDisposeRelease = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var pendingOpenEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var returnReconnectConnection = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var reconnectConnection = new FakeSshSessionConnection
        {
            OpenTerminal = async (_, _) =>
            {
                pendingOpenEntered.TrySetResult();
                await connectionDisposeStarted.Task.ConfigureAwait(false);
                return reconnectChannel;
            },
            Dispose = async () =>
            {
                connectionDisposeStarted.TrySetResult();
                await connectionDisposeRelease.Task.ConfigureAwait(false);
            }
        };
        var connectionCount = 0;
        var factory = new FakeSshConnectionFactory
        {
            Connect = async (_, _, _, _) =>
            {
                if (Interlocked.Increment(ref connectionCount) == 1)
                {
                    return initialConnection;
                }

                await returnReconnectConnection.Task.ConfigureAwait(false);
                return reconnectConnection;
            }
        };
        await using var runtime = new SshSessionRuntime(
            CreateHost(),
            factory,
            new FakeSshConnectionInteraction());
        _ = await runtime.StartAsync(new PtySize(100, 40), CancellationToken.None);

        var reconnectTask = runtime.ReconnectAsync(CancellationToken.None);
        returnReconnectConnection.TrySetResult();
        await pendingOpenEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        try
        {
            var firstDispose = runtime.DisposeAsync().AsTask();
            await connectionDisposeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var secondDispose = runtime.DisposeAsync().AsTask();

            Assert.IsFalse(firstDispose.IsCompleted);
            Assert.IsFalse(secondDispose.IsCompleted);

            connectionDisposeRelease.TrySetResult();
            await Task.WhenAll(firstDispose, secondDispose).WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            connectionDisposeRelease.TrySetResult();
        }

        Assert.AreEqual(SshSessionState.Closed, runtime.State);
        Assert.IsTrue(initialConnection.IsDisposed);
        Assert.IsTrue(initialChannel.IsDisposed);
        Assert.IsTrue(reconnectConnection.IsDisposed);
        Assert.IsTrue(reconnectChannel.IsDisposed);
        await Assert.ThrowsAsync<OperationCanceledException>(
            async () => await reconnectTask);
    }

    [TestMethod]
    public async Task DisposeAsync_SlowSecondPaneOpenWaitsForLifecycleDrain()
    {
        var openEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var disposeStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var disposeRelease = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var firstChannel = new FakeSshTerminalChannel();
        var secondChannel = new FakeSshTerminalChannel();
        var openCount = 0;
        var connection = new FakeSshSessionConnection
        {
            OpenTerminal = async (_, _) =>
            {
                if (Interlocked.Increment(ref openCount) == 1)
                {
                    return firstChannel;
                }

                openEntered.TrySetResult();
                await disposeStarted.Task.ConfigureAwait(false);
                return secondChannel;
            },
            Dispose = async () =>
            {
                disposeStarted.TrySetResult();
                await disposeRelease.Task.ConfigureAwait(false);
            }
        };
        await using var runtime = new SshSessionRuntime(
            CreateHost(),
            CreateFactory(connection),
            new FakeSshConnectionInteraction());
        _ = await runtime.StartAsync(new PtySize(100, 40), CancellationToken.None);

        var openTask = runtime.OpenPaneAsync(new PtySize(80, 24), CancellationToken.None);
        await openEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        try
        {
            var firstDispose = runtime.DisposeAsync().AsTask();
            await disposeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var secondDispose = runtime.DisposeAsync().AsTask();

            Assert.IsFalse(firstDispose.IsCompleted);
            Assert.IsFalse(secondDispose.IsCompleted);

            disposeRelease.TrySetResult();
            await Task.WhenAll(firstDispose, secondDispose).WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            disposeRelease.TrySetResult();
        }

        Assert.AreEqual(SshSessionState.Closed, runtime.State);
        Assert.IsTrue(connection.IsDisposed);
        Assert.IsTrue(firstChannel.IsDisposed);
        Assert.IsTrue(secondChannel.IsDisposed);
        await Assert.ThrowsAsync<OperationCanceledException>(
            async () => await openTask);
    }

    private static FakeSshConnectionFactory CreateFactory(FakeSshSessionConnection connection)
    {
        return new FakeSshConnectionFactory
        {
            Connect = (_, _, _, _) =>
                ValueTask.FromResult<ISshSessionConnection>(connection)
        };
    }

    private static FakeSshSessionConnection CreateConnection(
        params FakeSshTerminalChannel[] channels)
    {
        var pending = new Queue<FakeSshTerminalChannel>(channels);
        return new FakeSshSessionConnection
        {
            OpenTerminal = (_, _) =>
                ValueTask.FromResult<ISshTerminalChannel>(pending.Dequeue())
        };
    }

    private static HostProfile CreateHost()
    {
        return new HostProfile
        {
            Id = Guid.NewGuid(),
            Name = "Test host",
            Address = "host.example.com",
            Port = 22,
            Username = "operator",
            Protocol = ConnectionProtocol.Ssh,
            Revision = 1
        };
    }

    private static List<SshSessionChange> Drain(ChannelReader<SshSessionChange> reader)
    {
        var changes = new List<SshSessionChange>();
        while (reader.TryRead(out var change))
        {
            changes.Add(change);
        }

        return changes;
    }
}
