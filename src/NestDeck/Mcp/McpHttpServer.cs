using System.Net;
using Avalonia.Threading;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ModelContextProtocol.AspNetCore;
using NestDeck.ViewModels.Sessions;
using NestDeck.ViewModels.Workspace;

namespace NestDeck.Mcp;

internal sealed class McpHttpServer(McpTools tools) : IAsyncDisposable
{
    private const string Route = "/mcp";
    private readonly Lock _lifecycle = new();
    private TaskCompletionSource? _transition;
    private Task? _shutdown;
    private volatile Listener? _listener;

    private sealed record Listener(WebApplication App, string Endpoint);

    internal string? Endpoint => _listener?.Endpoint;

    internal static async Task<McpTab[]> ReadTabsAsync(Func<WorkspaceViewModel> getWorkspace, CancellationToken token)
    {
        return await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var workspace = getWorkspace();
            return workspace.Tabs.Select(tab => new McpTab(tab.Host.Id, tab.Protocol, tab.IsConnected,
                ReferenceEquals(tab, workspace.SelectedTab), ReadMetrics(tab))).ToArray();
        }, DispatcherPriority.Background, token);
    }

    private static McpSshMetrics? ReadMetrics(SessionTabViewModel tab)
    {
        if (tab is not SshSessionTabViewModel { IsConnected: true } ssh)
        {
            return null;
        }

        var monitor = ssh.Monitor;
        var containers = ssh.Docker;
        return new McpSshMetrics(
            monitor.Cpu.IsValueVisible ? monitor.Cpu.Value : null,
            monitor.Memory.IsValueVisible ? monitor.Memory.Value : null,
            monitor.Swap.IsValueVisible ? monitor.Swap.Value : null,
            monitor.IsStale,
            containers.ContainerEngine?.ToString(),
            containers.IsAvailable ? containers.Containers.Count : null,
            containers.IsAvailable ? containers.RunningCount : null);
    }

    internal async Task ToggleAsync(int port)
    {
        lock (_lifecycle)
        {
            ObjectDisposedException.ThrowIf(_shutdown is not null, this);
            if (_transition is not null)
            {
                throw new InvalidOperationException("The MCP listener is already changing state.");
            }

            _transition = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        try
        {
            if (_listener is not null)
            {
                await StopAsync().ConfigureAwait(false);
                return;
            }

            await StartAsync(port).ConfigureAwait(false);
        }
        finally
        {
            lock (_lifecycle)
            {
                _transition.SetResult();
                _transition = null;
            }
        }
    }

    private async Task StartAsync(int port)
    {
        // The desktop listener must not inherit URLs or additional endpoints from the environment.
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.WebHost.UseKestrelCore().ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, port);
            options.Limits.MaxRequestBodySize = 64 * 1024;
            options.AddServerHeader = false;
        });
        builder.Services.AddRoutingCore();
        builder.Services.AddMcpServer(tools.Configure)
            .WithHttpTransport(options => options.SessionMode = HttpServerSessionMode.Stateless);
        var app = builder.Build();
        try
        {
            app.Use(static (context, next) =>
            {
                var host = $"127.0.0.1:{context.Connection.LocalPort}";
                if (context.Request.Host.Value != host ||
                    (context.Request.Headers.TryGetValue("Origin", out var origin) && origin != $"http://{host}"))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return Task.CompletedTask;
                }

                return next(context);
            });
            app.MapMcp(Route);
            await app.StartAsync().ConfigureAwait(false);
            _listener = new Listener(app, app.Urls.Single() + Route);
        }
        catch
        {
            await app.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task StopAsync()
    {
        if (_listener is { App: var app })
        {
            _listener = null;
            await using (app.ConfigureAwait(false))
            {
                await app.StopAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_lifecycle)
        {
            _shutdown ??= ShutdownAsync(_transition?.Task ?? Task.CompletedTask);
            return new ValueTask(_shutdown);
        }
    }

    private async Task ShutdownAsync(Task transition)
    {
        await transition.ConfigureAwait(false);
        await StopAsync().ConfigureAwait(false);
    }
}
