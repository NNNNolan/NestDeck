using System.Diagnostics;
using System.Net.Sockets;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NestDeck.Mcp;
using NestDeck.Resources;

namespace NestDeck.ViewModels.Settings;

public sealed partial class McpSettingsViewModel : LocalizedObservableObject
{
    private readonly McpHttpServer _server;
    private string? _errorKey;

    internal McpSettingsViewModel(McpHttpServer server, string? executablePath)
    {
        _server = server;
        if (string.IsNullOrEmpty(executablePath))
        {
            return;
        }

        string[] arguments = string.Equals(Path.GetFileNameWithoutExtension(executablePath), "dotnet", StringComparison.OrdinalIgnoreCase)
            ? [Path.Combine(AppContext.BaseDirectory, "NestDeck.dll"), "--mcp"]
            : ["--mcp"];
        var command = JsonSerializer.Serialize(executablePath, McpJsonContext.Default.String);
        var args = JsonSerializer.Serialize(arguments, McpJsonContext.Default.StringArray);
        StdioJson = $$"""
            {
              "mcpServers": {
                "nestdeck": {
                  "command": {{command}},
                  "args": {{args}}
                }
              }
            }
            """;
        StdioToml = $"""
            [mcp_servers.nestdeck]
            command = {command}
            args = {args}
            """;
    }

    public string? StdioJson { get; }
    public string? StdioToml { get; }
    public bool HasStdio => StdioJson is not null;

    [ObservableProperty]
    private decimal _port = 37657;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditPort))]
    private bool _isChanging;

    public string? Endpoint => _server.Endpoint;
    public bool IsRunning => Endpoint is not null;
    public bool CanEditPort => !IsRunning && !IsChanging;
    public bool HasError => _errorKey is not null;
    public string ToggleText => Strings.Get(IsRunning ? "SettingsMcpStop" : "SettingsMcpStart", Strings.Culture);
    public string StatusText => Strings.Get(_errorKey ?? (IsRunning ? "SettingsMcpRunning" : "SettingsMcpStopped"), Strings.Culture);

    [RelayCommand]
    private async Task ToggleAsync()
    {
        var stopping = IsRunning;
        IsChanging = true;
        _errorKey = null;
        try
        {
            if (!stopping && (Port is < 1024 or > 65535 || decimal.Truncate(Port) != Port))
            {
                _errorKey = "SettingsMcpInvalidPort";
                return;
            }

            await _server.ToggleAsync((int)Port).ConfigureAwait(true);
        }
        catch (Exception error) when (error is IOException or SocketException or InvalidOperationException or
            NotSupportedException or OperationCanceledException or TimeoutException)
        {
            Trace.TraceError("NestDeck.MCP.Listener {0}", error);
            _errorKey = stopping ? "SettingsMcpStopFailed" : "SettingsMcpStartFailed";
        }
        finally
        {
            IsChanging = false;
            OnPropertyChanged(nameof(IsRunning));
            OnPropertyChanged(nameof(Endpoint));
            OnPropertyChanged(nameof(HasError));
            OnPropertyChanged(nameof(StatusText));
            OnPropertyChanged(nameof(ToggleText));
        }
    }
}
