using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.AI;
using NestDeck.Core.AI;
using NestDeck.Core.Connections;
using NestDeck.Core.Events;
using NestDeck.Core.Files;
using NestDeck.Core.Hosts;
using NestDeck.Core.Security;
using NestDeck.Security;
using NestDeck.Services.Ai;
using NestDeck.Services.Files;
using NestDeck.Services.Hosts;
using NestDeck.Services.Sessions;
using NestDeck.Ssh;
using NestDeck.Transfers;
using NestDeck.Platform;
using NestDeck.Resources;
using NestDeck.Styles;
using NestDeck.ViewModels.Ai;
using NestDeck.ViewModels.Sessions;
using NestDeck.ViewModels.Settings;
using NestDeck.ViewModels.Workspace;
using NestDeck.Views.Sessions;
using NestDeck.Views.Workspace;
using Arc = TKCode.Arc;
using RowSnapshot = TKCode.Terminal.Core.RowSnapshot;

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class SshMonitorUiTests
{
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan TrendTimeout = TimeSpan.FromSeconds(12);
    private const string ScreenshotTerminalPrompt = "ops@atlas-prod-01:~$ ";
    private static readonly SshFixedAction[] SampleActions =
    [
        SshFixedAction.Uptime,
        SshFixedAction.LoadAverage,
        SshFixedAction.CpuStatistics,
        SshFixedAction.MemoryInfo,
        SshFixedAction.ProcessList,
        SshFixedAction.NetworkCounters,
        SshFixedAction.DiskUsage,
    ];

    [TestMethod]
    public async Task SshChat_OnlyApprovedCurrentCardRunsFixedSamplingOnce()
    {
        await RunUiAsync(async () =>
        {
            var directory = Path.Combine(Path.GetTempPath(), "NestDeck.SshChat", Guid.NewGuid().ToString("N"));
            using var secrets = new UiMemorySecretStore();
            using var models = new AiModelCatalogClient();
            var redactor = new SensitiveTextRedactor();
            var aliases = new ConversationAliasRegistry();
            var settings = new AiSettingsService(
                Path.Combine(directory, "remote.db"), secrets, models, redactor);
            var transport = new SshActionChatTransport();
            var events = new SshActionEventLog();
            var service = new AiChatService(settings, transport, redactor, aliases, events);
            using var assistant = new AiAssistantViewModel(service);
            var first = new FixedCommandConnection(SuccessfulSampleAsync);
            var second = new FixedCommandConnection(SuccessfulSampleAsync);
            await using var firstSession = new SshSessionTabViewModel(
                CreateHost("first host", "192.0.2.184"), FactoryFor(first));
            await using var secondSession = new SshSessionTabViewModel(
                CreateHost("second host", "192.0.2.185"), FactoryFor(second));
            try
            {
                using var key = SecretMaterial.FromString("loopback-test-only-api-key");
                await settings.SaveAsync("https://api.example.test/v1", "fixed-test-model",
                    AiProtocol.OpenAiChatCompletions, AiKeyChange.Replace, key);
                await firstSession.ConnectAsync();
                await secondSession.ConnectAsync();
                await assistant.OpenAsync();
                Bind(firstSession);
                await ProposeAsync();
                var current = assistant.PendingSshAction!;
                Assert.AreEqual(0, first.Commands.Count);
                await assistant.RejectSshActionCommand.ExecuteAsync(current);
                Assert.AreEqual(0, first.Commands.Count);
                Assert.AreEqual(0, transport.TextRequestCount);
                CollectionAssert.AreEqual(new[] { EventStage.Denied }, events.Stages.ToArray());

                await ProposeAsync();
                var oldConversationCard = assistant.PendingSshAction!;
                var oldConversationActivity = assistant
                    .GetSshActions(assistant.Messages[^1].Id)
                    .Single();
                assistant.NewConversationCommand.Execute(null);
                Assert.IsFalse(assistant.HasPendingSshAction);
                Assert.AreEqual(
                    AiSshActionActivityStatus.Expired,
                    oldConversationActivity.Status);
                await assistant.ApproveSshActionCommand.ExecuteAsync(
                    oldConversationCard);
                Assert.AreEqual(0, first.Commands.Count);
                Assert.AreEqual(0, transport.TextRequestCount);

                await ProposeAsync();
                var oldTab = assistant.PendingSshAction!;
                Bind(secondSession);
                await assistant.ApproveSshActionCommand.ExecuteAsync(oldTab);
                Assert.AreEqual(0, first.Commands.Count);
                Assert.AreEqual(0, second.Commands.Count);
                Assert.AreEqual(0, transport.TextRequestCount);
                Assert.IsFalse(assistant.HasPendingSshAction);

                await ProposeAsync();
                current = assistant.PendingSshAction!;
                var approvedAnswer = assistant.Messages[^1];
                transport.TextAnswer = "AUTO_ANALYSIS_ONCE";
                await assistant.ApproveSshActionCommand.ExecuteAsync(current);
                await assistant.ApproveSshActionCommand.ExecuteAsync(current);
                Assert.AreEqual(0, first.Commands.Count);
                CollectionAssert.AreEqual(SampleActions, second.Commands.ToArray());
                CollectionAssert.AreEqual(
                    new[] { EventStage.Denied, EventStage.Unknown, EventStage.Succeeded },
                    events.Stages.ToArray());
                Assert.IsTrue(assistant.HasSshActionResult);
                Assert.IsFalse(assistant.CanUseSshActionResult);
                Assert.AreEqual(1, transport.TextRequestCount);
                Assert.IsTrue(transport.TextRequests[0].Options.Profile.Tools);
                StringAssert.Contains(
                    transport.TextRequests[0].Messages[^1].Content,
                    "Check server status");
                StringAssert.Contains(
                    approvedAnswer.Text,
                    "AUTO_ANALYSIS_ONCE");
                Assert.AreEqual(
                    AiSshActionActivityStatus.Succeeded,
                    assistant.GetSshActions(approvedAnswer.Id).Single().Status);

                transport.TextException = new AiServiceException(
                    AiErrorCategory.Network,
                    "Synthetic analysis failure");
                await ProposeAsync();
                var failedAnalysisAnswer = assistant.Messages[^1];
                var failedAnalysisText = failedAnalysisAnswer.Text;
                var failedAnalysisMessageCount = assistant.Messages.Count;
                var commandsBeforeFailedAnalysis = second.Commands.Count;
                await assistant.ApproveSshActionCommand.ExecuteAsync(
                    assistant.PendingSshAction);
                Assert.AreEqual(
                    commandsBeforeFailedAnalysis + SampleActions.Length,
                    second.Commands.Count);
                var failedAnalysisActivity = assistant
                    .GetSshActions(failedAnalysisAnswer.Id)
                    .Single();
                Assert.AreEqual(
                    AiSshActionActivityStatus.Succeeded,
                    failedAnalysisActivity.Status);
                Assert.AreEqual(
                    Strings.Get("AssistantSshActionAnalysisFailed"),
                    failedAnalysisActivity.Summary);
                Assert.IsNotNull(failedAnalysisActivity.Output);
                Assert.IsFalse(failedAnalysisActivity.CanUseResult);
                Assert.IsFalse(assistant.CanUseSshActionResult);
                Assert.AreEqual(
                    failedAnalysisMessageCount,
                    assistant.Messages.Count);
                Assert.AreEqual(failedAnalysisText, failedAnalysisAnswer.Text);
                Assert.AreEqual(string.Empty, assistant.Draft);
                Assert.AreEqual(2, transport.TextRequestCount);
                Assert.IsTrue(
                    transport.TextRequests[1].Options.Profile.Tools);

                transport.TextException = null;
                transport.RejectTools = true;
                transport.TextAnswer = "Text answer";
                assistant.Draft = "Check server status";
                await assistant.SubmitDraftCommand.ExecuteAsync(null);
                Assert.IsFalse(assistant.HasPendingSshAction);
                Assert.AreEqual(
                    Strings.Get("AssistantSshToolsUnsupported"), assistant.SshActionResultText);
                Assert.AreEqual("Text answer", assistant.Messages[^1].Text);
                Assert.AreEqual(
                    SampleActions.Length * 2,
                    second.Commands.Count);

                void Bind(SshSessionTabViewModel session)
                {
                    firstSession.IsSelected = ReferenceEquals(firstSession, session);
                    secondSession.IsSelected = ReferenceEquals(secondSession, session);
                    assistant.BindSession(session.SessionId, session.Host, session.IsConnected);
                    assistant.BindSshActionSession(session);
                }

                async Task ProposeAsync()
                {
                    assistant.Draft = "Check server status";
                    await assistant.SubmitDraftCommand.ExecuteAsync(null);
                    Assert.IsTrue(assistant.HasPendingSshAction);
                    Assert.AreEqual(
                        Strings.Get("AssistantSshActionProposed"),
                        assistant.Messages[^1].Text);
                }
            }
            finally
            {
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
        });
    }

    [TestMethod]
    public async Task SshChat_RestoresOnlySentAliasesBeforeCommandApproval()
    {
        var directory = Path.Combine(Path.GetTempPath(), "NestDeck.SshChat", Guid.NewGuid().ToString("N"));
        using var secrets = new UiMemorySecretStore();
        using var models = new AiModelCatalogClient();
        var redactor = new SensitiveTextRedactor();
        var settings = new AiSettingsService(Path.Combine(directory, "remote.db"), secrets, models, redactor);
        var transport = new SshActionChatTransport { Kind = AiSshActionKind.RunShellCommand, TimeoutSeconds = 60 };
        var service = new AiChatService(settings, transport, redactor, new ConversationAliasRegistry(), new SshActionEventLog());
        var host = CreateHost("example", "192.0.2.190") with { Username = "root" };
        var id = Guid.NewGuid();
        var tool = new AiSshActionTool(AiSshActionKind.RunShellCommand, "target");
        try
        {
            using var key = SecretMaterial.FromString("loopback-test-only-api-key");
            await settings.SaveAsync("https://api.example.test/v1", "fixed-test-model",
                AiProtocol.OpenAiChatCompletions, AiKeyChange.Replace, key);
            var preview = await service.PrepareAsync(id, host, "检查 /root 目录");
            Assert.AreEqual("检查 /root 目录", preview.LocalText);
            Assert.DoesNotContain("root", preview.Text);
            var path = preview.Text.Split(' ')[1];
            StringAssert.StartsWith(path, "/REMOTE_");
            transport.Command = $"du -ah {path} 2>/dev/null | sort -rh | head -20";
            transport.Purpose = $"检查 {path}";
            var turn = await service.SendTurnAsync(preview, [], [tool]);
            Assert.AreEqual("du -ah /root 2>/dev/null | sort -rh | head -20", turn.Calls.Single().Command);
            Assert.AreEqual("检查 /root", turn.Calls.Single().Purpose);

            var follow = await service.PrepareAsync(id, host, "继续");
            transport.TextAnswer = $"已检查 {path}";
            var answer = await service.SendAsync(follow, [new AiMessage(AiRole.User, preview.LocalText)]);
            Assert.AreEqual("已检查 /root", answer);
            Assert.AreEqual(preview.Text, transport.TextRequests.Single().Messages[0].Content);

            foreach (var invalid in new[] { transport.Command, @"du -ah /\[用户1\]" })
            {
                transport.Command = invalid;
                var unrelated = await service.PrepareAsync(id, host, "其他问题");
                await Assert.ThrowsExactlyAsync<AiServiceException>(() => service.SendTurnAsync(unrelated, [], [tool]));
            }
        }
        finally
        {
            service.ForgetConversation(id);
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [TestMethod]
    public async Task SshChat_SelectedDirectoryAndUnknownWriteRemainBoundToOneApproval()
    {
        await RunUiAsync(async () =>
        {
            var directory = Path.Combine(Path.GetTempPath(), "NestDeck.SshChat", Guid.NewGuid().ToString("N"));
            using var secrets = new UiMemorySecretStore();
            using var models = new AiModelCatalogClient();
            var redactor = new SensitiveTextRedactor();
            var aliases = new ConversationAliasRegistry();
            var settings = new AiSettingsService(
                Path.Combine(directory, "remote.db"), secrets, models, redactor);
            var transport = new SshActionChatTransport { Kind = AiSshActionKind.ListDirectory };
            var events = new SshActionEventLog();
            var service = new AiChatService(settings, transport, redactor, aliases, events);
            using var assistant = new AiAssistantViewModel(service);
            var connection = new FixedCommandConnection(SuccessfulSampleAsync);
            var filesFactory = new UiSftpConnectionFactory();
            var remote = new UiSftpDirectorySession { WorkingDirectory = "/" };
            var selected = new FileEntry(
                "/selected", "selected", FileEntryKind.Directory, 0, DateTimeOffset.UnixEpoch);
            const string privateFile = "private-ledger.txt";
            remote.SetEntries("/", selected);
            remote.SetEntries("/selected", new FileEntry(
                "/selected/" + privateFile, privateFile, FileEntryKind.File, 0, DateTimeOffset.UnixEpoch));
            filesFactory.EnqueueSession(remote);
            await using var session = new SshSessionTabViewModel(
                CreateHost("SSH test host", "192.0.2.186", openFiles: true),
                FactoryFor(connection),
                filesFactory: filesFactory,
                fileOperations: new SftpFileOperations(new FileCopier()));
            try
            {
                using var key = SecretMaterial.FromString("loopback-test-only-api-key");
                await settings.SaveAsync("https://api.example.test/v1", "fixed-test-model",
                    AiProtocol.OpenAiChatCompletions, AiKeyChange.Replace, key);
                await session.ConnectAsync();
                await WaitUntilAsync(() => session.Files?.Pane.IsReady == true, "File dock did not open.");
                var pane = session.Files!.Pane;
                pane.SelectedItems.Add(pane.VisibleFiles.Single(file => file.Entry.Path == selected.Path));
                await assistant.OpenAsync();
                assistant.BindSession(session.SessionId, session.Host, session.IsConnected);
                assistant.BindSshActionSession(session);
                var read = await ProposeAsync();
                Assert.IsFalse(remote.ListedPaths.Contains(selected.Path));
                await assistant.ApproveSshActionCommand.ExecuteAsync(read);
                Assert.AreEqual(1, remote.ListedPaths.Count(path => path == selected.Path));
                Assert.IsTrue(assistant.CanUseSshActionResult);
                StringAssert.Contains(assistant.SshActionResultText!, privateFile);
                var listing = transport.TextRequests.Single().Messages[^1].Content;
                Assert.DoesNotContain(privateFile, listing);
                StringAssert.Contains(listing, "REMOTE_");

                transport.Kind = AiSshActionKind.CreateDirectory;
                transport.Name = "child";
                var write = await ProposeAsync();
                Assert.AreEqual(0, remote.DirectoryWriteCount);
                remote.DirectoryExceptionAfterApply = new IOException("Simulated lost reply");
                await assistant.ApproveSshActionCommand.ExecuteAsync(write);
                await assistant.ApproveSshActionCommand.ExecuteAsync(write);
                Assert.AreEqual(1, remote.DirectoryWriteCount);
                Assert.IsNotNull(await remote.GetEntryAsync("/selected/child", CancellationToken.None));
                Assert.IsNull(await remote.GetEntryAsync("/child", CancellationToken.None));
                Assert.IsTrue(assistant.SshActionResultText!.Contains(
                    Strings.Get("AssistantSshActionUnknown"), StringComparison.Ordinal));
                CollectionAssert.AreEqual(
                    new[] { EventStage.Unknown, EventStage.Succeeded, EventStage.Unknown },
                    events.Stages.ToArray());

                async Task<AiSshActionCard> ProposeAsync()
                {
                    assistant.Draft = "Use the selected directory";
                    await assistant.SubmitDraftCommand.ExecuteAsync(null);
                    Assert.IsTrue(assistant.HasPendingSshAction);
                    return assistant.PendingSshAction!;
                }
            }
            finally
            {
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
        });
    }

    [TestMethod]
    public async Task SshChat_SessionAllowanceDoesNotCrossSelectedDirectories()
    {
        await RunUiAsync(async () =>
        {
            var directory = Path.Combine(
                Path.GetTempPath(),
                "NestDeck.SshChat",
                Guid.NewGuid().ToString("N"));
            using var secrets = new UiMemorySecretStore();
            using var models = new AiModelCatalogClient();
            var redactor = new SensitiveTextRedactor();
            var settings = new AiSettingsService(
                Path.Combine(directory, "remote.db"),
                secrets,
                models,
                redactor);
            var transport = new SshActionChatTransport
            {
                Kind = AiSshActionKind.CreateDirectory,
                Name = "child",
            };
            var service = new AiChatService(
                settings,
                transport,
                redactor,
                new ConversationAliasRegistry(),
                new SshActionEventLog());
            using var assistant = new AiAssistantViewModel(service);
            var connection = new FixedCommandConnection(
                SuccessfulSampleAsync,
                terminalOutput:
                    "\u001b]7;file://atlas/work\a\u001b]133;A\a$ \u001b]133;B\a");
            var filesFactory = new UiSftpConnectionFactory();
            var remote = new UiSftpDirectorySession { WorkingDirectory = "/" };
            var first = new FileEntry(
                "/first",
                "first",
                FileEntryKind.Directory,
                0,
                DateTimeOffset.UnixEpoch);
            var second = new FileEntry(
                "/second",
                "second",
                FileEntryKind.Directory,
                0,
                DateTimeOffset.UnixEpoch);
            remote.SetEntries("/", first, second);
            remote.SetEntries("/first");
            remote.SetEntries("/second");
            filesFactory.EnqueueSession(remote);
            await using var session = new SshSessionTabViewModel(
                CreateHost("SSH target host", "192.0.2.193", openFiles: true),
                FactoryFor(connection),
                filesFactory: filesFactory,
                fileOperations: new SftpFileOperations(new FileCopier()));
            try
            {
                using var key = SecretMaterial.FromString(
                    "loopback-test-only-api-key");
                await settings.SaveAsync(
                    "https://api.example.test/v1",
                    "fixed-test-model",
                    AiProtocol.OpenAiChatCompletions,
                    AiKeyChange.Replace,
                    key);
                await session.ConnectAsync();
                await WaitUntilAsync(
                    () => session.Files?.Pane.IsReady == true &&
                          session.Panes[0].GetShellWorkingDirectory() == "/work",
                    "The file dock or Shell directory did not become ready.");
                var pane = session.Files!.Pane;
                await assistant.OpenAsync();
                assistant.BindSession(
                    session.SessionId,
                    session.Host,
                    session.IsConnected);
                assistant.BindSshActionSession(session);

                Select(first);
                var firstCard = await ProposeAsync();
                await assistant.AllowSshActionSessionCommand.ExecuteAsync(firstCard);
                Assert.AreEqual(1, remote.DirectoryWriteCount);
                Assert.IsNotNull(await remote.GetEntryAsync(
                    "/first/child",
                    CancellationToken.None));

                Select(second);
                var secondCard = await ProposeAsync();
                Assert.AreEqual(1, remote.DirectoryWriteCount);
                Assert.IsTrue(assistant.HasPendingSshAction);
                await assistant.ApproveSshActionCommand.ExecuteAsync(secondCard);
                Assert.AreEqual(2, remote.DirectoryWriteCount);
                Assert.IsNotNull(await remote.GetEntryAsync(
                    "/second/child",
                    CancellationToken.None));

                Select(first);
                var returnedCard = await ProposeAsync();
                Assert.AreEqual(2, remote.DirectoryWriteCount);
                await assistant.RejectSshActionCommand.ExecuteAsync(returnedCard);

                void Select(FileEntry entry)
                {
                    pane.SelectedItems.Clear();
                    pane.SelectedItems.Add(
                        pane.VisibleFiles.Single(file => file.Entry.Path == entry.Path));
                }

                async Task<AiSshActionCard> ProposeAsync()
                {
                    assistant.Draft = "Create a child folder";
                    await assistant.SubmitDraftCommand.ExecuteAsync(null);
                    Assert.IsTrue(assistant.HasPendingSshAction);
                    return assistant.PendingSshAction!;
                }
            }
            finally
            {
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
        });
    }

    [TestMethod]
    public async Task SshChat_RestartsOnlyTheConfirmedSelectedContainerAndRechecksState()
    {
        await RunUiAsync(async () =>
        {
            var directory = Path.Combine(Path.GetTempPath(), "NestDeck.SshChat", Guid.NewGuid().ToString("N"));
            using var secrets = new UiMemorySecretStore();
            using var models = new AiModelCatalogClient();
            var redactor = new SensitiveTextRedactor();
            var aliases = new ConversationAliasRegistry();
            var settings = new AiSettingsService(
                Path.Combine(directory, "remote.db"), secrets, models, redactor);
            var transport = new SshActionChatTransport { Kind = AiSshActionKind.RestartContainer };
            var service = new AiChatService(settings, transport, redactor, aliases, new SshActionEventLog());
            using var assistant = new AiAssistantViewModel(service);
            var selectedId = new string('a', 64);
            var otherId = new string('b', 64);
            var containerList =
                $$"""
                {"Id":"{{selectedId}}","Name":"selected","State":"running","Image":"nginx","Ports":""}
                {"Id":"{{otherId}}","Name":"other","State":"running","Image":"nginx","Ports":""}
                """;
            var connection = new SshActionDockerConnection(containerList);
            var factory = new UiSshConnectionFactory();
            factory.Enqueue((_, _, _, _) => ValueTask.FromResult<ISshSessionConnection>(connection));
            await using var session = new SshSessionTabViewModel(
                CreateHost("SSH test host", "192.0.2.187"), factory);
            try
            {
                using var key = SecretMaterial.FromString("loopback-test-only-api-key");
                await settings.SaveAsync("https://api.example.test/v1", "fixed-test-model",
                    AiProtocol.OpenAiChatCompletions, AiKeyChange.Replace, key);
                await session.ConnectAsync();
                await session.Docker.OpenWindowAsync();
                Assert.IsNull(session.Docker.AiSelectedContainer);
                await assistant.OpenAsync();
                assistant.BindSession(session.SessionId, session.Host, session.IsConnected);
                assistant.BindSshActionSession(session);
                session.Docker.SelectedKeys = [selectedId];
                session.Docker.MarkAiContainerSelection();
                var expired = await ProposeAsync();
                session.Docker.SelectedKeys = [otherId];
                session.Docker.MarkAiContainerSelection();
                session.Docker.SelectedKeys = [selectedId];
                await assistant.ApproveSshActionCommand.ExecuteAsync(expired);
                Assert.AreEqual(0, connection.DockerActions.Count);

                session.Docker.MarkAiContainerSelection();
                var approved = await ProposeAsync();
                Assert.AreEqual(1, connection.ListCount);
                await assistant.ApproveSshActionCommand.ExecuteAsync(approved);
                await assistant.ApproveSshActionCommand.ExecuteAsync(approved);
                CollectionAssert.AreEqual(
                    new[] { (SshDockerCommand.Restart, selectedId) },
                    connection.DockerActions.ToArray());
                Assert.AreEqual(3, connection.ListCount);
                Assert.IsTrue(assistant.SshActionResultText!.Contains(
                    Strings.Get("AssistantSshActionSucceeded"), StringComparison.Ordinal));
                StringAssert.Contains(transport.TextRequests.Single().Messages[^1].Content, "Succeeded");

                async Task<AiSshActionCard> ProposeAsync()
                {
                    assistant.Draft = "Restart selected container";
                    await assistant.SubmitDraftCommand.ExecuteAsync(null);
                    Assert.IsTrue(assistant.HasPendingSshAction);
                    return assistant.PendingSshAction!;
                }
            }
            finally
            {
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
        });
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task SshChat_RunShellCommandRequiresApprovalAndSessionAllowanceMatchesExactFingerprint(
        bool reportsDirectory)
    {
        await RunUiAsync(async () =>
        {
            var directory = Path.Combine(
                Path.GetTempPath(),
                "NestDeck.SshChat",
                Guid.NewGuid().ToString("N"));
            using var secrets = new UiMemorySecretStore();
            using var models = new AiModelCatalogClient();
            var redactor = new SensitiveTextRedactor();
            var aliases = new ConversationAliasRegistry();
            var settings = new AiSettingsService(
                Path.Combine(directory, "remote.db"),
                secrets,
                models,
                redactor);
            var transport = new SshActionChatTransport
            {
                Kind = AiSshActionKind.RunShellCommand,
                Command = "docker stats --no-stream",
                TimeoutSeconds = 60,
                Purpose = "Inspect container usage",
                ProposedWorkingDirectory = "/srv/My App",
            };
            var events = new SshActionEventLog();
            var service = new AiChatService(
                settings,
                transport,
                redactor,
                aliases,
                events);
            using var assistant = new AiAssistantViewModel(service);
            AiSshActionActivity? activity = null;
            assistant.SshActionActivityChanged += (_, args) => activity = args.Activity;
            var connection = new ShellCommandConnection(
                reportsDirectory
                    ? "\u001b]133;D;0\a\u001b]7;file:///work\a\u001b]133;A\a$ \u001b]133;B\a"
                    : "$ ",
                static (_, _, _, _, token) =>
                {
                    token.ThrowIfCancellationRequested();
                    return ValueTask.FromResult(new SshCommandResult(
                        0,
                        "api 128 MiB\nworker 612 MiB",
                        string.Empty,
                        null,
                        false));
                });
            var factory = new UiSshConnectionFactory();
            factory.Enqueue(
                (_, _, _, _) =>
                    ValueTask.FromResult<ISshSessionConnection>(connection));
            await using var session = new SshSessionTabViewModel(
                CreateHost("shell command host", "192.0.2.190"),
                factory);
            try
            {
                using var key = SecretMaterial.FromString(
                    "loopback-test-only-api-key");
                await settings.SaveAsync(
                    "https://api.example.test/v1",
                    "fixed-test-model",
                    AiProtocol.OpenAiChatCompletions,
                    AiKeyChange.Replace,
                    key);
                await session.ConnectAsync();
                if (reportsDirectory)
                {
                    await WaitUntilAsync(
                        () => session.Panes[0].GetShellWorkingDirectory() == "/work",
                        "The shell working directory did not become available.");
                }

                var expectedDirectory = reportsDirectory ? "/work" : "/srv/My App";
                await assistant.OpenAsync();
                assistant.BindSession(
                    session.SessionId,
                    session.Host,
                    session.IsConnected);
                assistant.BindSshActionSession(session);

                var rejected = await ProposeAsync();
                Assert.AreEqual(!reportsDirectory, transport.RequiresWorkingDirectory);
                Assert.AreEqual(expectedDirectory, activity?.WorkingDirectory);
                Assert.AreEqual("docker stats --no-stream", activity?.Command);
                Assert.AreEqual(0, connection.Calls.Count);
                await assistant.RejectSshActionCommand.ExecuteAsync(rejected);
                Assert.AreEqual(0, connection.Calls.Count);
                Assert.IsFalse(assistant.HasPendingSshAction);

                var approved = await ProposeAsync();
                Assert.AreEqual(0, connection.Calls.Count);
                await assistant.ApproveSshActionCommand.ExecuteAsync(approved);
                await assistant.ApproveSshActionCommand.ExecuteAsync(approved);
                Assert.AreEqual(1, connection.Calls.Count);
                Assert.AreEqual(
                    new ShellCommandCall(
                        "docker stats --no-stream",
                        expectedDirectory,
                        TimeSpan.FromSeconds(60)),
                    connection.Calls[0]);
                Assert.AreEqual(1, transport.TextRequestCount);
                var analysis = transport.TextRequests.Single();
                Assert.IsTrue(analysis.Options.Profile.Tools);
                StringAssert.Contains(analysis.Messages[^1].Content, "docker stats --no-stream");
                StringAssert.Contains(analysis.Messages[^1].Content, "worker 612 MiB");
                Assert.IsFalse(assistant.CanUseSshActionResult);
                Assert.IsFalse(assistant.HasPendingSshAction);

                var allowed = await ProposeAsync();
                await assistant.AllowSshActionSessionCommand.ExecuteAsync(allowed);
                Assert.AreEqual(2, connection.Calls.Count);
                Assert.IsFalse(assistant.HasPendingSshAction);

                assistant.Draft = "Run the approved command again";
                await assistant.SubmitDraftCommand.ExecuteAsync(null);
                Assert.AreEqual(3, connection.Calls.Count);
                Assert.IsFalse(assistant.HasPendingSshAction);

                transport.Purpose = "Inspect network usage";
                var purposeChanged = await ProposeAsync();
                Assert.AreEqual(3, connection.Calls.Count);
                await assistant.RejectSshActionCommand.ExecuteAsync(purposeChanged);
                transport.Purpose = "Inspect container usage";

                if (!reportsDirectory)
                {
                    transport.ProposedWorkingDirectory = "/srv/other";
                    var changedDirectory = await ProposeAsync();
                    Assert.AreEqual("/srv/other", activity?.WorkingDirectory);
                    Assert.AreEqual(3, connection.Calls.Count);
                    await assistant.RejectSshActionCommand.ExecuteAsync(changedDirectory);
                }

                transport.Command = "docker stats --no-stream --all";
                await ProposeAsync();
                Assert.AreEqual(3, connection.Calls.Count);
                Assert.IsTrue(assistant.HasPendingSshAction);
                var directoryActivity = activity;
                connection.EmitTerminalOutput(
                    "\u001b]7;file://atlas/elsewhere\a\u001b]133;A\a$ \u001b]133;B\a");
                await WaitUntilAsync(
                    () => !assistant.HasPendingSshAction,
                    "Changing the Shell directory did not expire the proposal.");
                Assert.AreEqual(3, connection.Calls.Count);
                Assert.AreEqual(AiSshActionActivityStatus.Expired, directoryActivity?.Status);

                var inspect = await ProposeAsync();
                transport.ProposeNextStep = true;
                transport.Command = "docker ps";
                await assistant.ApproveSshActionCommand.ExecuteAsync(inspect);
                Assert.AreEqual(4, connection.Calls.Count);
                Assert.AreEqual("docker ps", assistant.PendingSshAction?.Command);
                await assistant.ApproveSshActionCommand.ExecuteAsync(assistant.PendingSshAction);
                Assert.AreEqual(5, connection.Calls.Count);
                Assert.AreEqual("docker ps", connection.Calls[^1].Command);
                var results = transport.TextRequests[^1].Messages[^1].Content;
                StringAssert.Contains(results, "docker ps");
                StringAssert.Contains(results, "docker stats --no-stream --all");
                Assert.IsFalse(assistant.HasPendingSshAction);

                assistant.NewConversationCommand.Execute(null);
                transport.ReviewAnswer = "LOW_RISK";
                var prompted = false;
                assistant.SshActionActivityChanged += (_, args) => prompted |= args.Activity.CanApprove;
                foreach (var mode in new[] { SshApprovalMode.Auto, SshApprovalMode.FullControl })
                {
                    assistant.Approval = mode;
                    var before = connection.Calls.Count;
                    assistant.Draft = "List containers";
                    await assistant.SubmitDraftCommand.ExecuteAsync(null);
                    Assert.AreEqual(before + 1, connection.Calls.Count);
                    Assert.AreEqual("docker ps", connection.Calls[^1].Command);
                    Assert.IsFalse(assistant.HasPendingSshAction);
                    Assert.IsFalse(prompted);
                }
                Assert.AreEqual(1, transport.Reviews.Count);
                StringAssert.Contains(transport.Reviews.Single().Messages.Single().Content, "docker ps");
                assistant.Approval = SshApprovalMode.Auto;
                foreach (var verdict in new[] { "ASK_USER", "LOW_RISK or ASK_USER", string.Empty })
                {
                    transport.ReviewAnswer = verdict;
                    var pending = await ProposeAsync();
                    Assert.AreEqual(7, connection.Calls.Count);
                    Assert.IsFalse(activity!.CanRememberApproval);
                    await assistant.RejectSshActionCommand.ExecuteAsync(pending);
                }
                assistant.NewConversationCommand.Execute(null);
                Assert.AreEqual(SshApprovalMode.Ask, assistant.Approval);

                async Task<AiSshActionCard> ProposeAsync()
                {
                    assistant.Draft = "Inspect the current containers";
                    await assistant.SubmitDraftCommand.ExecuteAsync(null);
                    Assert.IsTrue(assistant.HasPendingSshAction);
                    return assistant.PendingSshAction!;
                }
            }
            finally
            {
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
        });
    }

    [TestMethod]
    [DataRow("timeout", AiSshActionActivityStatus.TimedOut, "AssistantSshActionTimedOut")]
    [DataRow("disconnect", AiSshActionActivityStatus.Unknown, "AssistantSshActionUnknown")]
    public async Task SshChat_RunShellCommandDistinguishesTimeoutFromUnknownOutcome(
        string failure,
        AiSshActionActivityStatus expectedStatus,
        string expectedResultKey)
    {
        await RunUiAsync(async () =>
        {
            var directory = Path.Combine(
                Path.GetTempPath(),
                "NestDeck.SshChat",
                Guid.NewGuid().ToString("N"));
            using var secrets = new UiMemorySecretStore();
            using var models = new AiModelCatalogClient();
            var redactor = new SensitiveTextRedactor();
            var aliases = new ConversationAliasRegistry();
            var settings = new AiSettingsService(
                Path.Combine(directory, "remote.db"),
                secrets,
                models,
                redactor);
            var transport = new SshActionChatTransport
            {
                Kind = AiSshActionKind.RunShellCommand,
                Command = "sleep 60",
                TimeoutSeconds = 1,
                Purpose = "Exercise the command boundary",
            };
            var service = new AiChatService(
                settings,
                transport,
                redactor,
                aliases,
                new SshActionEventLog());
            using var assistant = new AiAssistantViewModel(service);
            AiSshActionActivity? activity = null;
            assistant.SshActionActivityChanged += (_, args) => activity = args.Activity;
            var connection = new ShellCommandConnection(
                "\u001b]7;file://atlas/work\a\u001b]133;A\a$ \u001b]133;B\a",
                async (self, _, _, _, token) =>
                {
                    if (failure == "timeout")
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    }

                    self.DisconnectTransport();
                    throw new HostConnectionException(
                        HostConnectionError.Disconnected,
                        "Simulated transport loss.");
                });
            var factory = new UiSshConnectionFactory();
            factory.Enqueue(
                (_, _, _, _) =>
                    ValueTask.FromResult<ISshSessionConnection>(connection));
            await using var session = new SshSessionTabViewModel(
                CreateHost("shell failure host", "192.0.2.191"),
                factory);
            try
            {
                using var key = SecretMaterial.FromString(
                    "loopback-test-only-api-key");
                await settings.SaveAsync(
                    "https://api.example.test/v1",
                    "fixed-test-model",
                    AiProtocol.OpenAiChatCompletions,
                    AiKeyChange.Replace,
                    key);
                await session.ConnectAsync();
                await WaitUntilAsync(
                    () => session.Panes[0].GetShellWorkingDirectory() == "/work",
                    "The shell working directory did not become available.");
                await assistant.OpenAsync();
                assistant.BindSession(
                    session.SessionId,
                    session.Host,
                    session.IsConnected);
                assistant.BindSshActionSession(session);

                assistant.Draft = "Run the boundary command";
                await assistant.SubmitDraftCommand.ExecuteAsync(null);
                var card = assistant.PendingSshAction!;
                await assistant.ApproveSshActionCommand.ExecuteAsync(card);
                await assistant.ApproveSshActionCommand.ExecuteAsync(card);

                Assert.AreEqual(1, connection.Calls.Count);
                Assert.IsFalse(assistant.CanUseSshActionResult);
                StringAssert.Contains(
                    assistant.SshActionResultText,
                    Strings.Get(expectedResultKey));
                Assert.AreEqual(expectedStatus, activity?.Status);
                Assert.AreEqual(0, transport.TextRequestCount);
                Assert.IsFalse(assistant.HasPendingSshAction);
            }
            finally
            {
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
        });
    }

    [TestMethod]
    public async Task SshChat_RunShellCommandBoundsAndRedactsOutputBeforeUse()
    {
        await RunUiAsync(async () =>
        {
            var directory = Path.Combine(
                Path.GetTempPath(),
                "NestDeck.SshChat",
                Guid.NewGuid().ToString("N"));
            using var secrets = new UiMemorySecretStore();
            using var models = new AiModelCatalogClient();
            var redactor = new SensitiveTextRedactor();
            var aliases = new ConversationAliasRegistry();
            var settings = new AiSettingsService(
                Path.Combine(directory, "remote.db"),
                secrets,
                models,
                redactor);
            var transport = new SshActionChatTransport
            {
                Kind = AiSshActionKind.RunShellCommand,
                Command = "inspect-large-output",
                TimeoutSeconds = 30,
                Purpose = "Exercise output bounds",
            };
            var service = new AiChatService(
                settings,
                transport,
                redactor,
                aliases,
                new SshActionEventLog());
            using var assistant = new AiAssistantViewModel(service);
            const string secret = "synthetic-password";
            var stdout =
                "STDOUT_HEAD\npassword=" + secret + "\n" +
                new string('o', 16_000) + "\nSTDOUT_END";
            var stderr =
                "STDERR_HEAD\n" +
                new string('e', 6_000) + "\nSTDERR_END";
            var connection = new ShellCommandConnection(
                "\u001b]7;file://atlas/work\a\u001b]133;A\a$ \u001b]133;B\a",
                (_, _, _, _, token) =>
                {
                    token.ThrowIfCancellationRequested();
                    return ValueTask.FromResult(new SshCommandResult(
                        0,
                        stdout,
                        stderr,
                        null,
                        false));
                });
            var factory = new UiSshConnectionFactory();
            factory.Enqueue(
                (_, _, _, _) =>
                    ValueTask.FromResult<ISshSessionConnection>(connection));
            await using var session = new SshSessionTabViewModel(
                CreateHost("shell output host", "192.0.2.192"),
                factory);
            try
            {
                using var key = SecretMaterial.FromString(
                    "loopback-test-only-api-key");
                await settings.SaveAsync(
                    "https://api.example.test/v1",
                    "fixed-test-model",
                    AiProtocol.OpenAiChatCompletions,
                    AiKeyChange.Replace,
                    key);
                await session.ConnectAsync();
                await WaitUntilAsync(
                    () => session.Panes[0].GetShellWorkingDirectory() == "/work",
                    "The shell working directory did not become available.");
                await assistant.OpenAsync();
                assistant.BindSession(
                    session.SessionId,
                    session.Host,
                    session.IsConnected);
                assistant.BindSshActionSession(session);

                assistant.Draft = "Run the output-bound command";
                await assistant.SubmitDraftCommand.ExecuteAsync(null);
                var originalAnswer = assistant.Messages[^1];
                var messageCount = assistant.Messages.Count;
                transport.TextAnswer = "AUTO_SHELL_ANALYSIS";
                await assistant.ApproveSshActionCommand.ExecuteAsync(
                    assistant.PendingSshAction);

                var result = assistant.SshActionResultText!;
                StringAssert.Contains(result, "STDOUT_HEAD");
                StringAssert.Contains(result, "STDERR_HEAD");
                StringAssert.Contains(
                    result,
                    Strings.Get("AssistantSshResultOutputTruncated"));
                StringAssert.Contains(
                    result,
                    SensitiveTextRedactor.Replacement);
                Assert.IsFalse(result.Contains(secret, StringComparison.Ordinal));
                Assert.IsFalse(result.Contains("STDOUT_END", StringComparison.Ordinal));
                Assert.IsFalse(result.Contains("STDERR_END", StringComparison.Ordinal));
                Assert.IsTrue(result.Length < 20_000);
                Assert.IsFalse(assistant.CanUseSshActionResult);
                Assert.AreEqual(1, transport.TextRequestCount);
                Assert.IsTrue(transport.TextRequests.All(request =>
                    !request.Messages.Any(message =>
                        message.Content.Contains(secret, StringComparison.Ordinal))));
                StringAssert.Contains(
                    transport.TextRequests[0].Messages[^1].Content,
                    "Run the output-bound command");
                StringAssert.Contains(
                    transport.TextRequests[0].Messages[^1].Content,
                    "STDOUT_HEAD");
                StringAssert.Contains(
                    transport.TextRequests[0].Messages[^1].Content,
                    SensitiveTextRedactor.Replacement);
                StringAssert.Contains(
                    originalAnswer.Text,
                    "AUTO_SHELL_ANALYSIS");
                Assert.IsFalse(originalAnswer.Text.Contains(
                    secret,
                    StringComparison.Ordinal));
                Assert.IsFalse(originalAnswer.Text.Contains(
                    "STDOUT_HEAD",
                    StringComparison.Ordinal));
                Assert.AreEqual(messageCount, assistant.Messages.Count);
                var persistedActivity = assistant
                    .GetSshActions(originalAnswer.Id)
                    .Single();
                Assert.AreEqual(
                    AiSshActionActivityStatus.Succeeded,
                    persistedActivity.Status);
                Assert.AreEqual(
                    Strings.Get("AssistantSshActionSucceeded"),
                    persistedActivity.Summary);
                StringAssert.Contains(
                    persistedActivity.Output,
                    "STDOUT_HEAD");
            }
            finally
            {
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
        });
    }

    [TestMethod]
    public async Task SshChat_NativeReplyShowsActionStatusAndTracksApproval()
    {
        var testDirectory = Path.Combine(
            Path.GetTempPath(),
            "NestDeck.SshChat",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(testDirectory);
        var hosts = HostLibraryService.CreateDefault(
            Path.Combine(testDirectory, "remote.db"));
        try
        {
            await RunUiAsync(async () =>
            {
                UseTestTheme();
                using var secrets = new UiMemorySecretStore();
                using var models = new AiModelCatalogClient();
                var redactor = new SensitiveTextRedactor();
                var settings = new AiSettingsService(
                    Path.Combine(testDirectory, "ai.db"),
                    secrets,
                    models,
                    redactor);
                var transport = new SshActionChatTransport();
                var service = new AiChatService(
                    settings,
                    transport,
                    redactor,
                    new ConversationAliasRegistry(),
                    new SshActionEventLog());
                using var key = SecretMaterial.FromString("loopback-test-only-api-key");
                await settings.SaveAsync(
                    new AiSettingsEdit("https://api.example.test/v1", "fixed-test-model",
                        AiProtocol.OpenAiChatCompletions, maxToolsPerReply: 2),
                    AiKeyChange.Replace,
                    key);

                var connection = new FixedCommandConnection(SuccessfulSampleAsync, terminalOutput: ScreenshotTerminalPrompt);
                var factory = FactoryFor(connection);
                var workspace = new WorkspaceViewModel(
                    hosts,
                    factory,
                    aiChatService: service);
                var session = new SshSessionTabViewModel(
                    CreateHost("native status host", "192.0.2.188"),
                    factory);
                workspace.AddSession(session);
                workspace.SelectedSession = session;
                var window = new WorkspaceWindow(workspace)
                {
                    Width = 1200,
                    Height = 800,
                };
                try
                {
                    window.Show();
                    Dispatcher.UIThread.RunJobs();
                    await workspace.ToggleAssistantCommand.ExecuteAsync(null);
                    await WaitUntilAsync(
                        () => workspace.IsAssistantOpen &&
                              workspace.Assistant.ModelName == "fixed-test-model" &&
                              window.GetVisualDescendants()
                                  .OfType<Control>()
                                  .Any(control =>
                                      control.Name == "Chat" &&
                                      control.IsEffectivelyVisible),
                        "The native chat did not open.");
                    await session.ConnectAsync().WaitAsync(WaitTimeout);
                    var chat = FindNamed<Arc.AiChat>(window, "Chat");

                    Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
                    var sessionMenuButton = FindNamed<Arc.Button>(window, "SessionMenuButton");
                    await WaitUntilAsync(() => TryGetHittableButtonPoint(window, sessionMenuButton, out _),
                        "The connected session menu was not ready.");
                    ClickButton(window, sessionMenuButton);
                    var menu = FindNamed<Arc.Popover>(window, "SessionMenu");
                    await WaitUntilAsync(() => menu.IsOpen && menu.Surface is not null, "The session menu did not open.");
                    var suggestion = menu.Surface!.GetVisualDescendants().OfType<Arc.Button>()
                        .Single(button => Equals(button.Content, workspace.Assistant.Suggestions[0].Text));
                    await WaitUntilAsync(() => TryGetHittableButtonPoint(window, suggestion, out _),
                        "The suggestion could not be selected.");
                    ClickButton(window, suggestion);
                    Assert.IsFalse(menu.IsOpen);
                    Assert.AreEqual(workspace.Assistant.Suggestions[0].Text, workspace.Assistant.Draft);
                    var composer = FindNamed<Arc.AiComposer>(chat, Arc.AiChat.ComposerPart);
                    composer.Text = "查看服务器状态";
                    Dispatcher.UIThread.RunJobs();
                    var send = FindNamed<Control>(composer, Arc.AiComposer.SendPart);
                    var input = FindNamed<Border>(composer, Arc.AiComposer.SurfacePart);
                    Assert.AreEqual(Arc.AiComposerLayout.Full, composer.Layout);
                    var sendPoint = send.TranslatePoint(default, input)!.Value;
                    Assert.IsTrue(sendPoint.Y >= 30 && sendPoint.X + send.Bounds.Width <= input.Bounds.Width);
                    var mode = FindNamed<Arc.Select>(window, "ApprovalMode");
                    var modePoint = mode.TranslatePoint(default, input)!.Value;
                    Assert.IsTrue(mode.Bounds.Width <= 86, $"Approval selector width was {mode.Bounds.Width}.");
                    Assert.IsTrue(mode.IsEffectivelyVisible && modePoint.X >= 0 && modePoint.X + mode.Bounds.Width < sendPoint.X);
                    Assert.IsTrue(Math.Abs(modePoint.Y - sendPoint.Y) <= 5 && modePoint.Y + mode.Bounds.Height <= input.Bounds.Height);
                    Assert.AreEqual(SshApprovalMode.Ask, mode.SelectedValue);
                    ClickButton(window, send);
                    await WaitUntilAsync(
                        () => !chat.IsBusy &&
                              workspace.Assistant.HasPendingSshAction,
                        "The native reply did not propose an action.");
                    var reply = chat.CurrentConversation!.Turns
                        .Single()
                        .SelectedVersion!.Reply;
                    var tool = reply.Tools.Single();
                    Assert.AreEqual(Arc.AiChatToolStatus.Done, tool.Status);
                    Assert.AreEqual(
                        Strings.Get("AssistantSshActionServerStatus"),
                        tool.DoneLabel);
                    Assert.AreEqual(
                        Strings.Get("AssistantSshActionPending"),
                        tool.Summary);
                    await WaitUntilAsync(
                        () => HasText(
                            chat,
                            Strings.Get("AssistantSshActionPending")),
                        "The action status did not render in the native reply.");
                    await WaitUntilAsync(
                        () => chat.GetVisualDescendants()
                            .OfType<Arc.Card>()
                            .Any(card =>
                                card.IsEffectivelyVisible &&
                                card.GetVisualDescendants()
                                    .OfType<Arc.Button>()
                                    .Any()),
                        "The pending approval detail did not expand automatically.");
                    var userCard = FindNamed<Control>(chat, "PART_User").GetVisualChildren().OfType<Border>().Single();
                    Assert.AreEqual("已思考 3 秒", chat.Labels.ThoughtFor(3));
                    Assert.IsTrue(FindNamed<Border>(window, "SessionContext").IsEffectivelyVisible);
                    Assert.IsTrue(HasText(window, workspace.Assistant.ModelName));
                    Assert.AreEqual(Strings.Get("AssistantSessionPlaceholder"), chat.PlaceholderText);
                    Assert.IsFalse(FindNamed<ItemsControl>(window, "SuggestionBar").IsEffectivelyVisible);
                    SaveWindowSnapshot(window, GetSnapshotDirectory(), "ssh-assistant-approval-light");
                    var times = window.GetVisualDescendants().OfType<TextBlock>()
                        .Where(label => label.Classes.Contains("message-time") && label.IsEffectivelyVisible)
                        .Select(label => label.Text)
                        .ToArray();
                    CollectionAssert.AreEquivalent(workspace.Assistant.Messages.Select(message => message.LocalTime).ToArray(), times);
                    Assert.AreEqual(new CornerRadius(10), userCard.CornerRadius);
                    Assert.AreEqual(Application.Current!.Resources["Surface"], userCard.Background);
                    Palette.Apply(dark: true);
                    Dispatcher.UIThread.RunJobs();
                    Assert.AreEqual(Application.Current.Resources["Surface"], userCard.Background);
                    SaveWindowSnapshot(window, GetSnapshotDirectory(), "ssh-assistant-approval-dark");
                    Palette.Apply(dark: false);
                    var toolHeader = chat.GetVisualDescendants()
                        .OfType<TextBlock>()
                        .Where(textBlock =>
                            textBlock.IsEffectivelyVisible &&
                            textBlock.Text == Strings.Get(
                                "AssistantSshActionServerStatus"))
                        .SelectMany(textBlock =>
                            textBlock.GetVisualAncestors())
                        .OfType<Button>()
                        .First();
                    ClickButton(window, toolHeader);
                    await WaitUntilAsync(
                        () => !chat.GetVisualDescendants()
                            .OfType<Arc.Card>()
                            .Any(card =>
                                card.IsEffectivelyVisible &&
                                card.GetVisualDescendants()
                                    .OfType<Arc.Button>()
                                    .Any()),
                        "The approval detail did not collapse from the native tool header.");
                    ClickButton(window, toolHeader);
                    await WaitUntilAsync(
                        () => chat.GetVisualDescendants()
                            .OfType<Arc.Card>()
                            .Any(card =>
                                card.IsEffectivelyVisible &&
                                card.GetVisualDescendants()
                                    .OfType<Arc.Button>()
                                    .Any()),
                        "The approval detail did not expand from the native tool header.");
                    var approvalCard = chat.GetVisualDescendants()
                        .OfType<Arc.Card>()
                        .Single(card =>
                            card.IsEffectivelyVisible &&
                            card.GetVisualDescendants()
                                .OfType<Arc.Button>()
                                .Any());
                    CollectionAssert.AreEqual(
                        new[]
                        {
                            Strings.Get("AssistantSshReject"),
                            Strings.Get("AssistantSshAllowSession"),
                            Strings.Get("AssistantSshApproveOnce"),
                        },
                        approvalCard.GetVisualDescendants()
                            .OfType<Arc.Button>()
                            .Where(button => button.IsEffectivelyVisible)
                            .Select(button => button.Content as string)
                            .ToArray());

                    var approveOnce = approvalCard.GetVisualDescendants()
                        .OfType<Arc.Button>()
                        .Single(button =>
                            button.IsEffectivelyVisible &&
                            string.Equals(
                                button.Content as string,
                                Strings.Get("AssistantSshApproveOnce"),
                                StringComparison.Ordinal));
                    Assert.IsNull(((AiSshActionToolItem)tool).Metrics);
                    transport.TextAnswer = "NATIVE_AUTO_ANALYSIS";
                    ClickButton(window, approveOnce);
                    await WaitUntilAsync(
                        () => HasText(chat, Strings.Get("AssistantSshActionSucceeded")),
                        "The completed action status did not render.");
                    Assert.AreEqual(SampleActions.Length, connection.Commands.Count);
                    Assert.AreEqual(Arc.AiChatToolStatus.Done, tool.Status);
                    Assert.AreEqual(
                        Strings.Get("AssistantSshActionSucceeded"),
                        tool.Summary);
                    Assert.IsNotNull(tool.Output);
                    Assert.AreEqual(new AiServerMetrics(1.25, 1, 75), ((AiSshActionToolItem)tool).Metrics);
                    await WaitUntilAsync(
                        () => transport.TextRequestCount == 1,
                        "The approved action result was not sent for automatic analysis.");
                    await WaitUntilAsync(
                        () => workspace.Assistant.Messages.Count != 0 &&
                              workspace.Assistant.Messages[^1].Text.Contains(
                                  "NATIVE_AUTO_ANALYSIS",
                                  StringComparison.Ordinal),
                        "The automatic analysis was not appended to the original assistant message.");
                    await WaitUntilAsync(
                        () => chat.CurrentConversation?
                            .Turns
                            .LastOrDefault()?
                            .SelectedVersion?
                            .Reply.Text.Contains(
                                "NATIVE_AUTO_ANALYSIS",
                                StringComparison.Ordinal) == true,
                        "The automatic analysis did not enter the original native reply.");
                    await WaitUntilAsync(
                        () => HasRenderedMarkdownText(
                            chat,
                            "NATIVE_AUTO_ANALYSIS"),
                        "The automatic analysis did not render in the original reply.");
                    Assert.AreSame(reply, chat.CurrentConversation!.Turns.Single().SelectedVersion!.Reply);
                    await WaitUntilAsync(() => HasText(chat, "75%"), "The approved memory usage did not render.");
                    SaveWindowSnapshot(window, GetSnapshotDirectory(), "ssh-assistant-metrics-light");
                    Assert.IsFalse(((AiSshActionToolItem)tool).CanUseResult);
                    Assert.IsFalse(workspace.Assistant.CanUseSshActionResult);
                    Assert.AreEqual(string.Empty, workspace.Assistant.Draft);
                    Assert.AreEqual(1, transport.TextRequestCount);
                    Assert.IsTrue(
                        transport.TextRequests[^1].Options.Profile.Tools);
                    Assert.IsFalse(
                        chat.GetVisualDescendants()
                            .OfType<Arc.Button>()
                            .Any(button =>
                                button.IsEffectivelyVisible &&
                                string.Equals(
                                    button.Content as string,
                                    Strings.Get("AssistantSshUseResult"),
                                    StringComparison.Ordinal)));
                    Assert.AreEqual(
                        1,
                        chat.CurrentConversation!.Turns
                            .Single()
                            .SelectedVersion!
                            .Reply.Tools.Count);

                    chat.Send("Check server status with broken analysis", []);
                    await WaitUntilAsync(
                        () => !chat.IsBusy &&
                              workspace.Assistant.HasPendingSshAction,
                        "The second native reply did not propose an action.");
                    var failedAnalysisReply = chat.CurrentConversation!.Turns
                        .Last()
                        .SelectedVersion!.Reply;
                    var failedAnalysisReplyText = failedAnalysisReply.Text;
                    var failedAnalysisTool = failedAnalysisReply.Tools.Single();
                    transport.TextException = new AiServiceException(
                        AiErrorCategory.Network,
                        "Synthetic analysis failure");
                    await WaitUntilAsync(
                        () => chat.GetVisualDescendants()
                            .OfType<Arc.Button>()
                            .Any(button =>
                                string.Equals(
                                    button.Content as string,
                                    Strings.Get("AssistantSshApproveOnce"),
                                    StringComparison.Ordinal) &&
                                TryGetHittableButtonPoint(window, button, out _)),
                        "The second approval button did not become clickable.");
                    var approveFailure = chat.GetVisualDescendants()
                        .OfType<Arc.Button>()
                        .Single(button =>
                            button.IsEffectivelyVisible &&
                            string.Equals(
                                button.Content as string,
                                Strings.Get("AssistantSshApproveOnce"),
                                StringComparison.Ordinal));
                    var messageCountBeforeFailure = workspace.Assistant.Messages.Count;
                    var turnCountBeforeFailure =
                        chat.CurrentConversation.Turns.Count;
                    ClickButton(window, approveFailure);
                    await WaitUntilAsync(
                        () => connection.Commands.Count ==
                              SampleActions.Length * 2,
                        "The second approved action did not run.");
                    await WaitUntilAsync(
                        () => HasText(
                            chat,
                            Strings.Get("AssistantSshActionAnalysisFailed")),
                        "The analysis failure did not render on the original action.");
                    Assert.AreEqual(
                        failedAnalysisReplyText,
                        failedAnalysisReply.Text);
                    Assert.IsNotNull(failedAnalysisTool.Output);
                    Assert.IsFalse(((AiSshActionToolItem)failedAnalysisTool).CanUseResult);
                    Assert.IsFalse(workspace.Assistant.CanUseSshActionResult);
                    Assert.AreEqual(string.Empty, workspace.Assistant.Draft);
                    Assert.AreEqual(
                        messageCountBeforeFailure,
                        workspace.Assistant.Messages.Count);
                    Assert.AreEqual(
                        turnCountBeforeFailure,
                        chat.CurrentConversation.Turns.Count);
                    Assert.AreEqual(2, transport.TextRequestCount);
                    Assert.IsTrue(
                        transport.TextRequests[^1].Options.Profile.Tools);
                    Assert.IsFalse(
                        chat.GetVisualDescendants()
                            .OfType<Arc.Button>()
                            .Any(button =>
                                button.IsEffectivelyVisible &&
                                string.Equals(
                                    button.Content as string,
                                    Strings.Get("AssistantSshUseResult"),
                                    StringComparison.Ordinal)));

                    transport.TextException = null;
                    chat.Send("Check server status to reject", []);
                    await WaitUntilAsync(
                        () => !chat.IsBusy &&
                              workspace.Assistant.HasPendingSshAction,
                        "The third native reply did not propose an action.");
                    var rejectedTool = chat.CurrentConversation!.Turns
                        .Last()
                        .SelectedVersion!.Reply.Tools.Single();
                    await workspace.Assistant.RejectSshActionCommand.ExecuteAsync(
                        workspace.Assistant.PendingSshAction);
                    Assert.AreEqual(Arc.AiChatToolStatus.Error, rejectedTool.Status);
                    Assert.AreEqual(
                        Strings.Get("AssistantSshActionRejected"),
                        rejectedTool.Summary);
                    await WaitUntilAsync(
                        () => HasText(
                            chat,
                            Strings.Get("AssistantSshActionRejected")),
                        "The rejected action status did not render.");
                    Assert.AreEqual(
                        SampleActions.Length * 2,
                        connection.Commands.Count);

                    chat.Send("Compare two server samples", []);
                    await WaitUntilAsync(() => !chat.IsBusy && workspace.Assistant.HasPendingSshAction,
                        "No first sample approval.");
                    var comparison = chat.CurrentConversation!.Turns.Last().SelectedVersion!.Reply;
                    transport.ProposeNextStep = true;
                    var firstCard = workspace.Assistant.PendingSshAction!;
                    await workspace.Assistant.AllowSshActionSessionCommand.ExecuteAsync(firstCard);
                    await WaitUntilAsync(() => comparison.Tools.Count == 2 && workspace.Assistant.HasPendingSshAction,
                        "The next approval did not appear on the original reply.");
                    Assert.AreEqual(SampleActions.Length * 3, connection.Commands.Count);
                    var next = (AiSshActionToolItem)comparison.Tools[1];
                    Assert.IsTrue(next.IsPending);
                    Assert.AreNotEqual(firstCard.ActivityId, next.Activity.Id);
                    await WaitUntilAsync(() => chat.GetVisualDescendants().OfType<Arc.Button>().Any(button =>
                            button.IsEffectivelyVisible && ReferenceEquals(button.Command, next.ApproveOnceCommand)),
                        "The second approval button did not render.");
                    transport.TextAnswer = "Two samples received";
                    await next.ApproveOnceCommand.ExecuteAsync(null);
                    Assert.AreEqual(SampleActions.Length * 4, connection.Commands.Count);
                    Assert.IsFalse(workspace.Assistant.HasPendingSshAction);
                    Assert.AreEqual(4, transport.TextRequestCount);
                    Assert.IsTrue(transport.TextRequests[^2].Options.Profile.Tools);
                    Assert.IsFalse(transport.TextRequests[^1].Options.Profile.Tools);
                    var latest = transport.TextRequests[^1].Messages[^1].Content;
                    StringAssert.Contains(latest, "Compare two server samples");
                    Assert.AreEqual(2, latest.Split("Succeeded", StringSplitOptions.None).Length - 1);
                    await WaitUntilAsync(() => comparison.Text.Contains("Two samples received", StringComparison.Ordinal),
                        "Final answer did not appear in the original reply.");

                    workspace.Assistant.NewConversationCommand.Execute(null);
                    await WaitUntilAsync(() => TryGetHittableButtonPoint(window, mode, out _),
                        "The approval selector was not ready after changing conversations.");
                    ClickButton(window, mode);
                    Assert.IsTrue(mode.IsOpen);
                    var options = window.GetVisualDescendants().OfType<Control>()
                        .Single(control => control.GetType().Name == "SelectOptionView" && control.IsEffectivelyVisible);
                    await WaitUntilAsync(() => options.Bounds.Width >= 120, "Approval menu too narrow");
                    SaveWindowSnapshot(window, GetSnapshotDirectory(), "ssh-assistant-approval-open");
                    var middle = options.TranslatePoint(new Point(options.Bounds.Width / 2, options.Bounds.Height / 2), window)!.Value;
                    window.MouseDown(middle, MouseButton.Left);
                    window.MouseUp(middle, MouseButton.Left);
                    Dispatcher.UIThread.RunJobs();
                    Assert.IsFalse(mode.IsOpen);
                    Assert.AreEqual(SshApprovalMode.Auto, workspace.Assistant.Approval);
                    transport.TextAnswer = "Automatic sample received";
                    chat.Send("Sample server status", []);
                    await WaitUntilAsync(() => !chat.IsBusy && connection.Commands.Count == SampleActions.Length * 5 &&
                        chat.CurrentConversation!.Turns.Last().SelectedVersion!.Reply.Text.Contains(transport.TextAnswer, StringComparison.Ordinal),
                        "The automatic status query did not return its analysis.");
                    Assert.IsFalse(workspace.Assistant.HasPendingSshAction);
                    Assert.AreEqual(transport.TextAnswer, workspace.Assistant.Messages[^1].Text);
                    workspace.Assistant.NewConversationCommand.Execute(null);
                    Assert.AreEqual(SshApprovalMode.Ask, mode.SelectedValue);
                }
                finally
                {
                    window.Close();
                    Dispatcher.UIThread.RunJobs();
                    await workspace.DisposeAsync();
                    UseTestTheme();
                }
            });
        }
        finally
        {
            hosts.Dispose();
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(testDirectory))
            {
                Directory.Delete(testDirectory, recursive: true);
            }
        }
    }

    [TestMethod]
    public async Task SshChat_TabSwitchExpiresProposalAndOldCardCannotRun()
    {
        var testDirectory = Path.Combine(
            Path.GetTempPath(),
            "NestDeck.SshChat",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(testDirectory);
        var hosts = HostLibraryService.CreateDefault(
            Path.Combine(testDirectory, "remote.db"));
        try
        {
            await RunUiAsync(async () =>
            {
                UseTestTheme();
                using var secrets = new UiMemorySecretStore();
                using var models = new AiModelCatalogClient();
                var redactor = new SensitiveTextRedactor();
                var settings = new AiSettingsService(
                    Path.Combine(testDirectory, "ai.db"),
                    secrets,
                    models,
                    redactor);
                var service = new AiChatService(
                    settings,
                    new SshActionChatTransport(),
                    redactor,
                    new ConversationAliasRegistry(),
                    new SshActionEventLog());
                using var key = SecretMaterial.FromString("loopback-test-only-api-key");
                await settings.SaveAsync(
                    "https://api.example.test/v1",
                    "fixed-test-model",
                    AiProtocol.OpenAiChatCompletions,
                    AiKeyChange.Replace,
                    key);

                var first = new FixedCommandConnection(SuccessfulSampleAsync);
                var second = new FixedCommandConnection(SuccessfulSampleAsync);
                var factory = new UiSshConnectionFactory();
                factory.Enqueue(
                    (_, _, _, _) =>
                        ValueTask.FromResult<ISshSessionConnection>(first));
                factory.Enqueue(
                    (_, _, _, _) =>
                        ValueTask.FromResult<ISshSessionConnection>(second));
                var workspace = new WorkspaceViewModel(
                    hosts,
                    factory,
                    aiChatService: service);
                var firstSession = new SshSessionTabViewModel(
                    CreateHost("first switch host", "192.0.2.192"),
                    factory);
                var secondSession = new SshSessionTabViewModel(
                    CreateHost("second switch host", "192.0.2.193"),
                    factory);
                workspace.AddSession(firstSession);
                workspace.AddSession(secondSession);
                workspace.SelectedSession = firstSession;
                AiSshActionActivity? activity = null;
                workspace.Assistant.SshActionActivityChanged += (_, e) =>
                    activity = e.Activity;
                try
                {
                    await workspace.Assistant.OpenAsync();
                    await firstSession.ConnectAsync().WaitAsync(WaitTimeout);

                    workspace.Assistant.Draft = "Check server status";
                    await workspace.Assistant.SubmitDraftCommand.ExecuteAsync(null);
                    Assert.IsTrue(workspace.Assistant.HasPendingSshAction);
                    var oldCard = workspace.Assistant.PendingSshAction!;
                    Assert.IsNotNull(activity);

                    workspace.SelectedSession = secondSession;
                    Assert.IsFalse(workspace.Assistant.HasPendingSshAction);
                    Assert.AreEqual(
                        AiSshActionActivityStatus.Expired,
                        activity.Status);

                    workspace.SelectedSession = firstSession;
                    Assert.IsFalse(workspace.Assistant.HasPendingSshAction);
                    await workspace.Assistant.ApproveSshActionCommand.ExecuteAsync(
                        oldCard);
                    Assert.AreEqual(0, first.Commands.Count);
                }
                finally
                {
                    await workspace.DisposeAsync();
                }
            });
        }
        finally
        {
            hosts.Dispose();
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(testDirectory))
            {
                Directory.Delete(testDirectory, recursive: true);
            }
        }
    }

    [TestMethod]
    public async Task SshChat_PaneSwitchExpiresProposalAndReapprovalRunsOnce()
    {
        var testDirectory = Path.Combine(
            Path.GetTempPath(),
            "NestDeck.SshChat",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(testDirectory);
        var hosts = HostLibraryService.CreateDefault(
            Path.Combine(testDirectory, "remote.db"));
        try
        {
            await RunUiAsync(async () =>
            {
                UseTestTheme();
                using var secrets = new UiMemorySecretStore();
                using var models = new AiModelCatalogClient();
                var redactor = new SensitiveTextRedactor();
                var settings = new AiSettingsService(
                    Path.Combine(testDirectory, "ai.db"),
                    secrets,
                    models,
                    redactor);
                var service = new AiChatService(
                    settings,
                    new SshActionChatTransport(),
                    redactor,
                    new ConversationAliasRegistry(),
                    new SshActionEventLog());
                using var key = SecretMaterial.FromString("loopback-test-only-api-key");
                await settings.SaveAsync(
                    "https://api.example.test/v1",
                    "fixed-test-model",
                    AiProtocol.OpenAiChatCompletions,
                    AiKeyChange.Replace,
                    key);

                var connection = new FixedCommandConnection(
                    SuccessfulSampleAsync,
                    terminalCount: 2);
                var factory = FactoryFor(connection);
                var workspace = new WorkspaceViewModel(
                    hosts,
                    factory,
                    aiChatService: service);
                var session = new SshSessionTabViewModel(
                    CreateHost("split status host", "192.0.2.189"),
                    factory);
                workspace.AddSession(session);
                workspace.SelectedSession = session;
                AiSshActionActivity? activity = null;
                workspace.Assistant.SshActionActivityChanged += (_, e) =>
                    activity = e.Activity;
                try
                {
                    await workspace.Assistant.OpenAsync();
                    await session.ConnectAsync().WaitAsync(WaitTimeout);
                    var firstPane = session.Panes.Single();
                    await session.SplitRightCommand.ExecuteAsync(null);
                    var secondPane = session.ActivePane!;
                    Assert.AreNotSame(firstPane, secondPane);

                    workspace.Assistant.Draft = "Check server status";
                    await workspace.Assistant.SubmitDraftCommand.ExecuteAsync(null);
                    Assert.IsTrue(workspace.Assistant.HasPendingSshAction);
                    var expiredCard = workspace.Assistant.PendingSshAction!;
                    var expiredActivity = activity;
                    Assert.IsNotNull(expiredActivity);

                    session.ActivatePane(firstPane);
                    Assert.IsFalse(workspace.Assistant.HasPendingSshAction);
                    Assert.AreEqual(
                        AiSshActionActivityStatus.Expired,
                        expiredActivity.Status);
                    await workspace.Assistant.ApproveSshActionCommand.ExecuteAsync(
                        expiredCard);
                    Assert.AreEqual(0, connection.Commands.Count);

                    session.ActivatePane(secondPane);
                    workspace.Assistant.Draft = "Check server status";
                    await workspace.Assistant.SubmitDraftCommand.ExecuteAsync(null);
                    Assert.IsTrue(workspace.Assistant.HasPendingSshAction);
                    Assert.AreNotSame(expiredActivity, activity);
                    await workspace.Assistant.AllowSshActionSessionCommand.ExecuteAsync(
                        workspace.Assistant.PendingSshAction);
                    CollectionAssert.AreEqual(
                        SampleActions,
                        connection.Commands.ToArray());
                    Assert.AreEqual(
                        AiSshActionActivityStatus.Succeeded,
                        activity!.Status);

                    session.ActivatePane(firstPane);
                    Assert.IsFalse(workspace.Assistant.HasPendingSshAction);
                    Assert.AreEqual(
                        SampleActions.Length,
                        connection.Commands.Count);

                    session.ActivatePane(secondPane);
                    workspace.Assistant.Draft = "Check server status";
                    await workspace.Assistant.SubmitDraftCommand.ExecuteAsync(null);
                    Assert.IsTrue(workspace.Assistant.HasPendingSshAction);
                    Assert.AreEqual(
                        SampleActions.Length,
                        connection.Commands.Count);
                    await workspace.Assistant.RejectSshActionCommand.ExecuteAsync(
                        workspace.Assistant.PendingSshAction);
                }
                finally
                {
                    await workspace.DisposeAsync();
                }
            });
        }
        finally
        {
            hosts.Dispose();
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(testDirectory))
            {
                Directory.Delete(testDirectory, recursive: true);
            }
        }
    }

    [TestMethod]
    public async Task SshChat_ReconnectExpiresProposalAndOldCardCannotRun()
    {
        var testDirectory = Path.Combine(
            Path.GetTempPath(),
            "NestDeck.SshChat",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(testDirectory);
        var hosts = HostLibraryService.CreateDefault(
            Path.Combine(testDirectory, "remote.db"));
        try
        {
            await RunUiAsync(async () =>
            {
                UseTestTheme();
                using var secrets = new UiMemorySecretStore();
                using var models = new AiModelCatalogClient();
                var redactor = new SensitiveTextRedactor();
                var settings = new AiSettingsService(
                    Path.Combine(testDirectory, "ai.db"),
                    secrets,
                    models,
                    redactor);
                var service = new AiChatService(
                    settings,
                    new SshActionChatTransport(),
                    redactor,
                    new ConversationAliasRegistry(),
                    new SshActionEventLog());
                using var key = SecretMaterial.FromString("loopback-test-only-api-key");
                await settings.SaveAsync(
                    "https://api.example.test/v1",
                    "fixed-test-model",
                    AiProtocol.OpenAiChatCompletions,
                    AiKeyChange.Replace,
                    key);

                var first = new FixedCommandConnection(SuccessfulSampleAsync);
                var second = new FixedCommandConnection(SuccessfulSampleAsync);
                var factory = new UiSshConnectionFactory();
                factory.Enqueue(
                    (_, _, _, _) =>
                        ValueTask.FromResult<ISshSessionConnection>(first));
                factory.Enqueue(
                    (_, _, _, _) =>
                        ValueTask.FromResult<ISshSessionConnection>(second));
                var workspace = new WorkspaceViewModel(
                    hosts,
                    factory,
                    aiChatService: service);
                var session = new SshSessionTabViewModel(
                    CreateHost("reconnect status host", "192.0.2.190"),
                    factory);
                workspace.AddSession(session);
                workspace.SelectedSession = session;
                try
                {
                    await workspace.Assistant.OpenAsync();
                    await session.ConnectAsync().WaitAsync(WaitTimeout);
                    var oldGeneration = session.Generation;

                    workspace.Assistant.Draft = "Check server status";
                    await workspace.Assistant.SubmitDraftCommand.ExecuteAsync(null);
                    Assert.IsTrue(workspace.Assistant.HasPendingSshAction);
                    var oldCard = workspace.Assistant.PendingSshAction!;

                    await GetRuntime(session).DisconnectAsync();
                    await WaitUntilAsync(
                        () =>
                            session.State == SshSessionState.Disconnected &&
                            !workspace.Assistant.HasPendingSshAction,
                        "Disconnecting the session did not expire its SSH proposal.");

                    var reconnect = session.ReconnectCommand.ExecuteAsync(null);
                    await WaitUntilAsync(
                        () =>
                            session.IsConnected &&
                            session.Generation > oldGeneration,
                        "The reconnected generation did not become current.");
                    await reconnect.WaitAsync(WaitTimeout);

                    await workspace.Assistant.ApproveSshActionCommand.ExecuteAsync(
                        oldCard);
                    Assert.IsFalse(workspace.Assistant.HasPendingSshAction);
                    Assert.AreEqual(0, first.Commands.Count);
                    Assert.AreEqual(0, second.Commands.Count);
                }
                finally
                {
                    await workspace.DisposeAsync();
                }
            });
        }
        finally
        {
            hosts.Dispose();
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(testDirectory))
            {
                Directory.Delete(testDirectory, recursive: true);
            }
        }
    }

    [TestMethod]
    public async Task SshChat_ArchiveExpiresProposalAndOldCardCannotRun()
    {
        var testDirectory = Path.Combine(
            Path.GetTempPath(),
            "NestDeck.SshChat",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(testDirectory);
        var hosts = HostLibraryService.CreateDefault(
            Path.Combine(testDirectory, "remote.db"));
        try
        {
            await RunUiAsync(async () =>
            {
                UseTestTheme();
                using var secrets = new UiMemorySecretStore();
                using var models = new AiModelCatalogClient();
                var redactor = new SensitiveTextRedactor();
                var settings = new AiSettingsService(
                    Path.Combine(testDirectory, "ai.db"),
                    secrets,
                    models,
                    redactor);
                var service = new AiChatService(
                    settings,
                    new SshActionChatTransport(),
                    redactor,
                    new ConversationAliasRegistry(),
                    new SshActionEventLog());
                using var key = SecretMaterial.FromString("loopback-test-only-api-key");
                await settings.SaveAsync(
                    "https://api.example.test/v1",
                    "fixed-test-model",
                    AiProtocol.OpenAiChatCompletions,
                    AiKeyChange.Replace,
                    key);

                var connection = new FixedCommandConnection(
                    SuccessfulSampleAsync);
                var factory = FactoryFor(connection);
                var workspace = new WorkspaceViewModel(
                    hosts,
                    factory,
                    aiChatService: service);
                var session = new SshSessionTabViewModel(
                    CreateHost("archive status host", "192.0.2.191"),
                    factory);
                workspace.AddSession(session);
                workspace.SelectedSession = session;
                try
                {
                    await workspace.Assistant.OpenAsync();
                    await session.ConnectAsync().WaitAsync(WaitTimeout);

                    workspace.Assistant.Draft = "Check server status";
                    await workspace.Assistant.SubmitDraftCommand.ExecuteAsync(null);
                    Assert.IsTrue(workspace.Assistant.HasPendingSshAction);
                    var oldCard = workspace.Assistant.PendingSshAction!;

                    workspace.Assistant.ArchiveSession(session.SessionId);
                    Assert.IsTrue(
                        workspace.Assistant.IsSessionArchived(session.SessionId));
                    Assert.IsFalse(workspace.Assistant.HasPendingSshAction);

                    await workspace.Assistant.ApproveSshActionCommand.ExecuteAsync(
                        oldCard);
                    Assert.IsFalse(workspace.Assistant.HasPendingSshAction);
                    Assert.AreEqual(0, connection.Commands.Count);
                }
                finally
                {
                    await workspace.DisposeAsync();
                }
            });
        }
        finally
        {
            hosts.Dispose();
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(testDirectory))
            {
                Directory.Delete(testDirectory, recursive: true);
            }
        }
    }

    [TestMethod]
    public async Task SshChat_SplitPanesKeepDraftsAndConversationsSeparate()
    {
        var testDirectory = Path.Combine(
            Path.GetTempPath(),
            "NestDeck.SshChat",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(testDirectory);
        var hosts = HostLibraryService.CreateDefault(
            Path.Combine(testDirectory, "remote.db"));
        try
        {
            await RunUiAsync(async () =>
            {
                var connection = new FixedCommandConnection(
                    SuccessfulSampleAsync,
                    terminalCount: 2);
                var factory = FactoryFor(connection);
                var workspace = new WorkspaceViewModel(hosts, factory);
                var session = new SshSessionTabViewModel(
                    CreateHost("split draft host", "192.0.2.190"),
                    factory);
                workspace.AddSession(session);
                workspace.SelectedSession = session;
                try
                {
                    await session.ConnectAsync().WaitAsync(WaitTimeout);
                    var firstPane = session.Panes.Single();
                    await session.SplitRightCommand.ExecuteAsync(null);
                    var secondPane = session.ActivePane!;
                    Assert.AreNotSame(firstPane, secondPane);

                    var assistant = workspace.Assistant;
                    var secondConversationId = assistant.ActiveConversationId;
                    assistant.Draft = "second pane draft";

                    session.ActivatePane(firstPane);
                    var firstConversationId = assistant.ActiveConversationId;
                    Assert.AreNotEqual(
                        secondConversationId, firstConversationId);
                    Assert.AreEqual(string.Empty, assistant.Draft);
                    assistant.Draft = "first pane draft";

                    session.ActivatePane(secondPane);
                    Assert.AreEqual(
                        secondConversationId, assistant.ActiveConversationId);
                    Assert.AreEqual("second pane draft", assistant.Draft);

                    session.ActivatePane(firstPane);
                    Assert.AreEqual(
                        firstConversationId, assistant.ActiveConversationId);
                    Assert.AreEqual("first pane draft", assistant.Draft);
                }
                finally
                {
                    await workspace.DisposeAsync();
                }
            });
        }
        finally
        {
            hosts.Dispose();
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(testDirectory))
            {
                Directory.Delete(testDirectory, recursive: true);
            }
        }
    }

    [TestMethod]
    public async Task OpenMonitor_MapsFirstSample_AndLeavesCpuAndNetworkRatesEmpty()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var host = CreateHost("monitor-primary", "192.0.2.180");
            var connection = new FixedCommandConnection(SuccessfulSampleAsync);
            var session = new SshSessionTabViewModel(
                host,
                FactoryFor(connection));
            try
            {
                session.IsMonitorVisible = true;
                await session.ConnectAsync().WaitAsync(WaitTimeout);
                await WaitForSampleAsync(session.Monitor);

                var monitor = session.Monitor;
                Assert.AreEqual(host.Name, monitor.HostName);
                Assert.AreEqual(session.Endpoint, monitor.Endpoint);
                Assert.IsTrue(monitor.IsConnected);
                Assert.IsFalse(monitor.IsStale);
                Assert.AreEqual(1d, monitor.ContentOpacity, 0.001);
                Assert.AreEqual(
                    Text("SessionMonitorLive"),
                    monitor.SampleStatus);
                Assert.AreEqual(
                    Strings.Format("SessionMonitorUptimeValue", 2, 0),
                    monitor.UptimeValue);
                Assert.AreEqual(
                    Strings.Format("SessionMonitorLoad", "1.25 0.75 0.50"),
                    monitor.LoadValue);

                Assert.IsFalse(monitor.Cpu.IsValueVisible);
                Assert.IsTrue(monitor.Cpu.IsPlaceholderVisible);
                Assert.AreEqual(
                    Text("SessionMonitorNoData"),
                    monitor.Cpu.Placeholder);
                Assert.IsTrue(monitor.Memory.IsValueVisible);
                Assert.AreEqual(75d, monitor.Memory.Value, 0.01);
                Assert.IsTrue(monitor.Swap.IsValueVisible);
                Assert.AreEqual(60d, monitor.Swap.Value, 0.01);

                Assert.AreEqual(4, monitor.Processes.Count);
                Assert.AreEqual("alpha", monitor.Processes[0].Name);
                Assert.IsTrue(monitor.HasProcesses);
                Assert.IsFalse(monitor.HasNoProcesses);

                Assert.AreEqual("eth0", monitor.NetworkName);
                Assert.AreEqual(
                    Text("SessionMonitorNoData"),
                    monitor.ReceivedRate);
                Assert.AreEqual(
                    Text("SessionMonitorNoData"),
                    monitor.TransmittedRate);
                Assert.AreEqual(0, monitor.NetworkTrend.Count);
                Assert.IsTrue(monitor.HasNoNetworkTrend);

                Assert.AreEqual(1, monitor.Disks.Count);
                Assert.AreEqual("/", monitor.Disks[0].MountPoint);
                Assert.AreEqual(25d, monitor.Disks[0].UsedPercent, 0.01);
                Assert.IsTrue(monitor.HasDisks);

                Assert.AreEqual(0, monitor.CpuTrend.Count);
                Assert.IsTrue(monitor.HasNoCpuTrend);
                Assert.AreEqual(1, connection.MaxConcurrent);
                CollectionAssert.AreEquivalent(
                    SampleActions,
                    connection.Commands.Take(SampleActions.Length).ToArray());
            }
            finally
            {
                await session.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task ProgressiveSamples_ShowRatesAndDrawTwoPointTrends_WithScreenshot()
    {
        var testDirectory = Path.Combine(
            Path.GetTempPath(),
            "NestDeck.UI.Tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(testDirectory);
        var service = HostLibraryService.CreateDefault(
            Path.Combine(testDirectory, "remote.db"));
        try
        {
            await RunUiAsync(async () =>
            {
                UseTestTheme();
                var host = CreateHost("monitor-trends", "192.0.2.186");
                var sampleIndex = 0;
                var connection = new FixedCommandConnection(
                    (action, _, token) =>
                    {
                        if (action == SshFixedAction.Uptime)
                        {
                            Interlocked.Increment(ref sampleIndex);
                        }

                        return TrendingSampleAsync(
                            action,
                            Math.Max(1, Volatile.Read(ref sampleIndex)),
                            token);
                    },
                    terminalOutput: "ops@atlas-prod-01:/srv/app$ curl localhost/health\r\n" +
                                    "status=ok\r\n200 GET /health\r\n429 POST /ingest\r\n" +
                                    "/dev/sda1  500G  412G  88G  82%  /srv/data\r\n" + ScreenshotTerminalPrompt);
                var factory = FactoryFor(connection);
                var workspace = new WorkspaceViewModel(service, factory);
                var session = new SshSessionTabViewModel(host, factory);
                workspace.AddSession(session);
                workspace.SelectedSession = session;
                var window = new WorkspaceWindow(workspace)
                {
                    Width = 1440,
                    Height = 900,
                };
                try
                {
                    window.Show();
                    Dispatcher.UIThread.RunJobs();
                    session.IsMonitorVisible = true;
                    await session.ConnectAsync().WaitAsync(WaitTimeout);
                    await WaitUntilAsync(
                        () =>
                            session.Monitor.HasCpuTrend &&
                            session.Monitor.HasNetworkTrend,
                        "The monitor did not draw both trends from real samples.",
                        TrendTimeout);

                    var monitor = session.Monitor;
                    Assert.IsTrue(monitor.CpuTrend.Count >= 2);
                    Assert.IsTrue(monitor.NetworkTrend.Count >= 2);
                    Assert.IsTrue(monitor.Cpu.IsValueVisible);
                    Assert.IsTrue(monitor.Cpu.Value > 0);
                    Assert.AreNotEqual(
                        Text("SessionMonitorNoData"),
                        monitor.ReceivedRate);
                    Assert.AreNotEqual(
                        Text("SessionMonitorNoData"),
                        monitor.TransmittedRate);
                    StringAssert.EndsWith(monitor.ReceivedRate, "/s");
                    StringAssert.EndsWith(monitor.TransmittedRate, "/s");
                    await WaitUntilAsync(
                        () =>
                        {
                            var view = FindMonitorView(
                                window,
                                monitor);
                            return view is not null &&
                                   view.GetVisualDescendants()
                                       .OfType<Arc.LineChart>()
                                       .Count(chart =>
                                           chart.IsEffectivelyVisible) == 2;
                        },
                        "The two-point trends were not rendered.",
                        WaitTimeout);

                    Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
                    Assert.AreEqual("60 秒", monitor.TrendPeriod);
                    Assert.AreNotEqual(monitor.CpuTrend[0].CpuPercent, monitor.CpuTrend[1].CpuPercent);
                    var snapshotDirectory = GetSnapshotDirectory();
                    SaveWindowSnapshot(
                        window,
                        snapshotDirectory,
                        "ssh-monitor-trends-1440-light");
                    Assert.IsTrue(TerminalTextRendered(window, session, ScreenshotTerminalPrompt));
                var meters = window.GetVisualDescendants().OfType<Arc.Progress>()
                    .Where(bar => bar.IsEffectivelyVisible && bar.Classes.Contains("resource")).ToArray();
                Assert.AreEqual(3, meters.Length);
                Assert.IsTrue(meters.All(bar => bar.Bounds.Width > 150 && bar.Maximum == 100));

                    window.Width = 900;
                    window.Height = 600;
                    await WaitUntilAsync(
                        () =>
                            Math.Abs(window.ClientSize.Width - 900) <= 0.5 &&
                            Math.Abs(window.ClientSize.Height - 600) <= 0.5,
                        "The monitor screenshot did not reach 900 by 600.",
                        WaitTimeout);
                    SaveWindowSnapshot(
                        window,
                        snapshotDirectory,
                        "ssh-monitor-trends-900-light");

                    Palette.Apply(dark: true);
                    Dispatcher.UIThread.RunJobs();
                    SaveWindowSnapshot(
                        window,
                        snapshotDirectory,
                        "ssh-monitor-trends-900-dark");

                    window.Width = 1440;
                    window.Height = 900;
                    await WaitUntilAsync(
                        () =>
                            Math.Abs(window.ClientSize.Width - 1440) <= 0.5 &&
                            Math.Abs(window.ClientSize.Height - 900) <= 0.5,
                        "The monitor screenshot did not return to 1440 by 900.",
                        WaitTimeout);
                    SaveWindowSnapshot(
                        window,
                        snapshotDirectory,
                        "ssh-monitor-trends-1440-dark");
                }
                finally
                {
                    UseTestTheme();
                    await workspace.DisposeAsync();
                    window.Close();
                    Dispatcher.UIThread.RunJobs();
                }
            });
        }
        finally
        {
            service.Dispose();
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(testDirectory))
            {
                Directory.Delete(testDirectory, recursive: true);
            }
        }
    }

    [TestMethod]
    public async Task WorkspaceActivity_StopsSampling_OnHideSettingsAndTabSwitch()
    {
        var testDirectory = Path.Combine(
            Path.GetTempPath(),
            "NestDeck.UI.Tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(testDirectory);
        var service = HostLibraryService.CreateDefault(
            Path.Combine(testDirectory, "remote.db"));
        try
        {
            await RunUiAsync(async () =>
            {
                UseTestTheme();
                var appearance = new AppearanceSettingsViewModel(
                    new AppearanceSettingsStore(
                        Path.Combine(
                            testDirectory,
                            "appearance.json")));
                var host = CreateHost(
                    "monitor-workspace-activity",
                    "192.0.2.187");
                var firstConnection = new FixedCommandConnection(
                    (action, _, token) => SampleWithMemoryAsync(
                        action,
                        "2000000",
                        token));
                var secondConnection = new FixedCommandConnection(
                    (action, _, token) => SampleWithMemoryAsync(
                        action,
                        "4000000",
                        token));
                var factory = new UiSshConnectionFactory();
                factory.Enqueue(
                    (_, _, _, _) =>
                        ValueTask.FromResult<ISshSessionConnection>(
                            firstConnection));
                factory.Enqueue(
                    (_, _, _, _) =>
                        ValueTask.FromResult<ISshSessionConnection>(
                            secondConnection));
                var workspace = new WorkspaceViewModel(
                    service,
                    factory,
                    appearanceSettings: appearance);
                var first = new SshSessionTabViewModel(host, factory);
                var second = new SshSessionTabViewModel(host, factory);
                workspace.AddSession(first);
                workspace.AddSession(second);
                workspace.SelectedSession = second;
                workspace.SelectedSession = first;
                var window = new WorkspaceWindow(workspace)
                {
                    Width = 1440,
                    Height = 900,
                };
                try
                {
                    window.Show();
                    Dispatcher.UIThread.RunJobs();
                    first.IsMonitorVisible = true;
                    second.IsMonitorVisible = true;
                    await first.ConnectAsync().WaitAsync(WaitTimeout);
                    await WaitUntilLiveMemoryAsync(first.Monitor, 75);

                    await second.ConnectAsync().WaitAsync(WaitTimeout);
                    Assert.AreEqual(
                        Text("SessionMonitorNoSample"),
                        second.Monitor.SampleTimeLabel);
                    var tabs = FindNamed<Arc.Tabs>(
                        window,
                        "SessionTabs");
                    tabs.SelectedItem = second;
                    Dispatcher.UIThread.RunJobs();
                    await WaitUntilAsync(
                        () =>
                            ReferenceEquals(
                                workspace.SelectedSession,
                                second) &&
                            second.Monitor.SampleStatus ==
                            Text("SessionMonitorLive") &&
                            Math.Abs(second.Monitor.Memory.Value - 50) <
                            0.01 &&
                            first.Monitor.IsStale &&
                            first.Monitor.SampleStatus ==
                            Text("SessionMonitorPaused"),
                        "Switching tabs did not transfer monitoring activity.",
                        WaitTimeout);
                    Assert.AreEqual(
                        75d,
                        first.Monitor.Memory.Value,
                        0.01);
                    await AssertNoNewCommandsAsync(
                        firstConnection,
                        "The hidden first tab kept sampling.");

                    var monitorButton = FindNamed<Button>(
                        window,
                        "SessionMonitorButton");
                    ClickButton(window, monitorButton);
                    await WaitUntilAsync(
                        () =>
                            !second.IsMonitorVisible &&
                            second.Monitor.IsStale &&
                            second.Monitor.SampleStatus ==
                            Text("SessionMonitorPaused"),
                        "Hiding the monitor did not stop sampling.",
                        WaitTimeout);
                    await AssertNoNewCommandsAsync(
                        secondConnection,
                        "The hidden monitor kept sampling.");

                    ClickButton(window, monitorButton);
                    await WaitUntilAsync(
                        () =>
                            second.IsMonitorVisible &&
                            second.Monitor.SampleStatus !=
                            Text("SessionMonitorPaused"),
                        "Showing the monitor did not resume sampling.",
                        WaitTimeout);
                    await WaitUntilLiveMemoryAsync(second.Monitor, 50);

                    var settingsButton = FindButtonByAutomationName(
                        window,
                        Text("NavSettings"));
                    ClickButton(window, settingsButton);
                    await WaitUntilAsync(
                        () =>
                            workspace.IsSettingsVisible &&
                            workspace.SelectedSession is null &&
                            second.Monitor.IsStale &&
                            second.Monitor.SampleStatus ==
                            Text("SessionMonitorPaused"),
                        "Opening settings did not stop session sampling.",
                        WaitTimeout);
                    await AssertNoNewCommandsAsync(
                        secondConnection,
                        "Sampling continued while settings were shown.");

                    workspace.SelectedSession = second;
                    await WaitUntilAsync(
                        () =>
                            !workspace.IsSettingsVisible &&
                            ReferenceEquals(
                                workspace.SelectedSession,
                                second) &&
                            second.Monitor.SampleStatus ==
                            Text("SessionMonitorLive"),
                        "Returning from settings did not resume monitoring.",
                        WaitTimeout);

                    tabs.SelectedItem = first;
                    Dispatcher.UIThread.RunJobs();
                    await WaitUntilAsync(
                        () =>
                            ReferenceEquals(
                                workspace.SelectedSession,
                                first) &&
                            first.Monitor.SampleStatus ==
                            Text("SessionMonitorLive") &&
                            Math.Abs(first.Monitor.Memory.Value - 75) <
                            0.01 &&
                            second.Monitor.IsStale &&
                            second.Monitor.SampleStatus ==
                            Text("SessionMonitorPaused"),
                        "Switching back did not restore independent samples.",
                        WaitTimeout);
                    Assert.AreEqual(
                        50d,
                        second.Monitor.Memory.Value,
                        0.01);
                }
                finally
                {
                    await workspace.DisposeAsync();
                    window.Close();
                    Dispatcher.UIThread.RunJobs();
                }
            });
        }
        finally
        {
            service.Dispose();
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(testDirectory))
            {
                Directory.Delete(testDirectory, recursive: true);
            }
        }
    }

    [TestMethod]
    public async Task PartialFailures_ShowMetricReasons_AndKeepHealthyCards()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var host = CreateHost("monitor-partial", "192.0.2.181");
            var connection = new FixedCommandConnection(
                (action, _, token) =>
                {
                    token.ThrowIfCancellationRequested();
                    return action switch
                    {
                        SshFixedAction.Uptime => ValueTask.FromResult(
                            new SshCommandResult(
                                1,
                                string.Empty,
                                "Permission denied",
                                null,
                                false)),
                        SshFixedAction.LoadAverage => ValueTask.FromResult(
                            Success("not-a-load-sample")),
                        SshFixedAction.CpuStatistics => ValueTask.FromResult(
                            Success(CpuOutput)),
                        SshFixedAction.MemoryInfo => ValueTask.FromResult(
                            Success(MemoryOutput("2000000"))),
                        SshFixedAction.ProcessList => ValueTask.FromException<SshCommandResult>(
                            new HostConnectionException(
                                HostConnectionError.Timeout,
                                "Timed out")),
                        SshFixedAction.NetworkCounters =>
                            ValueTask.FromException<SshCommandResult>(
                                new NotSupportedException()),
                        SshFixedAction.DiskUsage => ValueTask.FromResult(
                            new SshCommandResult(
                                2,
                                string.Empty,
                                "Unavailable",
                                null,
                                false)),
                        _ => throw new ArgumentOutOfRangeException(nameof(action)),
                    };
                });
            var session = new SshSessionTabViewModel(
                host,
                FactoryFor(connection));
            try
            {
                session.IsMonitorVisible = true;
                await session.ConnectAsync().WaitAsync(WaitTimeout);
                await WaitForSampleAsync(session.Monitor);

                var monitor = session.Monitor;
                Assert.AreEqual(
                    Text("SessionMonitorPermissionDenied"),
                    monitor.UptimeValue);
                Assert.AreEqual(
                    Text("SessionMonitorMalformed"),
                    monitor.LoadValue);
                Assert.IsTrue(monitor.Memory.IsValueVisible);
                Assert.AreEqual(75d, monitor.Memory.Value, 0.01);
                Assert.IsTrue(monitor.Swap.IsValueVisible);
                Assert.AreEqual(0, monitor.Processes.Count);
                Assert.IsTrue(monitor.HasNoProcesses);
                Assert.AreEqual(
                    Text("SessionMonitorTimedOut"),
                    monitor.ProcessNotice);

                Assert.AreEqual(
                    Text("SessionMonitorUnsupported"),
                    monitor.NetworkName);
                Assert.AreEqual(
                    Text("SessionMonitorUnsupported"),
                    monitor.ReceivedRate);
                Assert.AreEqual(
                    Text("SessionMonitorUnsupported"),
                    monitor.TransmittedRate);
                Assert.AreEqual(0, monitor.Disks.Count);
                Assert.IsTrue(monitor.HasNoDisks);
                Assert.AreEqual(
                    Text("SessionMonitorUnavailable"),
                    monitor.DiskNotice);
                Assert.AreEqual(
                    Text("SessionMonitorPartial"),
                    monitor.SampleStatus);
            }
            finally
            {
                await session.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task PauseAndResume_KeepLastSampleStale_UntilFreshSampleCompletes()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var host = CreateHost("monitor-pause", "192.0.2.182");
            var secondSampleBlocked = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var secondSampleCanceled = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var sampleIndex = 0;
            var connection = new FixedCommandConnection(
                async (action, _, token) =>
                {
                    if (action == SshFixedAction.Uptime)
                    {
                        Interlocked.Increment(ref sampleIndex);
                    }

                    if (Volatile.Read(ref sampleIndex) == 2 &&
                        action == SshFixedAction.LoadAverage)
                    {
                        secondSampleBlocked.TrySetResult();
                        try
                        {
                            await Task.Delay(
                                Timeout.InfiniteTimeSpan,
                                token);
                        }
                        catch (OperationCanceledException)
                        {
                            secondSampleCanceled.TrySetResult();
                            throw;
                        }
                    }

                    return action == SshFixedAction.MemoryInfo &&
                           Volatile.Read(ref sampleIndex) > 1
                        ? Success(MemoryOutput("4000000"))
                        : await SuccessfulSampleAsync(action, 0, token);
                });
            var session = new SshSessionTabViewModel(
                host,
                FactoryFor(connection));
            try
            {
                session.IsMonitorVisible = true;
                await session.ConnectAsync().WaitAsync(WaitTimeout);
                await WaitForLiveAsync(session.Monitor);

                var monitor = session.Monitor;
                var firstTime = monitor.SampleTimeLabel;
                var firstUptime = monitor.UptimeValue;
                Assert.AreEqual(75d, monitor.Memory.Value, 0.01);

                monitor.SetHostActive(false);
                Assert.IsTrue(monitor.IsStale);
                Assert.AreEqual(
                    Text("SessionMonitorPaused"),
                    monitor.SampleStatus);
                Assert.IsTrue(monitor.ContentOpacity < 1);
                Assert.AreEqual(firstTime, monitor.SampleTimeLabel);

                monitor.SetHostActive(true);
                Assert.IsTrue(monitor.IsStale);
                Assert.AreEqual(
                    Text("SessionMonitorUpdating"),
                    monitor.SampleStatus);
                Assert.AreEqual(firstUptime, monitor.UptimeValue);

                await secondSampleBlocked.Task.WaitAsync(WaitTimeout);
                monitor.SetHostActive(false);
                await secondSampleCanceled.Task.WaitAsync(WaitTimeout);
                Assert.IsTrue(monitor.IsStale);
                Assert.AreEqual(
                    Text("SessionMonitorPaused"),
                    monitor.SampleStatus);
                Assert.AreEqual(firstTime, monitor.SampleTimeLabel);
                Assert.AreEqual(75d, monitor.Memory.Value, 0.01);

                monitor.SetHostActive(true);
                Assert.AreEqual(
                    Text("SessionMonitorUpdating"),
                    monitor.SampleStatus);
                await WaitUntilAsync(
                    () =>
                        !monitor.IsStale &&
                        monitor.SampleStatus == Text("SessionMonitorLive") &&
                        Math.Abs(monitor.Memory.Value - 50) < 0.01,
                    "The monitor did not replace the stale sample after resuming.");
                Assert.AreEqual(1d, monitor.ContentOpacity, 0.001);
            }
            finally
            {
                await session.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task UnsupportedConnection_StillOpensMonitor_WithoutStartingCommands()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var host = CreateHost("monitor-unsupported", "192.0.2.183");
            var connection = new FixedCommandConnection(
                SuccessfulSampleAsync,
                canRunFixedCommands: false);
            var session = new SshSessionTabViewModel(
                host,
                FactoryFor(connection));
            try
            {
                Assert.IsTrue(session.CanToggleMonitor);
                session.IsMonitorVisible = true;
                await session.ConnectAsync().WaitAsync(WaitTimeout);

                var monitor = session.Monitor;
                await WaitUntilAsync(
                    () => monitor.SampleStatus ==
                          Text("SessionMonitorUnsupported"),
                    "The unsupported monitoring state was not shown.");
                Assert.IsTrue(session.CanToggleMonitor);
                Assert.IsFalse(monitor.IsStale);
                Assert.AreEqual(
                    Text("SessionMonitorNoSample"),
                    monitor.SampleTimeLabel);
                Assert.AreEqual(0, connection.Commands.Count);
            }
            finally
            {
                await session.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task LanguageSwitch_RefreshesUnsupportedMonitorWithoutReconnect()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var host = CreateHost("monitor-language", "192.0.2.187");
            var connection = new FixedCommandConnection(
                SuccessfulSampleAsync,
                canRunFixedCommands: false);
            var session = new SshSessionTabViewModel(
                host,
                FactoryFor(connection));
            var runtime = GetRuntime(session);
            var window = new Window
            {
                Width = 900,
                Height = 700,
                Content = new SshSessionView
                {
                    DataContext = session,
                },
            };

            try
            {
                session.IsMonitorVisible = true;
                window.Show();
                await session.ConnectAsync().WaitAsync(WaitTimeout);
                var generation = runtime.Generation;
                await WaitUntilAsync(
                    () =>
                    {
                        var view = FindMonitorView(
                            window,
                            session.Monitor);
                        return view is not null &&
                               view.GetVisualDescendants()
                                   .OfType<Arc.ScrollArea>()
                                   .Any(scroll =>
                                       scroll.Label ==
                                       Text("SessionMonitor")) &&
                               HasText(
                                   view,
                                   Text("SessionMonitorUnsupported")) &&
                               HasText(
                                   view,
                                   Text("SessionMonitorNoSample")) &&
                               HasText(
                                   view,
                                   Text("SessionMonitorProcess"));
                    },
                    "The unsupported monitor did not render in English.");

                var monitor = session.Monitor;
                var monitorView = FindMonitorView(window, monitor);
                Assert.IsNotNull(monitorView);
                Assert.AreEqual(0, connection.Commands.Count);
                var chinese = CultureInfo.GetCultureInfo("zh-Hans");
                Strings.UseCulture(chinese);
                await WaitUntilAsync(
                    () =>
                    {
                        Dispatcher.UIThread.RunJobs();
                        return monitorView.GetVisualDescendants()
                                   .OfType<Arc.ScrollArea>()
                                   .Any(scroll =>
                                       scroll.Label ==
                                       Strings.Get(
                                           "SessionMonitor",
                                           chinese)) &&
                               HasText(
                                   monitorView,
                                   Strings.Get(
                                       "SessionMonitorUnsupported",
                                       chinese)) &&
                               HasText(
                                   monitorView,
                                   Strings.Get(
                                       "SessionMonitorNoSample",
                                       chinese)) &&
                               HasText(
                                   monitorView,
                                   Strings.Get(
                                       "SessionMonitorProcess",
                                       chinese));
                    },
                    "The existing unsupported monitor did not refresh.");

                Assert.AreSame(monitor, session.Monitor);
                Assert.AreSame(runtime, GetRuntime(session));
                Assert.AreEqual(generation, runtime.Generation);
                Assert.AreEqual(SshSessionState.Connected, session.State);
                Assert.AreEqual(
                    Strings.Get("SessionMonitorUnsupported", chinese),
                    monitor.SampleStatus);
                Assert.AreEqual(
                    Strings.Get("SessionMonitorNoSample", chinese),
                    monitor.SampleTimeLabel);
                Assert.AreEqual(0, connection.Commands.Count);
            }
            finally
            {
                window.Close();
                await session.DisposeAsync();
                Dispatcher.UIThread.RunJobs();
                Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            }
        });
    }

    [TestMethod]
    public async Task Reconnect_ClearsOldGeneration_ThenClosingLastPaneKeepsNewSampleStale()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var host = CreateHost("monitor-reconnect", "192.0.2.184");
            var first = new FixedCommandConnection(SuccessfulSampleAsync);
            var factory = FactoryFor(first);
            var session = new SshSessionTabViewModel(host, factory);
            try
            {
                session.IsMonitorVisible = true;
                await session.ConnectAsync().WaitAsync(WaitTimeout);
                await WaitForLiveAsync(session.Monitor);

                var monitor = session.Monitor;
                var firstTime = monitor.SampleTimeLabel;
                await GetRuntime(session).DisconnectAsync();
                await WaitUntilAsync(
                    () => session.State == SshSessionState.Disconnected &&
                          monitor.IsStale,
                    "Disconnecting the session did not mark the sample stale.");
                Assert.AreEqual(firstTime, monitor.SampleTimeLabel);
                Assert.AreEqual(75d, monitor.Memory.Value, 0.01);
                Assert.IsTrue(monitor.Processes.Count > 0);

                var connectionGate = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                var second = new FixedCommandConnection(
                    (action, _, token) => action == SshFixedAction.MemoryInfo
                        ? ValueTask.FromResult(
                            Success(MemoryOutput("4000000")))
                        : SuccessfulSampleAsync(action, 0, token));
                factory.Enqueue(
                    async (_, _, _, token) =>
                    {
                        await connectionGate.Task.WaitAsync(token);
                        return second;
                    });
                var oldGeneration = session.Generation;
                var reconnectTask =
                    session.ReconnectCommand.ExecuteAsync(null);
                await WaitUntilAsync(
                    () =>
                        session.State == SshSessionState.Reconnecting &&
                        monitor.SampleTimeLabel ==
                        Text("SessionMonitorNoSample"),
                    "The reconnect generation did not clear the old sample.");

                Assert.AreEqual(
                    Text("SessionMonitorNoSample"),
                    monitor.SampleTimeLabel);
                Assert.AreEqual(0, monitor.Processes.Count);
                Assert.AreEqual(0, monitor.Disks.Count);
                Assert.IsFalse(monitor.IsStale);
                Assert.IsFalse(monitor.Memory.IsValueVisible);

                connectionGate.SetResult();
                await reconnectTask.WaitAsync(WaitTimeout);
                await WaitUntilAsync(
                    () =>
                        session.IsConnected &&
                        session.Generation > oldGeneration &&
                        !monitor.IsStale &&
                        monitor.SampleStatus == Text("SessionMonitorLive") &&
                        Math.Abs(monitor.Memory.Value - 50) < 0.01,
                    "The reconnected generation did not produce a fresh sample.");

                var lastTime = monitor.SampleTimeLabel;
                var lastMemory = monitor.Memory.Value;
                var lastProcesses = monitor.Processes.Count;
                var commands = second.Commands.Count;
                await session
                    .ClosePaneAsync(session.Panes.Single())
                    .WaitAsync(WaitTimeout);
                await WaitUntilAsync(
                    () => session.State == SshSessionState.Closed &&
                          monitor.IsStale,
                    "Closing the final pane did not mark the last sample stale.");
                Assert.AreEqual(lastTime, monitor.SampleTimeLabel);
                Assert.AreEqual(lastMemory, monitor.Memory.Value, 0.001);
                Assert.AreEqual(lastProcesses, monitor.Processes.Count);
                Assert.AreEqual(
                    Text("SessionMonitorStale"),
                    monitor.SampleStatus);
                Assert.IsFalse(monitor.IsConnected);
                Assert.IsFalse(session.CanToggleMonitor);
                await Task.Delay(200);
                Assert.AreEqual(commands, second.Commands.Count);
            }
            finally
            {
                await session.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task LateOldGenerationSample_DoesNotOverwriteReconnectedMonitor()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var host = CreateHost(
                "monitor-late-generation",
                "192.0.2.188");
            var oldSampleIndex = 0;
            var oldSampleBlocked = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseOldSample = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource? releaseNewSample = null;
            var oldConnection = new FixedCommandConnection(
                async (action, _, token) =>
                {
                    if (action == SshFixedAction.Uptime)
                    {
                        Interlocked.Increment(ref oldSampleIndex);
                    }

                    var sample = Volatile.Read(ref oldSampleIndex);
                    if (sample >= 2 &&
                        action == SshFixedAction.DiskUsage &&
                        oldSampleBlocked.TrySetResult())
                    {
                        await releaseOldSample.Task;
                        return Success(DiskOutput);
                    }

                    token.ThrowIfCancellationRequested();
                    return await SampleWithMemoryAsync(
                        action,
                        sample >= 2 ? "1000000" : "2000000",
                        token);
                });
            var factory = FactoryFor(oldConnection);
            var session = new SshSessionTabViewModel(host, factory);
            try
            {
                session.IsMonitorVisible = true;
                await session.ConnectAsync().WaitAsync(WaitTimeout);
                await WaitForLiveAsync(session.Monitor);
                Assert.AreEqual(
                    75d,
                    session.Monitor.Memory.Value,
                    0.01);

                session.Monitor.SetHostActive(false);
                session.Monitor.SetHostActive(true);
                await oldSampleBlocked.Task.WaitAsync(WaitTimeout);
                await GetRuntime(session)
                    .DisconnectAsync()
                    .AsTask()
                    .WaitAsync(WaitTimeout);
                await WaitUntilAsync(
                    () =>
                        session.State == SshSessionState.Disconnected &&
                        session.Monitor.IsStale,
                    "The old generation did not disconnect cleanly.",
                    WaitTimeout);

                var oldGeneration = session.Generation;
                var newSampleBlocked = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                var newReleaseSample = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                releaseNewSample = newReleaseSample;
                var newConnection = new FixedCommandConnection(
                    async (action, _, token) =>
                    {
                        if (action == SshFixedAction.DiskUsage &&
                            newSampleBlocked.TrySetResult())
                        {
                            await newReleaseSample.Task;
                            return Success(DiskOutput);
                        }

                        token.ThrowIfCancellationRequested();
                        return await SampleWithMemoryAsync(
                            action,
                            "4000000",
                            token);
                    });
                factory.Enqueue(
                    (_, _, _, _) =>
                        ValueTask.FromResult<ISshSessionConnection>(
                            newConnection));
                var reconnectTask =
                    session.ReconnectCommand.ExecuteAsync(null);
                await WaitUntilAsync(
                    () =>
                        session.IsConnected &&
                        session.Generation > oldGeneration,
                    "The new generation did not connect.",
                    WaitTimeout);

                var monitor = session.Monitor;
                Assert.AreEqual(
                    Text("SessionMonitorNoSample"),
                    monitor.SampleTimeLabel);
                Assert.IsFalse(monitor.Memory.IsValueVisible);

                releaseOldSample.TrySetResult();
                await newSampleBlocked.Task.WaitAsync(WaitTimeout);
                Assert.AreEqual(
                    Text("SessionMonitorNoSample"),
                    monitor.SampleTimeLabel);
                Assert.IsFalse(monitor.Memory.IsValueVisible);
                Assert.IsFalse(monitor.HasProcesses);
                Assert.IsFalse(monitor.HasDisks);

                newReleaseSample.TrySetResult();
                await reconnectTask.WaitAsync(WaitTimeout);
                await WaitUntilAsync(
                    () =>
                        monitor.SampleStatus ==
                        Text("SessionMonitorLive") &&
                        !monitor.IsStale &&
                        Math.Abs(monitor.Memory.Value - 50) < 0.01,
                    "The new generation did not publish its own sample.",
                    WaitTimeout);
                Assert.AreNotEqual(
                    Text("SessionMonitorNoSample"),
                    monitor.SampleTimeLabel);
            }
            finally
            {
                releaseOldSample.TrySetResult();
                releaseNewSample?.TrySetResult();
                await session.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task Window_KeepsMonitorBesideTerminalAndAboveFileDock_AtBothWidths()
    {
        var testDirectory = Path.Combine(
            Path.GetTempPath(),
            "NestDeck.UI.Tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(testDirectory);
        var service = HostLibraryService.CreateDefault(
            Path.Combine(testDirectory, "remote.db"));
        try
        {
            await RunUiAsync(async () =>
            {
                UseTestTheme();
                var host = CreateHost(
                    "monitor-workspace",
                    "192.0.2.185",
                    openFiles: false,
                    startupPath: "/");
                var sshFactory = FactoryFor(
                    new FixedCommandConnection(SuccessfulSampleAsync));
                var remote = new UiSftpDirectorySession
                {
                    WorkingDirectory = "/",
                };
                remote.SetEntries("/");
                var sftpFactory = new UiSftpConnectionFactory();
                sftpFactory.EnqueueSession(remote);
                var workspace = new WorkspaceViewModel(
                    service,
                    sshFactory,
                    filesFactory: sftpFactory);
                var session = new SshSessionTabViewModel(
                    host,
                    sshFactory,
                    filesFactory: sftpFactory);
                workspace.AddSession(session);
                workspace.SelectedSession = session;
                var window = new WorkspaceWindow(workspace)
                {
                    Width = 1440,
                    Height = 900,
                };
                try
                {
                    window.Show();
                    Dispatcher.UIThread.RunJobs();
                    session.IsMonitorVisible = true;
                    await session.ConnectAsync().WaitAsync(WaitTimeout);
                    await WaitForLiveAsync(session.Monitor);
                    await session
                        .ToggleFilesCommand.ExecuteAsync(null)
                        .WaitAsync(WaitTimeout);
                    await WaitUntilAsync(
                        () => session.IsFileDockVisible &&
                              session.Files is { Pane.IsReady: true },
                        "The file dock did not become ready.");
                    await WaitUntilAsync(
                        () =>
                        {
                            var view = FindMonitorView(window, session.Monitor);
                            return view is
                                   {
                                       IsEffectivelyVisible: true
                                   } &&
                                   view.GetVisualDescendants()
                                       .OfType<Arc.Card>()
                                       .Count() == 4;
                        },
                        "The monitor view did not render four cards.");

                    var sessionView = window.GetVisualDescendants()
                        .OfType<SshSessionView>()
                        .Single(view =>
                            ReferenceEquals(view.DataContext, session));
                    var monitorView = FindMonitorView(
                        window,
                        session.Monitor);
                    Assert.IsNotNull(monitorView);
                    Assert.AreSame(session.Monitor, monitorView.DataContext);

                    AssertLayout(
                        sessionView,
                        expectedMonitorWidth: 224,
                        expectedFileDockHeight: 216);

                    var button = FindNamed<Button>(
                        window,
                        "SessionMonitorButton");
                    Assert.IsInstanceOfType<Arc.Button>(button);
                    Assert.AreEqual(32d, button.Bounds.Width, 0.01);
                    Assert.AreEqual(32d, button.Bounds.Height, 0.01);
                    Assert.IsTrue(button.IsEnabled);
                    Assert.IsTrue(button.Classes.Contains("expanded"));

                    window.Width = 900;
                    window.Height = 600;
                    await WaitUntilAsync(
                        () =>
                            Math.Abs(window.ClientSize.Width - 900) <= 0.5 &&
                            Math.Abs(window.ClientSize.Height - 600) <= 0.5 &&
                            Math.Abs(
                                FindNamed<Border>(
                                    window,
                                    "MonitorDockHost").Bounds.Width -
                                204) <= 0.5,
                        "The monitor did not reach the narrow layout.");
                    AssertLayout(
                        sessionView,
                        expectedMonitorWidth: 204,
                        expectedFileDockHeight: 200);

                    await WaitUntilAsync(
                        () => TryGetHittableButtonPoint(
                            window,
                            button,
                            out _),
                        "The monitor button did not become hittable at the narrow width.");
                    ClickButton(window, button);
                    await WaitUntilAsync(
                        () =>
                            !session.IsMonitorVisible &&
                            !FindNamed<Border>(
                                window,
                                "MonitorDockHost").IsVisible,
                        "The monitor button did not hide the dock.");
                    await WaitUntilAsync(
                        () =>
                        {
                            var root = sessionView.Bounds;
                            var files = BoundsIn(
                                FindNamed<Border>(
                                    window,
                                    "FileDockHost"),
                                sessionView);
                            return files.X <= 0.5 &&
                                   Math.Abs(files.Width - root.Width) <= 1;
                        },
                        "The file dock did not expand after hiding the monitor.");
                    Assert.IsFalse(button.Classes.Contains("expanded"));

                    await WaitUntilAsync(
                        () => TryGetHittableButtonPoint(
                            window,
                            button,
                            out _),
                        "The monitor button did not become hittable after hiding the dock.");
                    ClickButton(window, button);
                    await WaitUntilAsync(
                        () =>
                            session.IsMonitorVisible &&
                            FindNamed<Border>(
                                window,
                                "MonitorDockHost").IsVisible &&
                            button.Classes.Contains("expanded"),
                        "The monitor button did not restore the dock.");
                }
                finally
                {
                    await workspace.DisposeAsync();
                    window.Close();
                    Dispatcher.UIThread.RunJobs();
                }
            });
        }
        finally
        {
            service.Dispose();
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(testDirectory))
            {
                Directory.Delete(testDirectory, recursive: true);
            }
        }
    }

    private static void AssertLayout(
        SshSessionView view,
        double expectedMonitorWidth,
        double expectedFileDockHeight)
    {
        Dispatcher.UIThread.RunJobs();
        var root = view.Bounds;
        var monitorControl = FindNamed<Border>(view, "MonitorDockHost");
        var filesControl = FindNamed<Border>(view, "FileDockHost");
        var scrollControl = FindNamed<Control>(view, "LayoutScroll");
        var statusControl = FindNamed<Border>(view, "SessionStatusRail");
        var monitor = BoundsIn(monitorControl, view);
        var files = BoundsIn(filesControl, view);
        var scroll = BoundsIn(scrollControl, view);
        var status = BoundsIn(statusControl, view);

        Assert.AreEqual(expectedMonitorWidth, monitor.Width, 1);
        Assert.AreEqual(expectedMonitorWidth, scroll.X, 1);
        Assert.AreEqual(expectedMonitorWidth, files.X, 1);
        Assert.AreEqual(status.Top, monitor.Height, 1);
        Assert.AreEqual(expectedFileDockHeight, files.Height, 1);
        Assert.AreEqual(root.Width - expectedMonitorWidth, files.Width, 1);
        Assert.AreEqual(status.Top, files.Bottom, 1);
        Assert.AreEqual(root.Width - monitor.Width, scroll.Width, 1);
        Assert.AreEqual(28d, status.Height, 1);
        Assert.AreEqual(0d, status.Left, 1);
        Assert.AreEqual(root.Width, status.Width, 1);
        Assert.AreEqual(root.Height, status.Bottom, 1);
    }

    private static Rect BoundsIn(Control control, Visual ancestor)
    {
        var origin = control.TranslatePoint(new Point(), ancestor)
            ?? throw new AssertFailedException(
                $"The control '{control.Name}' is not in the visual tree.");
        return new Rect(origin, control.Bounds.Size);
    }

    private static SshMonitorView? FindMonitorView(
        Visual root,
        SshMonitorViewModel monitor)
    {
        return root.GetVisualDescendants()
            .OfType<SshMonitorView>()
            .SingleOrDefault(view =>
                ReferenceEquals(view.DataContext, monitor));
    }

    private static T FindNamed<T>(Visual root, string name)
        where T : Control
    {
        return root.GetVisualDescendants()
            .OfType<T>()
            .SingleOrDefault(control => control.Name == name)
            ?? throw new AssertFailedException(
                $"The control '{name}' was not found.");
    }

    private static void ClickButton(Window window, Control button)
    {
        Dispatcher.UIThread.RunJobs();
        Assert.IsTrue(
            TryGetHittableButtonPoint(window, button, out var point),
            $"The {button.Name ?? button.GetType().Name} button is not hittable.");
        window.MouseDown(
            point,
            MouseButton.Left,
            RawInputModifiers.None);
        window.MouseUp(
            point,
            MouseButton.Left,
            RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
    }

    private static bool TryGetHittableButtonPoint(
        Window window,
        Control button,
        out Point point)
    {
        point = default;
        if (!button.IsEffectivelyVisible ||
            !button.IsEnabled ||
            !button.IsHitTestVisible ||
            button.Bounds.Width <= 0.5 ||
            button.Bounds.Height <= 0.5 ||
            button.TranslatePoint(
                new Point(
                    button.Bounds.Width / 2,
                    button.Bounds.Height / 2),
                window) is not { } centre)
        {
            return false;
        }

        point = centre;
        var hit = window.InputHitTest(point) as Visual;
        return hit is not null &&
               (ReferenceEquals(hit, button) ||
                hit.GetVisualAncestors().Any(ancestor =>
                    ReferenceEquals(ancestor, button)));
    }

    private static Button FindButtonByAutomationName(
        Visual root,
        string name)
    {
        return root.GetVisualDescendants()
            .OfType<Button>()
            .SingleOrDefault(button =>
                button.IsEffectivelyVisible &&
                AutomationProperties.GetName(button) == name)
            ?? throw new AssertFailedException(
                $"The button '{name}' was not found.");
    }

    private static async Task AssertNoNewCommandsAsync(
        FixedCommandConnection connection,
        string failureMessage)
    {
        await Task.Delay(200);
        var count = connection.Commands.Count;
        await Task.Delay(400);
        Assert.AreEqual(
            count,
            connection.Commands.Count,
            failureMessage);
    }

    private static async Task WaitUntilLiveMemoryAsync(
        SshMonitorViewModel monitor,
        double expectedPercent)
    {
        await WaitUntilAsync(
            () =>
                monitor.SampleStatus == Text("SessionMonitorLive") &&
                !monitor.IsStale &&
                Math.Abs(monitor.Memory.Value - expectedPercent) < 0.01,
            $"The monitor did not show {expectedPercent:0.##}% memory.",
            WaitTimeout);
    }

    private static async Task WaitForSampleAsync(
        SshMonitorViewModel monitor)
    {
        await WaitUntilAsync(
            () => monitor.SampleTimeLabel !=
                  Text("SessionMonitorNoSample"),
            "The monitor did not accept a sample.");
    }

    private static async Task WaitForLiveAsync(
        SshMonitorViewModel monitor)
    {
        await WaitUntilAsync(
            () =>
                monitor.SampleStatus == Text("SessionMonitorLive") &&
                !monitor.IsStale,
            "The monitor did not reach the live state.");
    }

    private static async Task WaitUntilAsync(
        Func<bool> condition,
        string failureMessage,
        TimeSpan? timeout = null)
    {
        var limit = timeout ?? WaitTimeout;
        var stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            if (stopwatch.Elapsed > limit)
            {
                Assert.Fail(failureMessage);
            }

            await Task.Delay(25);
        }
    }

    private static bool TerminalTextRendered(
        Window window,
        SshSessionTabViewModel session,
        string text)
    {
        return session.Panes.Count == 1 &&
               window.GetVisualDescendants()
                   .OfType<SshTerminalPaneView>()
                   .Count() == 1 &&
               session.Panes[0].Snapshot is { } snapshot &&
               snapshot.Rows.Any(row =>
                   RowText(row).Contains(text, StringComparison.Ordinal));
    }

    private static bool HasText(Visual root, string text)
    {
        return root.GetVisualDescendants()
            .OfType<TextBlock>()
            .Any(block =>
                block.IsEffectivelyVisible &&
                block.Text == text);
    }

    private static bool HasRenderedMarkdownText(Visual root, string text)
    {
        return root.GetVisualDescendants()
            .OfType<StreamMark.Avalonia.Rendering.TextSegmentView>()
            .Any(segment =>
                segment.IsEffectivelyVisible &&
                segment.Content.Text.Contains(
                    text,
                    StringComparison.Ordinal));
    }

    private static string RowText(RowSnapshot row)
    {
        var text = new StringBuilder(row.Cells.Length);
        for (var index = 0; index < row.Cells.Length; index++)
        {
            text.Append(row.TextAt(index) ?? " ");
        }

        return text.ToString();
    }

    private static async Task RunUiAsync(Func<Task> action)
    {
        await UiTestRunner.RunAsync(action);
    }

    private static void UseTestTheme()
    {
        Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
        Palette.Apply(dark: false);
    }

    private static string Text(string key) => Strings.Get(key);

    private static void SaveWindowSnapshot(
        Window window,
        string directory,
        string name)
    {
        Dispatcher.UIThread.RunJobs();
        var size = new PixelSize(
            Math.Max(1, (int)Math.Round(window.ClientSize.Width)),
            Math.Max(1, (int)Math.Round(window.ClientSize.Height)));
        using var frame = new RenderTargetBitmap(size);
        frame.Render(window);
        frame.Save(
            Path.Combine(directory, $"{name}.png"),
            PngBitmapEncoderOptions.Default);
    }

    private static string GetSnapshotDirectory()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null &&
               !File.Exists(Path.Combine(
                   directory.FullName,
                   "NestDeck.slnx")))
        {
            directory = directory.Parent;
        }

        var snapshotDirectory = Path.Combine(
            directory?.FullName
                ?? throw new AssertFailedException(
                    "The repository root was not found."),
            "artifacts",
            "ui-snapshots");
        Directory.CreateDirectory(snapshotDirectory);
        return snapshotDirectory;
    }

    private static HostProfile CreateHost(
        string name,
        string address,
        bool openFiles = false,
        string startupPath = "/")
    {
        return new HostProfile
        {
            Name = name,
            Address = address,
            Port = 22,
            Username = "operator",
            Protocol = ConnectionProtocol.Ssh,
            Tags = [],
            Notes = string.Empty,
            SshOptions = new SshOptions
            {
                OpenSftpOnConnected = openFiles,
                SftpStartupPath = startupPath,
            },
        };
    }

    private static SshSessionRuntime GetRuntime(
        SshSessionTabViewModel session)
    {
        return (SshSessionRuntime?)typeof(SshSessionTabViewModel)
            .GetField(
                "_runtime",
                BindingFlags.Instance | BindingFlags.NonPublic)
            ?.GetValue(session)
            ?? throw new AssertFailedException(
                "The SSH runtime was not available.");
    }

    private static UiSshConnectionFactory FactoryFor(
        FixedCommandConnection connection)
    {
        var factory = new UiSshConnectionFactory();
        factory.Enqueue(
            (_, _, _, _) =>
                ValueTask.FromResult<ISshSessionConnection>(connection));
        return factory;
    }

    private static ValueTask<SshCommandResult> TrendingSampleAsync(
        SshFixedAction action,
        int sample,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var userTicks = sample * 100 + sample % 2 * 70;
        var received = sample * 4096 + sample % 2 * 1024;
        string? output = action switch
        {
            SshFixedAction.CpuStatistics => string.Create(
                CultureInfo.InvariantCulture,
                $"cpu  {userTicks} 0 {sample * 100} {sample * 800} 0 0 0 0 0 0\n" +
                $"cpu0 {userTicks} 0 {sample * 100} {sample * 800} 0 0 0 0 0 0\n"),
            SshFixedAction.NetworkCounters => string.Create(
                CultureInfo.InvariantCulture,
                $"""
                Inter-| Receive | Transmit
                 face |bytes packets errs drop fifo frame compressed multicast|bytes packets errs drop fifo colls carrier compressed
                    lo: 100 1 0 0 0 0 0 0 100 1 0 0 0 0 0 0
                  eth0: {received} 1 0 0 0 0 0 0 {sample * 2048} 1 0 0 0 0 0 0
                """),
            SshFixedAction.MemoryInfo => MemoryOutput("2000000"),
            _ => null,
        };
        return output is null
            ? SuccessfulSampleAsync(action, 0, cancellationToken)
            : ValueTask.FromResult(Success(output));
    }

    private static ValueTask<SshCommandResult> SampleWithMemoryAsync(
        SshFixedAction action,
        string availableKilobytes,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return action == SshFixedAction.MemoryInfo
            ? ValueTask.FromResult(
                Success(MemoryOutput(availableKilobytes)))
            : SuccessfulSampleAsync(action, 0, cancellationToken);
    }

    private static ValueTask<SshCommandResult> SuccessfulSampleAsync(
        SshFixedAction action,
        int _,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var output = action switch
        {
            SshFixedAction.Uptime => "172800.00 1000.00\n",
            SshFixedAction.LoadAverage => "1.25 0.75 0.50 1/100 1234\n",
            SshFixedAction.CpuStatistics => CpuOutput,
            SshFixedAction.MemoryInfo => MemoryOutput("2000000"),
            SshFixedAction.ProcessList =>
                "1 alpha 10.0 1000\n" +
                "2 beta 8.5 2048\n" +
                "3 gamma 4.0 512\n" +
                "4 delta 1.0 256\n",
            SshFixedAction.NetworkCounters =>
                "Inter-| Receive | Transmit\n" +
                " face |bytes packets errs drop fifo frame compressed multicast|bytes packets errs drop fifo colls carrier compressed\n" +
                "    lo: 100 1 0 0 0 0 0 0 100 1 0 0 0 0 0 0\n" +
                "  eth0: 2048 1 0 0 0 0 0 0 4096 1 0 0 0 0 0 0\n",
            SshFixedAction.DiskUsage => DiskOutput,
            _ => throw new ArgumentOutOfRangeException(nameof(action)),
        };
        return ValueTask.FromResult(Success(output));
    }

    private static string MemoryOutput(string availableKilobytes) =>
        "MemTotal:        8000000 kB\n" +
        $"MemAvailable:    {availableKilobytes} kB\n" +
        "SwapTotal:       1000000 kB\n" +
        "SwapFree:         400000 kB\n";

    private const string CpuOutput =
        "cpu  100 0 100 800 0 0 0 0 0 0\n" +
        "cpu0 100 0 100 800 0 0 0 0 0 0\n";

    private const string DiskOutput =
        "Filesystem 1024-blocks Used Available Capacity Mounted on\n" +
        "/dev/sda1 100000 25000 75000 25% /\n";

    private static SshCommandResult Success(string output) =>
        new(0, output, string.Empty, null, false);

    private sealed class FixedCommandConnection(
        Func<SshFixedAction, int, CancellationToken, ValueTask<SshCommandResult>>
            handler,
        bool canRunFixedCommands = true,
        string? terminalOutput = null,
        int terminalCount = 1)
        : ISshFixedCommandSession
    {
        private readonly FakeSshTerminalChannel[] _channels =
            Enumerable.Range(0, terminalCount)
                .Select(_ => new FakeSshTerminalChannel(terminalOutput))
                .ToArray();
        private readonly List<SshFixedAction> _commands = [];
        private readonly object _gate = new();
        private int _disposed;
        private int _invocations;
        private int _maxConcurrent;
        private int _running;
        private int _terminalIndex;

        public bool CanRunFixedCommands { get; } = canRunFixedCommands;

        public bool IsConnected => Volatile.Read(ref _disposed) == 0;

        public IReadOnlyList<SshFixedAction> Commands
        {
            get
            {
                lock (_gate)
                {
                    return _commands.ToArray();
                }
            }
        }

        public int MaxConcurrent
        {
            get
            {
                lock (_gate)
                {
                    return _maxConcurrent;
                }
            }
        }

        public ValueTask<ISshTerminalChannel> OpenTerminalAsync(
            PtySize size,
            CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(
                Volatile.Read(ref _disposed) != 0,
                this);
            cancellationToken.ThrowIfCancellationRequested();
            var index = Interlocked.Increment(ref _terminalIndex) - 1;
            if ((uint)index >= _channels.Length)
            {
                throw new InvalidOperationException(
                    "The fixed SSH connection has no terminal channel left.");
            }

            return ValueTask.FromResult<ISshTerminalChannel>(_channels[index]);
        }

        public async ValueTask<SshCommandResult> RunFixedAsync(
            SshFixedAction action,
            CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(
                Volatile.Read(ref _disposed) != 0,
                this);
            cancellationToken.ThrowIfCancellationRequested();
            var invocation = Interlocked.Increment(ref _invocations);
            var running = Interlocked.Increment(ref _running);
            lock (_gate)
            {
                _commands.Add(action);
                _maxConcurrent = Math.Max(_maxConcurrent, running);
            }

            try
            {
                return await handler(action, invocation, cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Decrement(ref _running);
            }
        }

        public async ValueTask DisposeAsync()
        {
            Interlocked.Exchange(ref _disposed, 1);
            foreach (var channel in _channels)
            {
                await channel.DisposeAsync();
            }
        }
    }

    private sealed class SshActionChatTransport : IAiChatStreamer, IAiSshActionChatClient
    {
        private readonly List<AiRequest> _textRequests = [];
        private int _textRequestCount;

        public AiSshActionKind Kind { get; set; } = AiSshActionKind.ServerStatus;

        public string? Name { get; set; }

        public string? Command { get; set; }

        public int? TimeoutSeconds { get; set; }

        public string? Purpose { get; set; }

        public bool RejectTools { get; set; }

        public bool ProposeNextStep { get; set; }

        public string? ProposedWorkingDirectory { get; set; }

        public bool RequiresWorkingDirectory { get; private set; }

        public Exception? TextException { get; set; }

        public string ReviewAnswer { get; set; } = "ASK_USER";

        public List<AiRequest> Reviews { get; } = [];

        public string TextAnswer { get; set; } = "Text answer";

        public IReadOnlyList<AiRequest> TextRequests => _textRequests;

        public int TextRequestCount => Volatile.Read(ref _textRequestCount);

        public async IAsyncEnumerable<string> StreamAsync(
            AiRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
        {
            Assert.IsTrue(request.SystemPrompt!.Contains("You have no tools", StringComparison.Ordinal));
            await Task.CompletedTask;
            token.ThrowIfCancellationRequested();
            if (request.SystemPrompt.Contains("LOW_RISK", StringComparison.Ordinal))
            {
                Reviews.Add(request);
                yield return ReviewAnswer;
                yield break;
            }
            yield return RecordAnswerRequest(request);
        }

        private string RecordAnswerRequest(AiRequest request)
        {
            _textRequests.Add(request);
            Interlocked.Increment(ref _textRequestCount);
            if (TextException is { } exception)
            {
                throw exception;
            }

            return TextAnswer;
        }

        public Task<AiSshChatTurn> CompleteSshTurnAsync(
            AiRequest request, IReadOnlyList<AiSshActionTool> tools, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (RejectTools)
            {
                throw new AiServiceException(AiErrorCategory.ToolsUnsupported, "Test model rejects tools");
            }

            if (request.Messages[^1].Content.Contains("Approved result:", StringComparison.Ordinal))
            {
                var answer = RecordAnswerRequest(request);
                if (!ProposeNextStep)
                {
                    return Task.FromResult(new AiSshChatTurn(answer, []));
                }

                ProposeNextStep = false;
            }

            var tool = tools.Single(tool => tool.Kind == Kind);
            RequiresWorkingDirectory = tool.RequiresWorkingDirectory;
            return Task.FromResult(new AiSshChatTurn(string.Empty,
                [new AiSshActionCall(
                    tool.Kind,
                    tool.Target,
                    Name,
                    Command,
                    TimeoutSeconds,
                    Purpose,
                    tool.RequiresWorkingDirectory ? ProposedWorkingDirectory : null)]));
        }
    }

    private sealed class ShellCommandConnection : ISshShellCommandSession
    {
        private readonly FakeSshTerminalChannel _channel;
        private readonly Func<
            ShellCommandConnection,
            string,
            string,
            TimeSpan,
            CancellationToken,
            ValueTask<SshCommandResult>> _handler;
        private readonly object _gate = new();
        private readonly List<ShellCommandCall> _calls = [];
        private int _disposed;
        private bool _connected = true;

        public ShellCommandConnection(
            string terminalOutput,
            Func<
                ShellCommandConnection,
                string,
                string,
                TimeSpan,
                CancellationToken,
                ValueTask<SshCommandResult>> handler)
        {
            _channel = new FakeSshTerminalChannel(terminalOutput);
            _handler = handler;
        }

        public bool CanRunShellCommands => IsConnected;

        public bool IsConnected =>
            Volatile.Read(ref _disposed) == 0 && _connected;

        public IReadOnlyList<ShellCommandCall> Calls
        {
            get
            {
                lock (_gate)
                {
                    return _calls.ToArray();
                }
            }
        }

        public void DisconnectTransport() => _connected = false;

        public void EmitTerminalOutput(string text) => _channel.EmitOutput(text);

        public ValueTask<ISshTerminalChannel> OpenTerminalAsync(
            PtySize size,
            CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(
                Volatile.Read(ref _disposed) != 0,
                this);
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult<ISshTerminalChannel>(_channel);
        }

        public ValueTask<SshCommandResult> RunShellCommandAsync(
            string command,
            string workingDirectory,
            TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(
                Volatile.Read(ref _disposed) != 0,
                this);
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                _calls.Add(new ShellCommandCall(
                    command,
                    workingDirectory,
                    timeout));
            }

            return _handler(
                this,
                command,
                workingDirectory,
                timeout,
                cancellationToken);
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _connected = false;
            await _channel.DisposeAsync();
        }
    }

    private sealed record ShellCommandCall(
        string Command,
        string WorkingDirectory,
        TimeSpan Timeout);

    private sealed class SshActionDockerConnection(string containers) : ISshDockerCommandSession
    {
        private readonly FakeSshSessionConnection _connection = new(new FakeSshTerminalChannel());

        public List<(SshDockerCommand Command, string ContainerId)> DockerActions { get; } = [];

        public int ListCount { get; private set; }

        public bool IsConnected => _connection.IsConnected;

        public bool CanRunFixedCommands => true;

        public ValueTask<ISshTerminalChannel> OpenTerminalAsync(PtySize size, CancellationToken token) =>
            _connection.OpenTerminalAsync(size, token);

        public ValueTask<SshCommandResult> RunFixedAsync(SshFixedAction action, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (action == SshFixedAction.ContainerUsage)
            {
                return ValueTask.FromResult(Success(string.Empty));
            }
            Assert.AreEqual(SshFixedAction.ListContainers, action);
            ListCount++;
            return ValueTask.FromResult(Success(containers));
        }

        public ValueTask<SshCommandResult> RunDockerAsync(
            SshDockerCommand command, string containerId, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            DockerActions.Add((command, containerId));
            return ValueTask.FromResult(Success(string.Empty));
        }

        public ValueTask DisposeAsync() => _connection.DisposeAsync();
    }

    private sealed class SshActionEventLog : IEventLogService
    {
        public List<EventStage> Stages { get; } = [];

        public event EventHandler<EventLogWriteFailedEventArgs>? WriteFailed
        {
            add { }
            remove { }
        }

        public Task<IReadOnlyList<EventLogEntry>> QueryAsync(
            EventLogQuery query, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<EventLogEntry>>([]);

        public ValueTask<EventLogWriteResult> RecordAsync(
            EventLogDraft draft, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.AreEqual(EventCategory.AiOperation, draft.Category);
            Stages.Add(draft.Stage);
            return ValueTask.FromResult(EventLogWriteResult.Recorded);
        }

        public Task<int> PurgeExpiredAsync(
            int retentionDays,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(0);
        }
    }
}
