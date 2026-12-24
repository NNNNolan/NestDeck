using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Connections;
using NestDeck.Core.Hosts;
using NestDeck.Services.Sessions;
using NestDeck.Services.Tests.Fakes;
using NestDeck.Ssh;

namespace NestDeck.Services.Tests.Sessions;

[TestClass]
public sealed class SshSessionRuntimeDockerTests
{
    private const string RunningContainerId =
        "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string StoppedContainerId =
        "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";

    [TestMethod]
    public void DockerOverview_ValidatesStatisticsAndProjectsResources()
    {
        var usage = SshDockerOverview.Parse(DockerOverviewKind.Usage,
            Success($"{RunningContainerId}|8.25%|256KiB / 1.5GiB\n"));
        Assert.AreEqual(SshDockerListStatus.Available, usage.Status);
        Assert.AreEqual(new DockerUsage(8.25, 0.25, 1536), usage.Usage[RunningContainerId]);
        var malformed = SshDockerOverview.Parse(DockerOverviewKind.Usage,
            Success($"{RunningContainerId}|NaN%|0B / 0B\n"));
        Assert.AreEqual(SshDockerListStatus.MalformedOutput, malformed.Status);
        Assert.AreEqual(0, malformed.Usage.Count);
        var volumes = SshDockerOverview.Parse(DockerOverviewKind.Volumes, Success("data|local|local\n"));
        Assert.AreEqual(new DockerResource("data", "local", "local"), volumes.Resources.Single());
    }

    [TestMethod]
    public async Task ListDockerContainersAsync_ParsesProjectedRowsOnCurrentConnection()
    {
        var actions = new List<SshFixedAction>();
        var connection = CreateDockerConnection((action, _) =>
        {
            actions.Add(action);
            return ValueTask.FromResult(Success(DockerRows));
        });
        var connectionCount = 0;
        var factory = new FakeSshConnectionFactory
        {
            Connect = (_, _, _, _) =>
            {
                Interlocked.Increment(ref connectionCount);
                return ValueTask.FromResult<ISshSessionConnection>(connection);
            }
        };
        await using var runtime = new SshSessionRuntime(
            CreateHost(),
            factory,
            new FakeSshConnectionInteraction());
        _ = await runtime.StartAsync(new PtySize(100, 40), CancellationToken.None);

        var result = await runtime.ListDockerContainersAsync(
            runtime.Generation,
            CancellationToken.None);

        Assert.AreEqual(1, connectionCount);
        Assert.AreEqual(1, connection.OpenSizes.Count);
        CollectionAssert.AreEqual(
            new[] { SshFixedAction.ListContainers },
            actions);
        Assert.AreEqual(runtime.Id, result.SessionId);
        Assert.AreEqual(1, result.Generation);
        Assert.AreEqual(SshDockerListStatus.Available, result.Status);
        Assert.AreEqual(2, result.Containers.Count);

        var running = result.Containers[0];
        Assert.AreEqual(RunningContainerId, running.Id);
        Assert.AreEqual("web", running.Name);
        Assert.AreEqual("running", running.State);
        Assert.AreEqual("nginx:1.27", running.Image);
        Assert.AreEqual("0.0.0.0:8080->80/tcp", running.Ports);
        Assert.IsTrue(running.IsRunning);

        var stopped = result.Containers[1];
        Assert.AreEqual(StoppedContainerId, stopped.Id);
        Assert.AreEqual("batch", stopped.Name);
        Assert.AreEqual("exited", stopped.State);
        Assert.AreEqual("alpine:3.20", stopped.Image);
        Assert.AreEqual(string.Empty, stopped.Ports);
        Assert.IsFalse(stopped.IsRunning);
    }

    [TestMethod]
    public async Task OpenDockerTerminal_UsesFullRunningIdAndKeepsHostPty()
    {
        var hostChannel = new FakeMonitorTerminalChannel();
        var containerChannel = new FakeMonitorTerminalChannel();
        var connection = CreateDockerConnection((_, _) => ValueTask.FromResult(Success(DockerRows)));
        connection.OpenTerminal = (_, _) => ValueTask.FromResult<ISshTerminalChannel>(hostChannel);
        var requests = new List<(string Id, PtySize Size)>();
        connection.OpenDockerTerminal = (containerId, size, _) =>
        {
            requests.Add((containerId, size));
            return ValueTask.FromResult<ISshTerminalChannel>(containerChannel);
        };
        await using var runtime = new SshSessionRuntime(
            CreateHost(), CreateFactory(connection), new FakeSshConnectionInteraction());
        var hostPane = (await runtime.StartAsync(new PtySize(120, 32), default)).Single();
        var generation = runtime.Generation;
        var size = new PtySize(84, 21);

        await Assert.ThrowsExactlyAsync<ArgumentException>(async () =>
            await runtime.OpenDockerTerminalAsync(generation, "0123456789abcdef", size, default));
        await Assert.ThrowsExactlyAsync<SshDockerContainerNotRunningException>(async () =>
            await runtime.OpenDockerTerminalAsync(generation, StoppedContainerId, size, default));
        Assert.AreEqual(0, requests.Count);

        await using (var terminal = await runtime.OpenDockerTerminalAsync(generation, RunningContainerId, size, default))
        {
            Assert.AreSame(containerChannel, terminal);
            Assert.AreEqual((RunningContainerId, size), requests.Single());
            Assert.AreSame(hostPane, runtime.Panes.Single());
        }

        Assert.IsTrue(containerChannel.IsDisposed);
        Assert.IsFalse(hostChannel.IsDisposed);
        await hostPane.WriteAsync(new byte[] { 65 }, default);
    }

    [TestMethod]
    public async Task OpenDockerTerminal_DisposesChannelReturnedAfterCancellation()
    {
        var connection = CreateDockerConnection((_, _) => ValueTask.FromResult(Success(DockerRows)));
        var opening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<ISshTerminalChannel>(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.OpenDockerTerminal = (_, _, _) =>
        {
            opening.TrySetResult();
            return new ValueTask<ISshTerminalChannel>(release.Task);
        };
        await using var runtime = new SshSessionRuntime(
            CreateHost(), CreateFactory(connection), new FakeSshConnectionInteraction());
        _ = await runtime.StartAsync(new PtySize(), default);
        using var cancellation = new CancellationTokenSource();
        var pending = runtime.OpenDockerTerminalAsync(runtime.Generation, RunningContainerId, new PtySize(), cancellation.Token);
        await opening.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        var lateChannel = new FakeMonitorTerminalChannel();
        release.TrySetResult(lateChannel);

        await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () => await pending);
        Assert.IsTrue(lateChannel.IsDisposed);
        Assert.AreEqual(SshSessionState.Connected, runtime.State);
    }

