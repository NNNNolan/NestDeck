using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NestDeck.Core.Hosts;
using NestDeck.Data.Hosts;
using NestDeck.Platform;

namespace NestDeck.Mcp;

internal sealed class McpTools(
    string databasePath,
    Func<CancellationToken, Task<McpTab[]>>? readTabs = null)
{
    private const string Snapshot = "runtime_snapshot";
    private const string ListHosts = "list_hosts";
    private const string ListSessions = "list_sessions";
    private const int PageSize = 100;

    internal static async Task RunStdioAsync()
    {
        var options = new McpServerOptions();
        new McpTools(SqliteHostStore.GetDefaultDatabasePath()).Configure(options);
        await using var server = McpServer.Create(new StdioServerTransport(options), options);
        await server.RunAsync().ConfigureAwait(false);
    }

    internal void Configure(McpServerOptions options)
    {
        options.ServerInfo = new Implementation { Name = "NestDeck", Version = ApplicationInfo.Version };
        options.ServerInstructions = "Read-only access. Host numbers refer to the current inventory and may change after edits.";
        var tools = new List<Tool>
        {
            Describe(Snapshot, "Read the NestDeck version, transport and host and session counts."),
            Describe(ListHosts, $"List up to {PageSize} anonymized saved hosts. Pass nextOffset as offset to read the next page.",
                """{"type":"object","properties":{"offset":{"type":"integer","minimum":0}},"additionalProperties":false}""")
        };
        if (readTabs is not null)
        {
            tools.Add(Describe(ListSessions, "List desktop tabs and connection state, including cached SSH monitor and container metrics. Null indicates no sample."));
        }

        options.Handlers.ListToolsHandler = (_, _) => ValueTask.FromResult(new ListToolsResult { Tools = tools });
        options.Handlers.CallToolHandler = CallAsync;
    }

    private static Tool Describe(string name, string description,
        string schema = """{"type":"object","properties":{},"additionalProperties":false}""") => new()
    {
        Name = name,
        Description = description,
        InputSchema = JsonElement.Parse(schema),
        Annotations = new ToolAnnotations { ReadOnlyHint = true, OpenWorldHint = false }
    };

    private async ValueTask<CallToolResult> CallAsync(
        RequestContext<CallToolRequestParams> request,
        CancellationToken cancellationToken)
    {
        var parameters = request.Params;
        if (parameters?.Name is not (Snapshot or ListHosts or ListSessions) ||
            (parameters.Name == ListSessions && readTabs is null))
        {
            throw new McpProtocolException("Unknown NestDeck tool.", McpErrorCode.InvalidParams);
        }

        var offset = 0;
        if (parameters.Arguments is { Count: > 0 } arguments &&
            (parameters.Name != ListHosts || arguments.Count != 1 || !arguments.TryGetValue("offset", out var value) ||
             value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out offset) || offset < 0))
        {
            throw new McpProtocolException("Invalid tool arguments.", McpErrorCode.InvalidParams);
        }

        IReadOnlyList<HostInventoryEntry> hosts;
        try
        {
            hosts = SqliteHostStore.ReadInventory(databasePath, cancellationToken);
        }
        catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException or FormatException)
        {
            return new CallToolResult
            {
                IsError = true,
                Content = [new TextContentBlock { Text = "The NestDeck host library could not be read." }]
            };
        }

        if (parameters.Name == ListHosts)
        {
            var page = hosts.Skip(offset).Take(PageSize)
                .Select((host, index) => new McpHost(offset + index + 1, host.Protocol.ToString(), host.IsPinned, host.HasConnected))
                .ToArray();
            int? nextOffset = offset < hosts.Count - PageSize ? offset + PageSize : null;
            return Result(JsonSerializer.SerializeToElement(
                new McpHosts(page, hosts.Count, nextOffset), McpJsonContext.Default.McpHosts));
        }

        var tabs = readTabs is null ? null : await readTabs(cancellationToken).ConfigureAwait(false);
        if (parameters.Name == ListSessions && tabs is not null)
        {
            var hostNumbers = hosts.Select((host, index) => (host.Id, Number: (int?)(index + 1)))
                .ToDictionary(pair => pair.Id, pair => pair.Number);
            var sessions = tabs.Select((tab, index) => new McpSession(index + 1,
                hostNumbers.GetValueOrDefault(tab.HostId), tab.Protocol.ToString(), tab.Connected, tab.Selected, tab.Ssh)).ToArray();
            return Result(JsonSerializer.SerializeToElement(new McpSessions(sessions), McpJsonContext.Default.McpSessions));
        }

        var snapshot = new McpSnapshot(ApplicationInfo.Version, readTabs is null ? "stdio" : "streamable-http",
            hosts.Count, hosts.Count(host => host.IsPinned), tabs?.Length, tabs?.Count(tab => tab.Connected));
        return Result(JsonSerializer.SerializeToElement(snapshot, McpJsonContext.Default.McpSnapshot));
    }

    private static CallToolResult Result(JsonElement data) => new()
    {
        StructuredContent = data,
        Content = [new TextContentBlock { Text = data.GetRawText() }]
    };
}

internal readonly record struct McpTab(Guid HostId, ConnectionProtocol Protocol, bool Connected, bool Selected, McpSshMetrics? Ssh);
internal sealed record McpSshMetrics(double? CpuPercent, double? MemoryPercent, double? SwapPercent,
    bool MonitorStale, string? ContainerEngine, int? ContainerCount, int? RunningContainers);
internal sealed record McpSnapshot(string Version, string Transport, int HostCount, int PinnedCount, int? SessionCount, int? ConnectedCount);
internal sealed record McpHost(int Number, string Protocol, bool Pinned, bool HasConnected);
internal sealed record McpHosts(McpHost[] Hosts, int Total, int? NextOffset);
internal sealed record McpSession(int Tab, int? HostNumber, string Protocol, bool Connected, bool Selected, McpSshMetrics? Ssh);
internal sealed record McpSessions(McpSession[] Sessions);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(McpSnapshot))]
[JsonSerializable(typeof(McpHosts))]
[JsonSerializable(typeof(McpSessions))]
internal partial class McpJsonContext : JsonSerializerContext;
