using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using NestDeck.Core.Hosts;
using NestDeck.Data.Hosts;
using NestDeck.Mcp;
using NestDeck.Platform;
using NestDeck.Styles;
using NestDeck.ViewModels.Settings;
using NestDeck.Views.Settings;
using Arc = TKCode.Arc;

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class McpTests
{
    [TestMethod]
    public async Task StdioLaunchesHeadlesslyAndAdvertisesOnlyOfflineTools()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Command = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "NestDeck.exe" : "NestDeck"),
            Arguments = ["--mcp"]
        });
        await using var client = await McpClient.CreateAsync(transport,
            new McpClientOptions { ProtocolVersion = "2025-11-25" }, cancellationToken: timeout.Token);
        Assert.AreEqual("NestDeck", client.ServerInfo?.Name);
        var tools = await client.ListToolsAsync(cancellationToken: timeout.Token);
        string[] expected = ["runtime_snapshot", "list_hosts"];
        CollectionAssert.AreEquivalent(expected, tools.Select(tool => tool.Name).ToArray());
        Assert.IsTrue(tools.All(tool => tool.ProtocolTool.Annotations?.ReadOnlyHint == true));
        await Assert.ThrowsAsync<McpProtocolException>(() =>
            client.CallToolAsync("list_sessions", cancellationToken: timeout.Token).AsTask());
    }

    [TestMethod]
    public async Task HttpRejectsForeignOriginsAndReturnsAnonymizedInventoryAndCachedMetrics()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var databasePath = Path.Combine(directory.FullName, "remote.db");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var token = timeout.Token;
            var hostId = Guid.NewGuid();
            var tab = new McpTab(hostId, ConnectionProtocol.Ssh, true, true,
                new McpSshMetrics(5.5, 38, null, false, "Podman", 2, 1));
            await using var server = new McpHttpServer(new McpTools(databasePath, _ => Task.FromResult(new[] { tab })));
            Assert.IsNull(server.Endpoint);
            await server.ToggleAsync(0);
            var endpoint = new Uri(server.Endpoint!);
            Assert.AreEqual("127.0.0.1", endpoint.Host);
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
            using var origin = new HttpRequestMessage(HttpMethod.Post, endpoint);
            origin.Headers.Add("Origin", "https://example.org");
            using var forbidden = await http.SendAsync(origin, token);
            Assert.AreEqual(HttpStatusCode.Forbidden, forbidden.StatusCode);
            using var spoofed = new HttpRequestMessage(HttpMethod.Post, endpoint);
            spoofed.Headers.Host = "example.org";
            using var rejected = await http.SendAsync(spoofed, token);
            Assert.AreEqual(HttpStatusCode.Forbidden, rejected.StatusCode);

            var transport = new HttpClientTransport(new HttpClientTransportOptions
            {
                Endpoint = endpoint,
                TransportMode = HttpTransportMode.StreamableHttp
            }, http);
            await using var client = await McpClient.CreateAsync(transport, cancellationToken: token);
            var tools = await client.ListToolsAsync(cancellationToken: token);
            string[] expected = ["runtime_snapshot", "list_hosts", "list_sessions"];
            CollectionAssert.AreEquivalent(expected, tools.Select(tool => tool.Name).ToArray());
            var empty = await client.CallToolAsync("list_hosts", cancellationToken: token);
            Assert.AreEqual(0, empty.StructuredContent!.Value.GetProperty("total").GetInt32());
            Assert.IsFalse(File.Exists(databasePath));

            using var store = new SqliteHostStore(databasePath);
            await store.SaveAsync(new HostProfile
            {
                Id = hostId,
                Name = "Private label",
                Address = "private.example.org",
                Port = 22,
                Username = "private-account",
                Protocol = ConnectionProtocol.Ssh,
                Notes = "Private annotation",
                IsPinned = true
            }, token);

            var snapshot = await client.CallToolAsync("runtime_snapshot", cancellationToken: token);
            Assert.AreEqual(1, snapshot.StructuredContent!.Value.GetProperty("connectedCount").GetInt32());
            Assert.AreEqual(1, snapshot.StructuredContent!.Value.GetProperty("hostCount").GetInt32());
            var inventory = await client.CallToolAsync("list_hosts", cancellationToken: token);
            var host = inventory.StructuredContent!.Value.GetProperty("hosts")[0];
            Assert.IsTrue(host.GetProperty("pinned").GetBoolean());
            var sessions = await client.CallToolAsync("list_sessions", cancellationToken: token);
            var session = sessions.StructuredContent!.Value.GetProperty("sessions")[0];
            Assert.AreEqual(host.GetProperty("number").GetInt32(), session.GetProperty("hostNumber").GetInt32());
            Assert.AreEqual(5.5, session.GetProperty("ssh").GetProperty("cpuPercent").GetDouble());
            Assert.AreEqual("Podman", session.GetProperty("ssh").GetProperty("containerEngine").GetString());
            foreach (var result in new[] { snapshot, inventory, sessions })
            {
                var text = result.Content.OfType<TextContentBlock>().Single().Text;
                Assert.AreEqual(result.StructuredContent!.Value.GetRawText(), text);
                Assert.IsFalse(text.Contains("private", StringComparison.OrdinalIgnoreCase));
                Assert.IsFalse(text.Contains(hostId.ToString(), StringComparison.OrdinalIgnoreCase));
            }

            var invalid = new Dictionary<string, object?> { ["offset"] = -1 };
            await Assert.ThrowsAsync<McpProtocolException>(() =>
                client.CallToolAsync("list_hosts", invalid, cancellationToken: token).AsTask());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }

    [TestMethod]
    public async Task ConcurrentDisposalsWaitForAnActiveHttpRequestAndListenerShutdown()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<McpTab[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tools = new McpTools(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()), _ =>
        {
            entered.TrySetResult();
            return release.Task.WaitAsync(token);
        });
        await using var server = new McpHttpServer(tools);
        await server.ToggleAsync(0);
        var endpoint = new Uri(server.Endpoint!);
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = endpoint,
            TransportMode = HttpTransportMode.StreamableHttp
        }, http);
        await using var client = await McpClient.CreateAsync(transport, cancellationToken: token);
        var request = client.CallToolAsync("list_sessions", cancellationToken: token).AsTask();
        await entered.Task.WaitAsync(token);

        var stopping = server.ToggleAsync(0);
        var closing = server.DisposeAsync().AsTask();
        var closingAgain = server.DisposeAsync().AsTask();
        try
        {
            Assert.IsFalse(closing.IsCompleted);
            Assert.IsFalse(closingAgain.IsCompleted);
            await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() => server.ToggleAsync(0));
        }
        finally
        {
            release.SetResult([]);
            await Task.WhenAll(request, stopping, closing, closingAgain).WaitAsync(token);
        }

        Assert.IsNull(server.Endpoint);
        using var listener = new TcpListener(IPAddress.Loopback, endpoint.Port);
        listener.Start();
    }

    [TestMethod]
    public Task SettingsCopyConfigAndRecoverAfterPortConflict()
    {
        return UiTestRunner.RunAsync(async () =>
        {
            var directory = Directory.CreateTempSubdirectory();
            await using var server = new McpHttpServer(new McpTools(Path.Combine(directory.FullName, "remote.db")));
            var command = Path.Combine(directory.FullName, "示例 应用", "NestDeck.exe");
            var mcp = new McpSettingsViewModel(server, command);
            var appearance = new AppearanceSettingsViewModel(
                new AppearanceSettingsStore(Path.Combine(directory.FullName, "appearance.json"))) { Mcp = mcp };
            var view = new SettingsView { DataContext = appearance };
            var window = new Arc.ArcWindow { Width = 900, Height = 600, Content = view };
            Palette.AttachWindow(window);
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var page = view.FindControl<Arc.SettingsPage>("SettingsPageHost")!;
                Assert.IsTrue(page.Select(view.FindControl<Arc.SettingsSection>("McpSection")!));
                Dispatcher.UIThread.RunJobs();
                Assert.IsFalse(mcp.IsRunning);
                var json = view.FindControl<Arc.Button>("McpCopyJsonButton")!;
                Assert.IsTrue(json.IsEffectivelyVisible);
                json.RaiseEvent(new RoutedEventArgs(Arc.Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                var config = JsonElement.Parse((await window.Clipboard!.TryGetTextAsync())!);
                var launch = config.GetProperty("mcpServers").GetProperty("nestdeck");
                Assert.AreEqual(command, launch.GetProperty("command").GetString());
                Assert.AreEqual("--mcp", launch.GetProperty("args")[0].GetString());
                StringAssert.Contains(mcp.StdioToml, "[mcp_servers.nestdeck]");

                using var occupied = new TcpListener(IPAddress.Loopback, 0);
                occupied.Start();
                mcp.Port = ((IPEndPoint)occupied.LocalEndpoint).Port;
                await mcp.ToggleCommand.ExecuteAsync(null);
                Assert.IsTrue(mcp.HasError);
                Assert.IsFalse(mcp.IsRunning);
                occupied.Stop();
                await mcp.ToggleCommand.ExecuteAsync(null);
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(mcp.IsRunning, mcp.StatusText);
                Assert.IsFalse(mcp.HasError);
                Assert.IsFalse(view.FindControl<Arc.NumberField>("McpPortField")!.IsEnabled);
                Assert.IsTrue(view.FindControl<Arc.Button>("McpCopyEndpointButton")!.IsEffectivelyVisible);
                await mcp.ToggleCommand.ExecuteAsync(null);
                Assert.IsNull(server.Endpoint);
                Assert.IsTrue(mcp.CanEditPort);
            }
            finally
            {
                window.Close();
                directory.Delete(recursive: true);
            }
        });
    }
}