    [TestMethod]
    public async Task ListDockerContainersAsync_OnlyEmptyStdoutReturnsEmptySuccess()
    {
        var empty = await ExecuteAsync(Success(string.Empty));
        Assert.AreEqual(SshDockerListStatus.Available, empty.Status);
        Assert.AreEqual(0, empty.Containers.Count);
    }

    [TestMethod]
    public async Task ListDockerContainersAsync_RejectsIncompleteOrAmbiguousOutput()
    {
        var commands = new[]
        {
            new SshCommandResult(0, DockerRows, string.Empty, null, true),
            new SshCommandResult(0, "not-json\n", string.Empty, null, false),
            new SshCommandResult(0, "\n", string.Empty, null, false),
            new SshCommandResult(0, "{\"Id\":\"missing-fields\"}\n", string.Empty, null, false),
            new SshCommandResult(0, DuplicateRows, string.Empty, null, false),
            new SshCommandResult(0, DuplicateKeyRow, string.Empty, null, false),
            new SshCommandResult(0, InvalidIdRow, string.Empty, null, false),
            new SshCommandResult(0, UppercaseIdRow, string.Empty, null, false),
            new SshCommandResult(0, ExtraFieldRow, string.Empty, null, false),
        };

        foreach (var command in commands)
        {
            var result = await ExecuteAsync(command);

            Assert.AreEqual(SshDockerListStatus.MalformedOutput, result.Status);
            Assert.AreEqual(0, result.Containers.Count);
        }
    }

    [TestMethod]
    public async Task ListDockerContainersAsync_ClassifiesDockerCommandFailures()
    {
        var cases = new[]
        {
            (
                new SshCommandResult(
                    127,
                    string.Empty,
                    "bash: line 1: docker: command not found\n",
                    null,
                    false),
                SshDockerListStatus.DockerUnavailable),
            (
                new SshCommandResult(
                    1,
                    string.Empty,
                    "permission denied while trying to connect to the Docker daemon socket\n",
                    null,
                    false),
                SshDockerListStatus.PermissionDenied),
            (
                new SshCommandResult(
                    1,
                    string.Empty,
                    "unexpected failure\n",
                    null,
                    false),
                SshDockerListStatus.Failed),
        };

        foreach (var (command, expected) in cases)
        {
            var result = await ExecuteAsync(command);

            Assert.AreEqual(expected, result.Status);
            Assert.AreEqual(0, result.Containers.Count);
        }
    }

    [TestMethod]
    public async Task ListDockerContainersAsync_MapsCommandTimeoutWithoutThrowing()
    {
        var result = await ExecuteAsync((_, _) =>
            ValueTask.FromException<SshCommandResult>(
                new HostConnectionException(
                    HostConnectionError.Timeout,
                    "The test command timed out.")));

        Assert.AreEqual(SshDockerListStatus.TimedOut, result.Status);
        Assert.AreEqual(0, result.Containers.Count);
    }

    [TestMethod]
    [Timeout(5000)]
    public async Task ListDockerContainersAsync_SuccessAfterTimeoutReturnsNoRows()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var entered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<SshCommandResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = CreateDockerConnection(async (_, _) =>
        {
            entered.TrySetResult();
            return await release.Task.ConfigureAwait(false);
        });
        await using var runtime = new SshSessionRuntime(
            CreateHost(),
            CreateFactory(connection),
            new FakeSshConnectionInteraction(),
            TimeSpan.FromMilliseconds(50));
        _ = await runtime.StartAsync(new PtySize(100, 40), timeout.Token);

        var list = runtime.ListDockerContainersAsync(
            runtime.Generation,
            timeout.Token);
        await entered.Task.WaitAsync(timeout.Token);
        await Task.Delay(TimeSpan.FromMilliseconds(150), timeout.Token);
        release.TrySetResult(Success(DockerRows));

        var result = await list.WaitAsync(timeout.Token);

        Assert.AreEqual(SshDockerListStatus.TimedOut, result.Status);
        Assert.AreEqual(0, result.Containers.Count);
    }

    [TestMethod]
    public async Task ListDockerContainersAsync_CallerCancellationThrowsAndLeavesSessionConnected()
    {
        var entered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = CreateDockerConnection(async (_, cancellationToken) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken)
                .ConfigureAwait(false);
            throw new InvalidOperationException("The test delay completed unexpectedly.");
        });
        await using var runtime = new SshSessionRuntime(
            CreateHost(),
            CreateFactory(connection),
            new FakeSshConnectionInteraction());
        _ = await runtime.StartAsync(new PtySize(100, 40), CancellationToken.None);
        using var cancellation = new CancellationTokenSource();

        var list = runtime.ListDockerContainersAsync(
            runtime.Generation,
            cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(
            async () => await list);
        Assert.AreEqual(SshSessionState.Connected, runtime.State);
    }

    [TestMethod]
    public async Task ListDockerContainersAsync_WithoutFixedCommandsReturnsUnsupported()
    {
        var connection = new FakeSshSessionConnection
        {
            OpenTerminal = (_, _) =>
                ValueTask.FromResult<ISshTerminalChannel>(
                    new FakeMonitorTerminalChannel())
        };
        await using var runtime = new SshSessionRuntime(
            CreateHost(),
            CreateFactory(connection),
            new FakeSshConnectionInteraction());
        _ = await runtime.StartAsync(new PtySize(100, 40), CancellationToken.None);

        var result = await runtime.ListDockerContainersAsync(
            runtime.Generation,
            CancellationToken.None);

        Assert.AreEqual(SshDockerListStatus.Unsupported, result.Status);
        Assert.AreEqual(0, result.Containers.Count);
    }

    [TestMethod]
    public async Task ListDockerContainersAsync_StaleGenerationRunsNoCommand()
    {
        var commandCount = 0;
        var connection = CreateDockerConnection((_, _) =>
        {
            Interlocked.Increment(ref commandCount);
            return ValueTask.FromResult(Success(DockerRows));
        });
        await using var runtime = new SshSessionRuntime(
            CreateHost(),
            CreateFactory(connection),
            new FakeSshConnectionInteraction());
        _ = await runtime.StartAsync(new PtySize(100, 40), CancellationToken.None);

        var result = await runtime.ListDockerContainersAsync(
            runtime.Generation - 1,
            CancellationToken.None);

        Assert.AreEqual(SshDockerListStatus.SessionUnavailable, result.Status);
        Assert.AreEqual(0, result.Containers.Count);
        Assert.AreEqual(0, commandCount);
    }

    [TestMethod]
    public async Task ReconnectAsync_CancelsInFlightDockerListAndBindsNextListToNewGeneration()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var firstEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var firstRelease = new TaskCompletionSource<SshCommandResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var first = CreateDockerConnection(async (_, _) =>
        {
            firstEntered.TrySetResult();
            return await firstRelease.Task.ConfigureAwait(false);
        });
        var second = CreateDockerConnection((_, _) =>
            ValueTask.FromResult(Success(DockerRows)));
        var connections = new Queue<FakeMonitorSshSessionConnection>(
            [first, second]);
        var factory = new FakeSshConnectionFactory
        {
            Connect = (_, _, _, _) =>
                ValueTask.FromResult<ISshSessionConnection>(connections.Dequeue())
        };
        await using var runtime = new SshSessionRuntime(
            CreateHost(),
            factory,
            new FakeSshConnectionInteraction());
        _ = await runtime.StartAsync(new PtySize(100, 40), CancellationToken.None);

        var firstList = runtime.ListDockerContainersAsync(
            runtime.Generation,
            CancellationToken.None);
        await firstEntered.Task.WaitAsync(timeout.Token);
        var reconnected = await runtime.ReconnectAsync(timeout.Token);
        firstRelease.TrySetResult(
            new SshCommandResult(
                1,
                string.Empty,
                "unexpected failure\n",
                null,
                false));

        var stale = await firstList.WaitAsync(timeout.Token);
        Assert.AreEqual(SshDockerListStatus.SessionUnavailable, stale.Status);
        Assert.AreEqual(0, stale.Containers.Count);
        Assert.AreEqual(2, reconnected.Single().Generation);

        var current = await runtime.ListDockerContainersAsync(
            reconnected.Single().Generation,
            timeout.Token);
        Assert.AreEqual(SshDockerListStatus.Available, current.Status);
        Assert.AreEqual(2, current.Containers.Count);
        Assert.AreEqual(2, current.Generation);
    }

    [TestMethod]
    public async Task GetDockerContainerDetailsAsync_ProjectsOnlyDetailFields()
    {
        var commands = new List<(SshDockerCommand Command, string Id)>();
        var connection = CreateDockerConnection(
            (_, _) => ValueTask.FromResult(Success(DockerRows)),
            (command, id, _) =>
            {
                commands.Add((command, id));
                return ValueTask.FromResult(Success(DetailsJson));
            });
        await using var runtime = new SshSessionRuntime(
            CreateHost(),
            CreateFactory(connection),
            new FakeSshConnectionInteraction());
        _ = await runtime.StartAsync(new PtySize(100, 40), CancellationToken.None);

        var result = await runtime.GetDockerContainerDetailsAsync(
            runtime.Generation,
            RunningContainerId,
            CancellationToken.None);

        Assert.AreEqual(SshDockerReadStatus.Available, result.Status);
        Assert.AreEqual(runtime.Id, result.SessionId);
        Assert.AreEqual(1, result.Generation);
        Assert.AreEqual(RunningContainerId, result.ContainerId);
        Assert.IsNotNull(result.Details);
        Assert.AreEqual(string.Empty, result.Details.User);
        Assert.AreEqual(2, result.Details.RestartCount);
        Assert.AreEqual(string.Empty, result.Details.WorkingDirectory);
        CollectionAssert.AreEqual(
            new[] { "web-data → /usr/share/nginx/html" },
            result.Details.Mounts.ToArray());
        CollectionAssert.AreEqual(
            new[] { (SshDockerCommand.Inspect, RunningContainerId) },
            commands);
    }

    [TestMethod]
    public async Task GetDockerContainerDetailsAsync_ContainerMissingHasNoDetails()
    {
        var connection = CreateDockerConnection(
            (_, _) => ValueTask.FromResult(Success(DockerRows)),
            (_, _, _) => ValueTask.FromResult(
                new SshCommandResult(
                    1,
                    string.Empty,
                    $"Error: No such object: {RunningContainerId}\n",
                    null,
                    false)));
        await using var runtime = new SshSessionRuntime(
            CreateHost(),
            CreateFactory(connection),
            new FakeSshConnectionInteraction());
        _ = await runtime.StartAsync(new PtySize(100, 40), CancellationToken.None);

        var result = await runtime.GetDockerContainerDetailsAsync(
            runtime.Generation,
            RunningContainerId,
            CancellationToken.None);

        Assert.AreEqual(SshDockerReadStatus.ContainerMissing, result.Status);
        Assert.IsNull(result.Details);
    }

    [TestMethod]
    public async Task GetDockerContainerDetailsAsync_RejectsMismatchedId()
    {
        var connection = CreateDockerConnection(
            (_, _) => ValueTask.FromResult(Success(DockerRows)),
            (_, _, _) => ValueTask.FromResult(
                Success(DetailsJson.Replace(
                    RunningContainerId,
                    StoppedContainerId,
                    StringComparison.Ordinal))));
        await using var runtime = new SshSessionRuntime(
            CreateHost(),
            CreateFactory(connection),
            new FakeSshConnectionInteraction());
        _ = await runtime.StartAsync(new PtySize(100, 40), CancellationToken.None);

        var result = await runtime.GetDockerContainerDetailsAsync(
            runtime.Generation,
            RunningContainerId,
            CancellationToken.None);

        Assert.AreEqual(SshDockerReadStatus.MalformedOutput, result.Status);
        Assert.IsNull(result.Details);
    }

    [TestMethod]
    public async Task GetDockerContainerDetailsAsync_RejectsInvalidFields()
    {
        var invalidOutputs = new[]
        {
            DetailsJson.Replace(
                $"\"Id\":\"{RunningContainerId}\",",
                $"\"Id\":\"{StoppedContainerId}\"," +
                $"\"Id\":\"{RunningContainerId}\",",
                StringComparison.Ordinal),
            DetailsJson[..^1] + ",\"Command\":\"ignored\"}",
            DetailsJson.Replace(
                "\"Destination\":\"/usr/share/nginx/html\"",
                "\"Destination\":\"/usr/share/nginx/html\"," +
                "\"Source\":\"/forbidden\"",
                StringComparison.Ordinal),
            DetailsJson.Replace(
                "\"Name\":\"web-data\"",
                "\"Name\":\"web-data\",\"Name\":\"again\"",
                StringComparison.Ordinal),
            DetailsJson.Replace(
                "\"User\":\"\",",
                string.Empty,
                StringComparison.Ordinal),
            DetailsJson.Replace(
                "\"User\":\"\",",
                "\"User\":\"\\ud800\",",
                StringComparison.Ordinal),
        };
        var responses = new Queue<SshCommandResult>(
            invalidOutputs.Select(Success));
        var connection = CreateDockerConnection(
            (_, _) => ValueTask.FromResult(Success(DockerRows)),
            (_, _, _) => ValueTask.FromResult(responses.Dequeue()));
        await using var runtime = new SshSessionRuntime(
            CreateHost(),
            CreateFactory(connection),
            new FakeSshConnectionInteraction());
        _ = await runtime.StartAsync(new PtySize(100, 40), CancellationToken.None);

        foreach (var _ in invalidOutputs)
        {
            var result = await runtime.GetDockerContainerDetailsAsync(
                runtime.Generation,
                RunningContainerId,
                CancellationToken.None);

            Assert.AreEqual(
                SshDockerReadStatus.MalformedOutput,
                result.Status);
            Assert.IsNull(result.Details);
        }
    }

    [TestMethod]
    public async Task GetDockerContainerDetailsAsync_InvalidIdRunsNoCommand()
    {
        var commandCount = 0;
        var connection = CreateDockerConnection(
            (_, _) => ValueTask.FromResult(Success(DockerRows)),
            (_, _, _) =>
            {
                Interlocked.Increment(ref commandCount);
                return ValueTask.FromResult(Success(DetailsJson));
            });
        await using var runtime = new SshSessionRuntime(
            CreateHost(),
            CreateFactory(connection),
            new FakeSshConnectionInteraction());
        _ = await runtime.StartAsync(new PtySize(100, 40), CancellationToken.None);

        await Assert.ThrowsExactlyAsync<ArgumentException>(
            async () => await runtime.GetDockerContainerDetailsAsync(
                runtime.Generation,
                "web\nrm -rf /",
                CancellationToken.None));

        Assert.AreEqual(0, commandCount);
        Assert.AreEqual(SshSessionState.Connected, runtime.State);
    }

    [TestMethod]
    public async Task GetDockerContainerLogsAsync_ReturnsBoundedContentAndEmptySuccess()
    {
        var responses = new Queue<SshCommandResult>(
        [
            new SshCommandResult(
                0,
                "\u001b[32mready\u001b[0m\n",
                "stderr\u001b[2K\n",
                null,
                true),
            Success(string.Empty),
        ]);
        var connection = CreateDockerConnection(
            (_, _) => ValueTask.FromResult(Success(DockerRows)),
            (command, id, _) =>
            {
                Assert.AreEqual(SshDockerCommand.Logs, command);
                Assert.AreEqual(RunningContainerId, id);
                return ValueTask.FromResult(responses.Dequeue());
            });
        await using var runtime = new SshSessionRuntime(
            CreateHost(),
            CreateFactory(connection),
            new FakeSshConnectionInteraction());
        _ = await runtime.StartAsync(new PtySize(100, 40), CancellationToken.None);

        var truncated = await runtime.GetDockerContainerLogsAsync(
            runtime.Generation,
            RunningContainerId,
            CancellationToken.None);
        var empty = await runtime.GetDockerContainerLogsAsync(
            runtime.Generation,
            RunningContainerId,
            CancellationToken.None);

        Assert.AreEqual(SshDockerReadStatus.Available, truncated.Status);
        Assert.AreEqual(
            "ready\nstderr\n",
            truncated.Content);
        Assert.IsTrue(truncated.Truncated);
        Assert.AreEqual(SshDockerReadStatus.Available, empty.Status);
        Assert.AreEqual(string.Empty, empty.Content);
        Assert.IsFalse(empty.Truncated);
    }

    [TestMethod]
    public async Task GetDockerContainerLogsAsync_TruncatesAtByteLimitWithoutSplittingSurrogatePair()
    {
        var prefix = new string('a', (64 * 1024) - 3);

        var result = await ExecuteLogsAsync(Success(
            prefix + "\uD83D\uDE00z"));

        Assert.AreEqual(SshDockerReadStatus.Available, result.Status);
        Assert.AreEqual(prefix, result.Content);
        Assert.IsTrue(result.Truncated);
    }

    [TestMethod]
    public async Task GetDockerContainerLogsAsync_FailureExposesNoRemoteText()
    {
        var connection = CreateDockerConnection(
            (_, _) => ValueTask.FromResult(Success(DockerRows)),
            (_, _, _) => ValueTask.FromResult(
                new SshCommandResult(
                    1,
                    "\u001b[31mremote stdout\u001b[0m\n",
                    "permission denied\n",
                    null,
                    true)));
        await using var runtime = new SshSessionRuntime(
            CreateHost(),
            CreateFactory(connection),
            new FakeSshConnectionInteraction());
        _ = await runtime.StartAsync(new PtySize(100, 40), CancellationToken.None);

        var result = await runtime.GetDockerContainerLogsAsync(
            runtime.Generation,
            RunningContainerId,
            CancellationToken.None);

        Assert.AreEqual(SshDockerReadStatus.PermissionDenied, result.Status);
        Assert.AreEqual(string.Empty, result.Content);
        Assert.IsFalse(result.Truncated);
    }

    [TestMethod]
    public async Task DockerRead_StaleGenerationRunsNoCommand()
    {
        var commandCount = 0;
        var connection = CreateDockerConnection(
            (_, _) => ValueTask.FromResult(Success(DockerRows)),
            (_, _, _) =>
            {
                Interlocked.Increment(ref commandCount);
                return ValueTask.FromResult(Success(DetailsJson));
            });
        await using var runtime = new SshSessionRuntime(
            CreateHost(),
            CreateFactory(connection),
            new FakeSshConnectionInteraction());
        _ = await runtime.StartAsync(new PtySize(100, 40), CancellationToken.None);

        var details = await runtime.GetDockerContainerDetailsAsync(
            runtime.Generation - 1,
            RunningContainerId,
            CancellationToken.None);
        var logs = await runtime.GetDockerContainerLogsAsync(
            runtime.Generation - 1,
            RunningContainerId,
            CancellationToken.None);

        Assert.AreEqual(SshDockerReadStatus.SessionUnavailable, details.Status);
        Assert.IsNull(details.Details);
        Assert.AreEqual(SshDockerReadStatus.SessionUnavailable, logs.Status);
        Assert.AreEqual(string.Empty, logs.Content);
        Assert.AreEqual(0, commandCount);
    }

    [TestMethod]
    public async Task DockerRead_CallerCancellationThrowsAndLeavesSessionConnected()
    {
        var entered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = CreateDockerConnection(
            (_, _) => ValueTask.FromResult(Success(DockerRows)),
            async (_, _, cancellationToken) =>
            {
                entered.TrySetResult();
                await Task.Delay(
                        Timeout.InfiniteTimeSpan,
                        cancellationToken)
                    .ConfigureAwait(false);
                throw new InvalidOperationException(
                    "The test delay completed unexpectedly.");
            });
        await using var runtime = new SshSessionRuntime(
            CreateHost(),
            CreateFactory(connection),
            new FakeSshConnectionInteraction());
        _ = await runtime.StartAsync(new PtySize(100, 40), CancellationToken.None);
        using var cancellation = new CancellationTokenSource();

        var logs = runtime.GetDockerContainerLogsAsync(
            runtime.Generation,
            RunningContainerId,
            cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();

        await Assert.ThrowsExactlyAsync<OperationCanceledException>(
            async () => await logs);
        Assert.AreEqual(SshSessionState.Connected, runtime.State);
    }

    [TestMethod]
    public async Task ExecuteDockerContainerActionAsync_ForwardsEachFixedCommand()
    {
        var commands = new List<(SshDockerCommand Command, string Id)>();
        var listCount = 0;
        var connection = CreateDockerConnection(
            (_, _) =>
            {
                Interlocked.Increment(ref listCount);
                return ValueTask.FromResult(Success(DockerRows));
            },
            (command, id, _) =>
            {
                commands.Add((command, id));
                return ValueTask.FromResult(Success(string.Empty));
            });
        await using var runtime = new SshSessionRuntime(
            CreateHost(),
            CreateFactory(connection),
            new FakeSshConnectionInteraction());
        _ = await runtime.StartAsync(new PtySize(100, 40), CancellationToken.None);
        var expected = new[]
        {
            (SshDockerContainerAction.Start, SshDockerCommand.Start),
            (SshDockerContainerAction.Stop, SshDockerCommand.Stop),
            (SshDockerContainerAction.Restart, SshDockerCommand.Restart),
            (SshDockerContainerAction.Delete, SshDockerCommand.Remove),
        };

        foreach (var (action, _) in expected)
        {
            var result = await runtime.ExecuteDockerContainerActionAsync(
                runtime.Generation,
                RunningContainerId,
                action,
                CancellationToken.None);

            Assert.AreEqual(runtime.Id, result.SessionId);
            Assert.AreEqual(runtime.Generation, result.Generation);
            Assert.AreEqual(RunningContainerId, result.ContainerId);
            Assert.AreEqual(action, result.Action);
            Assert.AreEqual(SshDockerActionStatus.Succeeded, result.Status);
        }

        CollectionAssert.AreEqual(
            expected
                .Select(item => (item.Item2, RunningContainerId))
                .ToArray(),
            commands);
        Assert.AreEqual(0, listCount);
    }

    [TestMethod]
    public async Task ExecuteDockerContainerActionAsync_StaleGenerationRunsNoCommand()
    {
        var commandCount = 0;
        var connection = CreateDockerConnection(
            (_, _) => ValueTask.FromResult(Success(DockerRows)),
            (_, _, _) =>
            {
                Interlocked.Increment(ref commandCount);
                return ValueTask.FromResult(Success(string.Empty));
            });
        await using var runtime = new SshSessionRuntime(
            CreateHost(),
            CreateFactory(connection),
            new FakeSshConnectionInteraction());
        _ = await runtime.StartAsync(new PtySize(100, 40), CancellationToken.None);

        var result = await runtime.ExecuteDockerContainerActionAsync(
            runtime.Generation - 1,
            RunningContainerId,
            SshDockerContainerAction.Start,
            CancellationToken.None);

        Assert.AreEqual(SshDockerActionStatus.SessionUnavailable, result.Status);
        Assert.AreEqual(runtime.Id, result.SessionId);
        Assert.AreEqual(runtime.Generation - 1, result.Generation);
        Assert.AreEqual(RunningContainerId, result.ContainerId);
        Assert.AreEqual(SshDockerContainerAction.Start, result.Action);
        Assert.AreEqual(0, commandCount);
    }

    [TestMethod]
    public async Task ExecuteDockerContainerActionAsync_WithoutDockerCommandsReturnsUnsupported()
    {
        var connection = new FakeSshSessionConnection
        {
            OpenTerminal = (_, _) =>
                ValueTask.FromResult<ISshTerminalChannel>(
                    new FakeMonitorTerminalChannel())
        };
        await using var runtime = new SshSessionRuntime(
            CreateHost(),
            CreateFactory(connection),
            new FakeSshConnectionInteraction());
        _ = await runtime.StartAsync(new PtySize(100, 40), CancellationToken.None);

        var result = await runtime.ExecuteDockerContainerActionAsync(
            runtime.Generation,
            RunningContainerId,
            SshDockerContainerAction.Restart,
            CancellationToken.None);

        Assert.AreEqual(SshDockerActionStatus.Unsupported, result.Status);
    }

    [TestMethod]
    public async Task ExecuteDockerContainerActionAsync_InvalidIdRunsNoCommand()
    {
        var commandCount = 0;
        var connection = CreateDockerConnection(
            (_, _) => ValueTask.FromResult(Success(DockerRows)),
            (_, _, _) =>
            {
                Interlocked.Increment(ref commandCount);
                return ValueTask.FromResult(Success(string.Empty));
            });
        await using var runtime = new SshSessionRuntime(
            CreateHost(),
            CreateFactory(connection),
            new FakeSshConnectionInteraction());
        _ = await runtime.StartAsync(new PtySize(100, 40), CancellationToken.None);

        await Assert.ThrowsExactlyAsync<ArgumentException>(
            async () => await runtime.ExecuteDockerContainerActionAsync(
                runtime.Generation,
                "web\nrm -rf /",
                SshDockerContainerAction.Delete,
                CancellationToken.None));

        Assert.AreEqual(0, commandCount);
        Assert.AreEqual(SshSessionState.Connected, runtime.State);
    }

    [TestMethod]
    public async Task ExecuteDockerContainerActionAsync_InvalidActionRunsNoCommand()
    {
        var commandCount = 0;
        var connection = CreateDockerConnection(
            (_, _) => ValueTask.FromResult(Success(DockerRows)),
            (_, _, _) =>
            {
                Interlocked.Increment(ref commandCount);
                return ValueTask.FromResult(Success(string.Empty));
            });
        await using var runtime = new SshSessionRuntime(
            CreateHost(),
            CreateFactory(connection),
            new FakeSshConnectionInteraction());
        _ = await runtime.StartAsync(new PtySize(100, 40), CancellationToken.None);

        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(
            async () => await runtime.ExecuteDockerContainerActionAsync(
                runtime.Generation,
                RunningContainerId,
                (SshDockerContainerAction)int.MaxValue,
                CancellationToken.None));

        Assert.AreEqual(0, commandCount);
    }

    [TestMethod]
    public async Task ExecuteDockerContainerActionAsync_ClassifiesCommandFailures()
    {
        var cases = new[]
        {
            (
                SshDockerContainerAction.Start,
                new SshCommandResult(
                    127,
                    string.Empty,
                    "bash: line 1: docker: command not found\n",
                    null,
                    false),
                SshDockerActionStatus.DockerUnavailable),
            (
                SshDockerContainerAction.Stop,
                new SshCommandResult(
                    1,
                    string.Empty,
                    "permission denied while trying to connect to the Docker daemon socket\n",
                    null,
                    false),
                SshDockerActionStatus.PermissionDenied),
            (
                SshDockerContainerAction.Restart,
                new SshCommandResult(
                    1,
                    string.Empty,
                    $"Error response from daemon: No such container: {RunningContainerId}\n",
                    null,
                    false),
                SshDockerActionStatus.ContainerMissing),
            (
                SshDockerContainerAction.Delete,
                new SshCommandResult(
                    1,
                    string.Empty,
                    "Error response from daemon: You cannot remove a running container. " +
                    "Stop the container before attempting removal or force remove\n",
                    null,
                    false),
                SshDockerActionStatus.ContainerRunning),
            (
                SshDockerContainerAction.Delete,
                new SshCommandResult(125, string.Empty,
                    "running or paused containers cannot be removed without force: container state improper",
                    null, false),
                SshDockerActionStatus.ContainerRunning),
            (
                SshDockerContainerAction.Start,
                new SshCommandResult(125, string.Empty, "Error: unable to connect to Podman socket", null, false),
                SshDockerActionStatus.DockerUnavailable),
            (
                SshDockerContainerAction.Start,
                new SshCommandResult(
                    1,
                    string.Empty,
                    "cannot remove a running container\n",
                    null,
                    false),
                SshDockerActionStatus.Failed),
            (
                SshDockerContainerAction.Start,
                new SshCommandResult(0, string.Empty, string.Empty, "TERM", false),
                SshDockerActionStatus.Failed),
            (
                SshDockerContainerAction.Start,
                new SshCommandResult(
                    1,
                    string.Empty,
                    "unexpected failure\n",
                    null,
                    false),
                SshDockerActionStatus.Failed),
        };

        foreach (var (action, commandResult, expected) in cases)
        {
            var result = await ExecuteActionAsync(commandResult, action);

            Assert.AreEqual(expected, result.Status);
            Assert.AreEqual(action, result.Action);
        }
    }

    [TestMethod]
    public async Task ExecuteDockerContainerActionAsync_CommandTimeoutMapsToTimedOut()
    {
        var result = await ExecuteActionAsync(
            ValueTask.FromException<SshCommandResult>(
                new HostConnectionException(
                    HostConnectionError.Timeout,
                    "The test command timed out.")),
            SshDockerContainerAction.Start);

        Assert.AreEqual(SshDockerActionStatus.TimedOut, result.Status);
    }

    [TestMethod]
    public async Task ExecuteDockerContainerActionAsync_UnexpectedExceptionPropagates()
    {
        var exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            async () => await ExecuteActionAsync(
                ValueTask.FromException<SshCommandResult>(
                    new InvalidOperationException("unexpected")),
                SshDockerContainerAction.Stop));

        Assert.AreEqual("unexpected", exception.Message);
    }

    [TestMethod]
    [Timeout(5000)]
    public async Task ExecuteDockerContainerActionAsync_SuccessAfterTimeoutReturnsTimedOut()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var entered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<SshCommandResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = CreateDockerConnection(
            (_, _) => ValueTask.FromResult(Success(DockerRows)),
            async (_, _, _) =>
            {
                entered.TrySetResult();
                return await release.Task.ConfigureAwait(false);
            });
        await using var runtime = new SshSessionRuntime(
            CreateHost(),
            CreateFactory(connection),
            new FakeSshConnectionInteraction(),
            TimeSpan.FromSeconds(1),
            TimeSpan.FromMilliseconds(50));
        _ = await runtime.StartAsync(new PtySize(100, 40), timeout.Token);

        var action = runtime.ExecuteDockerContainerActionAsync(
            runtime.Generation,
            RunningContainerId,
            SshDockerContainerAction.Stop,
            timeout.Token);
        await entered.Task.WaitAsync(timeout.Token);
        await Task.Delay(TimeSpan.FromMilliseconds(150), timeout.Token);
        release.TrySetResult(Success(string.Empty));

        var result = await action.WaitAsync(timeout.Token);

        Assert.AreEqual(SshDockerActionStatus.TimedOut, result.Status);
    }

    [TestMethod]
    public async Task ExecuteDockerContainerActionAsync_CallerCancellationThrowsAndLeavesSessionConnected()
    {
        var entered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = CreateDockerConnection(
            (_, _) => ValueTask.FromResult(Success(DockerRows)),
            async (_, _, cancellationToken) =>
            {
                entered.TrySetResult();
                await Task.Delay(
                        Timeout.InfiniteTimeSpan,
                        cancellationToken)
                    .ConfigureAwait(false);
                throw new InvalidOperationException(
                    "The test delay completed unexpectedly.");
            });
        await using var runtime = new SshSessionRuntime(
            CreateHost(),
            CreateFactory(connection),
            new FakeSshConnectionInteraction());
        _ = await runtime.StartAsync(new PtySize(100, 40), CancellationToken.None);
        using var cancellation = new CancellationTokenSource();

        var action = runtime.ExecuteDockerContainerActionAsync(
            runtime.Generation,
            RunningContainerId,
            SshDockerContainerAction.Start,
            cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();

        await Assert.ThrowsExactlyAsync<OperationCanceledException>(
            async () => await action);
        Assert.AreEqual(SshSessionState.Connected, runtime.State);
    }

    [TestMethod]
    [Timeout(5000)]
    public async Task ExecuteDockerContainerActionAsync_CallerCancellationWinsOverSshTimeout()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var entered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var commandCount = 0;
        var connection = CreateDockerConnection(
            (_, _) => ValueTask.FromResult(Success(DockerRows)),
            async (_, _, _) =>
            {
                Interlocked.Increment(ref commandCount);
                entered.TrySetResult();
                await release.Task.ConfigureAwait(false);
                throw new HostConnectionException(
                    HostConnectionError.Timeout,
                    "The test command timed out.");
            });
        await using var runtime = new SshSessionRuntime(
            CreateHost(),
            CreateFactory(connection),
            new FakeSshConnectionInteraction());
        _ = await runtime.StartAsync(new PtySize(100, 40), timeout.Token);
        using var cancellation = new CancellationTokenSource();

        var action = runtime.ExecuteDockerContainerActionAsync(
            runtime.Generation,
            RunningContainerId,
            SshDockerContainerAction.Stop,
            cancellation.Token);
        await entered.Task.WaitAsync(timeout.Token);
        cancellation.Cancel();
        release.TrySetResult();

        await Assert.ThrowsExactlyAsync<OperationCanceledException>(
            async () => await action);
        Assert.AreEqual(1, commandCount);
        Assert.AreEqual(SshSessionState.Connected, runtime.State);
    }

    [TestMethod]
    public async Task ReconnectAsync_DiscardsLateDockerActionSuccess()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var firstEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var firstRelease = new TaskCompletionSource<SshCommandResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var first = CreateDockerConnection(
            (_, _) => ValueTask.FromResult(Success(DockerRows)),
            async (_, _, _) =>
            {
                firstEntered.TrySetResult();
                return await firstRelease.Task.ConfigureAwait(false);
            });
        var second = CreateDockerConnection(
            (_, _) => ValueTask.FromResult(Success(DockerRows)),
            (_, _, _) => ValueTask.FromResult(Success(string.Empty)));
        var connections = new Queue<FakeMonitorSshSessionConnection>(
            [first, second]);
        var factory = new FakeSshConnectionFactory
        {
            Connect = (_, _, _, _) =>
                ValueTask.FromResult<ISshSessionConnection>(connections.Dequeue())
        };
        await using var runtime = new SshSessionRuntime(
            CreateHost(),
            factory,
            new FakeSshConnectionInteraction());
        _ = await runtime.StartAsync(new PtySize(100, 40), CancellationToken.None);

        var action = runtime.ExecuteDockerContainerActionAsync(
            runtime.Generation,
            RunningContainerId,
            SshDockerContainerAction.Restart,
            CancellationToken.None);
        await firstEntered.Task.WaitAsync(timeout.Token);
        var reconnected = await runtime.ReconnectAsync(timeout.Token);
        firstRelease.TrySetResult(Success(string.Empty));

        var result = await action.WaitAsync(timeout.Token);

        Assert.AreEqual(SshDockerActionStatus.SessionUnavailable, result.Status);
        Assert.AreEqual(2, reconnected.Single().Generation);
    }

    [TestMethod]
    [Timeout(10000)]
    public async Task ReconnectAsync_DiscardsLateDockerActionExceptions()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var failures = new Func<Exception>[]
        {
            () => new HostConnectionException(
                HostConnectionError.Timeout,
                "The test command timed out."),
            () => new HostConnectionException(
                HostConnectionError.Protocol,
                "The test connection failed."),
            () => new NotSupportedException("The test command is unsupported."),
            () => new ObjectDisposedException("test-connection"),
        };

        foreach (var createFailure in failures)
        {
            var firstEntered = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var firstRelease = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var commandCount = 0;
            var first = CreateDockerConnection(
                (_, _) => ValueTask.FromResult(Success(DockerRows)),
                async (_, _, _) =>
                {
                    Interlocked.Increment(ref commandCount);
                    firstEntered.TrySetResult();
                    await firstRelease.Task.ConfigureAwait(false);
                    throw createFailure();
                });
            var second = CreateDockerConnection(
                (_, _) => ValueTask.FromResult(Success(DockerRows)),
                (_, _, _) => ValueTask.FromResult(Success(string.Empty)));
            var connections = new Queue<FakeMonitorSshSessionConnection>(
                [first, second]);
            var factory = new FakeSshConnectionFactory
            {
                Connect = (_, _, _, _) =>
                    ValueTask.FromResult<ISshSessionConnection>(
                        connections.Dequeue())
            };
            await using var runtime = new SshSessionRuntime(
                CreateHost(),
                factory,
                new FakeSshConnectionInteraction());
            _ = await runtime.StartAsync(
                new PtySize(100, 40),
                timeout.Token);

            var action = runtime.ExecuteDockerContainerActionAsync(
                runtime.Generation,
                RunningContainerId,
                SshDockerContainerAction.Restart,
                timeout.Token);
            await firstEntered.Task.WaitAsync(timeout.Token);
            var reconnected = await runtime.ReconnectAsync(timeout.Token);
            firstRelease.TrySetResult();

            var result = await action.WaitAsync(timeout.Token);

            Assert.AreEqual(
                SshDockerActionStatus.SessionUnavailable,
                result.Status);
            Assert.AreEqual(1, commandCount);
            Assert.AreEqual(2, reconnected.Single().Generation);
            Assert.AreEqual(SshSessionState.Connected, runtime.State);
        }
    }

    private static async Task<SshDockerListResult> ExecuteAsync(
        SshCommandResult commandResult)
    {
        return await ExecuteAsync((_, _) =>
            ValueTask.FromResult(commandResult));
    }

    private static async Task<SshDockerListResult> ExecuteAsync(
        Func<
            SshFixedAction,
            CancellationToken,
            ValueTask<SshCommandResult>> runFixed)
    {
        var connection = CreateDockerConnection(runFixed);
        await using var runtime = new SshSessionRuntime(
            CreateHost(),
            CreateFactory(connection),
            new FakeSshConnectionInteraction());
        _ = await runtime.StartAsync(new PtySize(100, 40), CancellationToken.None);
        return await runtime.ListDockerContainersAsync(
            runtime.Generation,
            CancellationToken.None);
    }

    private static async Task<SshDockerLogsResult> ExecuteLogsAsync(
        SshCommandResult commandResult)
    {
        var connection = CreateDockerConnection(
            (_, _) => ValueTask.FromResult(Success(DockerRows)),
            (_, _, _) => ValueTask.FromResult(commandResult));
        await using var runtime = new SshSessionRuntime(
            CreateHost(),
            CreateFactory(connection),
            new FakeSshConnectionInteraction());
        _ = await runtime.StartAsync(
            new PtySize(100, 40),
            CancellationToken.None);
        return await runtime.GetDockerContainerLogsAsync(
            runtime.Generation,
            RunningContainerId,
            CancellationToken.None);
    }

    private static async Task<SshDockerActionResult> ExecuteActionAsync(
        SshCommandResult commandResult,
        SshDockerContainerAction action)
    {
        return await ExecuteActionAsync(
            ValueTask.FromResult(commandResult),
            action);
    }

    private static async Task<SshDockerActionResult> ExecuteActionAsync(
        ValueTask<SshCommandResult> commandResult,
        SshDockerContainerAction action)
    {
        var connection = CreateDockerConnection(
            (_, _) => ValueTask.FromResult(Success(DockerRows)),
            (_, _, _) => commandResult);
        await using var runtime = new SshSessionRuntime(
            CreateHost(),
            CreateFactory(connection),
            new FakeSshConnectionInteraction());
        _ = await runtime.StartAsync(
            new PtySize(100, 40),
            CancellationToken.None);
        return await runtime.ExecuteDockerContainerActionAsync(
            runtime.Generation,
            RunningContainerId,
            action,
            CancellationToken.None);
    }

    private static FakeMonitorSshSessionConnection CreateDockerConnection(
        Func<
            SshFixedAction,
            CancellationToken,
            ValueTask<SshCommandResult>> runFixed,
        Func<
            SshDockerCommand,
            string,
            CancellationToken,
            ValueTask<SshCommandResult>>? runDocker = null)
    {
        var connection = new FakeMonitorSshSessionConnection
        {
            OpenTerminal = (_, _) =>
                ValueTask.FromResult<ISshTerminalChannel>(
                    new FakeMonitorTerminalChannel()),
            RunFixed = runFixed
        };
        if (runDocker is not null)
        {
            connection.RunDocker = runDocker;
        }

        return connection;
    }

    private static FakeSshConnectionFactory CreateFactory(
        ISshSessionConnection connection)
    {
        return new FakeSshConnectionFactory
        {
            Connect = (_, _, _, _) =>
                ValueTask.FromResult(connection)
        };
    }

    private static HostProfile CreateHost()
    {
        return new HostProfile
        {
            Id = Guid.NewGuid(),
            Name = "Docker test host",
            Address = "host.example.com",
            Port = 22,
            Username = "operator",
            Protocol = ConnectionProtocol.Ssh,
            Revision = 1
        };
    }

    private static SshCommandResult Success(string output) =>
        new(0, output, string.Empty, null, false);

    private const string DockerRows =
        "{\"Id\":\"" + RunningContainerId +
        "\",\"Name\":\"web\",\"State\":\"running\",\"Image\":\"nginx:1.27\",\"Ports\":\"0.0.0.0:8080->80/tcp\"}\n" +
        "{\"Id\":\"" + StoppedContainerId +
        "\",\"Name\":\"batch\",\"State\":\"exited\",\"Image\":\"alpine:3.20\",\"Ports\":\"\"}\n";

    private const string DetailsJson =
        "{\"Id\":\"" + RunningContainerId +
        "\",\"User\":\"\",\"RestartCount\":2,\"WorkingDirectory\":\"\"," +
        "\"Mounts\":[{\"Name\":\"web-data\"," +
        "\"Destination\":\"/usr/share/nginx/html\"}]}";

    private const string DuplicateRows =
        "{\"Id\":\"" + RunningContainerId +
        "\",\"Name\":\"web\",\"State\":\"running\",\"Image\":\"nginx:1.27\",\"Ports\":\"\"}\n" +
        "{\"Id\":\"" + RunningContainerId +
        "\",\"Name\":\"web-again\",\"State\":\"exited\",\"Image\":\"nginx:1.27\",\"Ports\":\"\"}\n";

    private const string DuplicateKeyRow =
        "{\"Id\":\"" + RunningContainerId +
        "\",\"Id\":\"" + StoppedContainerId +
        "\",\"Name\":\"web\",\"State\":\"running\",\"Image\":\"nginx:1.27\",\"Ports\":\"\"}\n";

    private const string InvalidIdRow =
        "{\"Id\":\"abc\",\"Name\":\"web\",\"State\":\"running\"," +
        "\"Image\":\"nginx:1.27\",\"Ports\":\"\"}\n";

    private const string UppercaseIdRow =
        "{\"Id\":\"0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF\"," +
        "\"Name\":\"web\",\"State\":\"running\",\"Image\":\"nginx:1.27\",\"Ports\":\"\"}\n";

    private const string ExtraFieldRow =
        "{\"Id\":\"" + RunningContainerId +
        "\",\"Name\":\"web\",\"State\":\"running\",\"Image\":\"nginx:1.27\"," +
        "\"Ports\":\"\",\"Command\":\"ignored\"}\n";
}
