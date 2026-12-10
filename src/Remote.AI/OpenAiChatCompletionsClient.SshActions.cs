using System.Text;
using System.Text.Json;
using Remote.Core.AI;

namespace Remote.AI;

public sealed partial class OpenAiChatCompletionsClient
{
    public async Task<AiSshChatTurn> CompleteSshTurnAsync(
        AiRequest request,
        IReadOnlyList<AiSshActionTool> tools,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(tools);
        if (request.Image is not null || tools.Count is < 1 or > 5 ||
            tools.Select(static tool => tool.Kind).Distinct().Count() != tools.Count ||
            tools.Any(static tool =>
                !Enum.IsDefined(tool.Kind) ||
                tool.RequiresWorkingDirectory && tool.Kind != AiSshActionKind.RunShellCommand ||
                !Guid.TryParseExact(tool.Target, "N", out var target) || target == Guid.Empty))
        {
            throw Error(AiErrorCategory.BlockedByLocalPolicy);
        }

        var cancellation = CreateRequestCancellation(cancellationToken);
        using (cancellation.Source)
        {
            try
            {
                return await CompleteAsync(request, tools, cancellation.Source.Token)
                    .ConfigureAwait(false);
            }
            catch (AiServiceException)
            {
                throw;
            }
            catch (OperationCanceledException) when (
                cancellation.CallerToken.IsCancellationRequested ||
                cancellation.LifetimeToken.IsCancellationRequested)
            {
                throw Cancelled(cancellation.Source.Token);
            }
            catch (Exception)
            {
                throw Error(AiErrorCategory.Network);
            }
        }
    }

    private static void WriteSshActionTools(
        Utf8JsonWriter writer,
        AiProtocol protocol,
        IReadOnlyList<AiSshActionTool> tools)
    {
        writer.WriteStartArray("tools");
        foreach (var tool in tools)
        {
            writer.WriteStartObject();
            if (protocol != AiProtocol.AnthropicMessages)
            {
                writer.WriteString("type", "function");
            }

            if (protocol == AiProtocol.OpenAiChatCompletions)
            {
                writer.WriteStartObject("function");
            }

            writer.WriteString("name", ToolName(tool.Kind));
            writer.WriteString("description", tool.Kind switch
            {
                AiSshActionKind.ServerStatus => "Propose reading status of the selected SSH server.",
                AiSshActionKind.ListDirectory => "Propose listing entries inside the selected directory.",
                AiSshActionKind.CreateDirectory => "Propose creating a folder inside the selected directory.",
                AiSshActionKind.RestartContainer => "Propose restarting the selected Docker container.",
                AiSshActionKind.RunShellCommand =>
                    "Propose one non-interactive Shell command for the selected SSH session.",
                _ => throw Error(AiErrorCategory.BlockedByLocalPolicy),
            });
            if (protocol != AiProtocol.AnthropicMessages)
            {
                writer.WriteBoolean("strict", true);
            }

            writer.WriteStartObject(
                protocol == AiProtocol.AnthropicMessages ? "input_schema" : "parameters");
            writer.WriteString("type", "object");
            writer.WriteBoolean("additionalProperties", false);
            writer.WriteStartObject("properties");
            writer.WriteStartObject("target");
            writer.WriteString("type", "string");
            writer.WriteStartArray("enum");
            writer.WriteStringValue(tool.Target);
            writer.WriteEndArray();
            writer.WriteEndObject();
            if (tool.Kind == AiSshActionKind.CreateDirectory)
            {
                writer.WriteStartObject("name");
                writer.WriteString("type", "string");
                writer.WriteString("description", "A single name for the new folder.");
                writer.WriteEndObject();
            }
            else if (tool.Kind == AiSshActionKind.RunShellCommand)
            {
                if (tool.RequiresWorkingDirectory)
                {
                    writer.WriteStartObject("cwd");
                    writer.WriteString("type", "string");
                    writer.WriteString("description",
                        "Absolute POSIX directory for this command. The terminal has not reported its directory. " +
                        "Use / for directory-independent commands. Ask the user if relative paths need context.");
                    writer.WriteNumber("maxLength", 4096);
                    writer.WriteEndObject();
                }

                writer.WriteStartObject("command");
                writer.WriteString("type", "string");
                writer.WriteString(
                    "description",
                    "One non-interactive Shell command. Do not include a line break.");
                writer.WriteNumber(
                    "maxLength",
                    ShellCommandPolicy.MaximumCommandCharacters);
                writer.WriteEndObject();
                writer.WriteStartObject("timeout_seconds");
                writer.WriteString("type", "integer");
                writer.WriteNumber(
                    "minimum",
                    ShellCommandPolicy.MinimumTimeoutSeconds);
                writer.WriteNumber(
                    "maximum",
                    ShellCommandPolicy.MaximumTimeoutSeconds);
                writer.WriteEndObject();
                writer.WriteStartObject("purpose");
                writer.WriteString("type", "string");
                writer.WriteNumber(
                    "maxLength",
                    ShellCommandPolicy.MaximumPurposeCharacters);
                writer.WriteEndObject();
            }

            writer.WriteEndObject();
            writer.WriteStartArray("required");
            writer.WriteStringValue("target");
            if (tool.Kind == AiSshActionKind.CreateDirectory)
            {
                writer.WriteStringValue("name");
            }
            else if (tool.Kind == AiSshActionKind.RunShellCommand)
            {
                writer.WriteStringValue("command");
                writer.WriteStringValue("timeout_seconds");
                writer.WriteStringValue("purpose");
                if (tool.RequiresWorkingDirectory)
                {
                    writer.WriteStringValue("cwd");
                }
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
            if (protocol == AiProtocol.OpenAiChatCompletions)
            {
                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    private static async Task<bool> HasUnsupportedToolsErrorAsync(
        HttpContent content,
        CancellationToken token)
    {
        const int maximumErrorBytes = 16 * 1024;
        try
        {
            if (content.Headers.ContentType?.MediaType != "application/json" ||
                content.Headers.ContentLength > maximumErrorBytes)
            {
                return false;
            }

            using var stream = await ReadResponseStreamAsync(content, token).ConfigureAwait(false);
            var bytes = await ReadBoundedResponseAsync(stream, token, maximumErrorBytes)
                .ConfigureAwait(false);
            using var json = JsonDocument.Parse(bytes, JsonOptions);
            var root = json.RootElement;
            if (ContainsDuplicateProperties(root) || !root.TryGetProperty("error", out var error))
            {
                return false;
            }

            return TryReadRequiredString(error, "code", out var code) &&
                (code == "tools_not_supported" ||
                 code is "unsupported_parameter" or "unsupported_value" &&
                 TryReadRequiredString(error, "param", out var parameter) &&
                 parameter is "tools" or "tool_choice");
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            return false;
        }
    }

    private static bool ContainsDuplicateProperties(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Array)
        {
            return value.EnumerateArray().Any(ContainsDuplicateProperties);
        }

        if (value.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var names = new HashSet<string>(StringComparer.Ordinal);
        return value.EnumerateObject().Any(field =>
            !names.Add(field.Name) || ContainsDuplicateProperties(field.Value));
    }

    private AiSshChatTurn ReadSshActionTurn(
        AiRequest request,
        ReadOnlyMemory<byte> raw,
        IReadOnlyList<AiSshActionTool> tools,
        string? key)
    {
        try
        {
            _ = StrictUtf8.GetCharCount(raw.Span);
            if (raw.Span.StartsWith(new byte[] { 0xef, 0xbb, 0xbf }))
            {
                raw = raw[3..];
            }

            using var document = JsonDocument.Parse(raw, JsonOptions);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                key is not null && ContainsKeyInJson(root, key))
            {
                throw Error(AiErrorCategory.BlockedByLocalPolicy);
            }

            var content = new StringBuilder();
            var calls = new List<AiSshActionCall>();
            var recognizedFields = new HashSet<JsonElement>();
            var toolItems = new HashSet<JsonElement>();
            bool valid;
            switch (request.Protocol)
            {
                case AiProtocol.OpenAiChatCompletions:
                    ReadChatCalls(root, tools, calls, recognizedFields);
                    valid = TryReadChatJson(root, content, calls.Count != 0);
                    break;
                case AiProtocol.OpenAiResponses:
                    ReadBlockCalls(root, "output", "function_call", "call_id", tools, calls, toolItems);
                    recognizedFields.UnionWith(toolItems);
                    AllowToolEcho(root, tools, recognizedFields);
                    valid = TryReadResponsesJson(root, content, toolItems);
                    break;
                case AiProtocol.AnthropicMessages:
                    ReadBlockCalls(root, "content", "tool_use", "id", tools, calls, toolItems);
                    recognizedFields.UnionWith(toolItems);
                    var hasToolStop = TryReadRequiredString(root, "stop_reason", out var stopReason) &&
                                      stopReason == "tool_use";
                    if (hasToolStop != (calls.Count != 0))
                    {
                        throw Error(AiErrorCategory.InvalidResponse);
                    }

                    if (hasToolStop)
                    {
                        recognizedFields.Add(root.GetProperty("stop_reason"));
                    }

                    valid = TryReadAnthropicJson(root, content, toolItems);
                    break;
                default:
                    throw Error(AiErrorCategory.UnsupportedProtocol);
            }

            if (!valid || ContainsInvalidJsonStructure(root, recognizedFields) ||
                calls.Count == 0 && content.Length == 0)
            {
                throw Error(AiErrorCategory.InvalidResponse);
            }

            var text = content.Length == 0
                ? string.Empty
                : FinalizeResponseContent(request.ConversationId, content.ToString(), key);
            return new AiSshChatTurn(text, calls.AsReadOnly());
        }
        catch (AiServiceException)
        {
            throw;
        }
        catch (Exception)
        {
            throw Error(AiErrorCategory.InvalidResponse);
        }
    }

    private static void ReadChatCalls(
        JsonElement root,
        IReadOnlyList<AiSshActionTool> tools,
        List<AiSshActionCall> calls,
        HashSet<JsonElement> recognizedFields)
    {
        if (!root.TryGetProperty("choices", out var choices) ||
            choices.ValueKind != JsonValueKind.Array ||
            choices.GetArrayLength() != 1)
        {
            throw Error(AiErrorCategory.InvalidResponse);
        }

        var choice = choices[0];
        var message = choice.GetProperty("message");
        if (!message.TryGetProperty("tool_calls", out var toolCalls) ||
            toolCalls.ValueKind == JsonValueKind.Null ||
            toolCalls.ValueKind == JsonValueKind.Array && toolCalls.GetArrayLength() == 0)
        {
            return;
        }

        if (toolCalls.ValueKind != JsonValueKind.Array ||
            !TryReadRequiredString(choice, "finish_reason", out var finishReason) ||
            finishReason != "tool_calls")
        {
            throw Error(AiErrorCategory.InvalidResponse);
        }

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in toolCalls.EnumerateArray())
        {
            if (!TryReadRequiredString(item, "type", out var type) || type != "function")
            {
                throw Error(AiErrorCategory.InvalidResponse);
            }

            ReadCall(item, "id", item.GetProperty("function"), "arguments", tools, calls, ids);
        }

        recognizedFields.Add(toolCalls);
        recognizedFields.Add(choice.GetProperty("finish_reason"));
    }

    private static void ReadBlockCalls(
        JsonElement root,
        string arrayName,
        string blockType,
        string idName,
        IReadOnlyList<AiSshActionTool> tools,
        List<AiSshActionCall> calls,
        HashSet<JsonElement> toolItems)
    {
        if (!root.TryGetProperty(arrayName, out var items) ||
            items.ValueKind != JsonValueKind.Array)
        {
            throw Error(AiErrorCategory.InvalidResponse);
        }

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in items.EnumerateArray())
        {
            if (TryReadRequiredString(item, "type", out var type) && type == blockType)
            {
                ReadCall(item, idName, item, type == "tool_use" ? "input" : "arguments",
                    tools, calls, ids);
                toolItems.Add(item);
            }
        }
    }

    private static void ReadCall(
        JsonElement item,
        string idName,
        JsonElement function,
        string argumentName,
        IReadOnlyList<AiSshActionTool> tools,
        List<AiSshActionCall> calls,
        HashSet<string> ids)
    {
        if (calls.Count == 8 ||
            !TryReadRequiredString(item, idName, out var id) ||
            string.IsNullOrWhiteSpace(id) || !ids.Add(id) ||
            !TryReadRequiredString(function, "name", out var name))
        {
            throw Error(AiErrorCategory.InvalidResponse);
        }

        var tool = tools.SingleOrDefault(tool => ToolName(tool.Kind) == name)
            ?? throw Error(AiErrorCategory.InvalidResponse);
        var arguments = function.GetProperty(argumentName);
        if (argumentName == "input")
        {
            calls.Add(ReadArguments(tool, arguments));
            return;
        }

        var encoded = arguments.GetString();
        if (encoded is null || encoded.Length > (tool.RequiresWorkingDirectory ? 16_384 : 8192))
        {
            throw Error(AiErrorCategory.InvalidResponse);
        }

        using var document = JsonDocument.Parse(encoded, JsonOptions);
        calls.Add(ReadArguments(tool, document.RootElement));
    }

    private static AiSshActionCall ReadArguments(
        AiSshActionTool tool,
        JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object ||
            !TryReadRequiredString(arguments, "target", out var target) ||
            !string.Equals(tool.Target, target, StringComparison.Ordinal))
        {
            throw Error(AiErrorCategory.InvalidResponse);
        }

        string? name = null;
        var requiresName = tool.Kind == AiSshActionKind.CreateDirectory;
        var requiresCommand = tool.Kind == AiSshActionKind.RunShellCommand;
        string? command = null;
        int? timeoutSeconds = null;
        string? purpose = null;
        string? directory = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in arguments.EnumerateObject())
        {
            if (!seen.Add(field.Name))
            {
                throw Error(AiErrorCategory.InvalidResponse);
            }

            if (field.Name == "target")
            {
                continue;
            }

            if (tool.RequiresWorkingDirectory && field.Name == "cwd" &&
                field.Value.ValueKind == JsonValueKind.String)
            {
                directory = field.Value.GetString();
                continue;
            }

            if (requiresName && field.Name == "name" &&
                field.Value.ValueKind == JsonValueKind.String)
            {
                name = field.Value.GetString();
                continue;
            }

            if (requiresCommand && field.Name == "command" &&
                field.Value.ValueKind == JsonValueKind.String)
            {
                command = field.Value.GetString();
                continue;
            }

            if (requiresCommand && field.Name == "timeout_seconds" &&
                field.Value.ValueKind == JsonValueKind.Number &&
                field.Value.TryGetInt32(out var parsedTimeout))
            {
                timeoutSeconds = parsedTimeout;
                continue;
            }

            if (requiresCommand && field.Name == "purpose" &&
                field.Value.ValueKind == JsonValueKind.String)
            {
                purpose = field.Value.GetString();
                continue;
            }

            throw Error(AiErrorCategory.InvalidResponse);
        }

        if (requiresName && (string.IsNullOrWhiteSpace(name) ||
            name.Length > 255 || name is "." or ".." ||
            name.Any(static value =>
                char.IsControl(value) || char.GetUnicodeCategory(value) ==
                    System.Globalization.UnicodeCategory.Format || value is '/' or '\\')))
        {
            throw Error(AiErrorCategory.InvalidResponse);
        }

        if (!tool.AcceptsWorkingDirectory(directory) || requiresCommand &&
            (!ShellCommandPolicy.TryValidateCommand(command, out _) ||
             !ShellCommandPolicy.TryValidatePurpose(purpose, out _) ||
             !ShellCommandPolicy.TryValidateTimeout(timeoutSeconds, out _)))
        {
            throw Error(AiErrorCategory.InvalidResponse);
        }

        return new AiSshActionCall(
            tool.Kind,
            target,
            name,
            requiresCommand ? command : null,
            requiresCommand ? timeoutSeconds : null,
            requiresCommand ? purpose : null,
            directory);
    }

    private static void AllowToolEcho(
        JsonElement root,
        IReadOnlyList<AiSshActionTool> tools,
        HashSet<JsonElement> recognizedFields)
    {
        if (!root.TryGetProperty("tools", out var echoed) ||
            echoed.ValueKind != JsonValueKind.Array || echoed.GetArrayLength() == 0)
        {
            return;
        }

        if (echoed.GetArrayLength() != tools.Count ||
            !echoed.EnumerateArray().All(item =>
                TryReadRequiredString(item, "type", out var type) && type == "function" &&
                TryReadRequiredString(item, "name", out var name) &&
                tools.Any(tool => ToolName(tool.Kind) == name)))
        {
            throw Error(AiErrorCategory.InvalidResponse);
        }

        recognizedFields.Add(echoed);
    }

    private static string ToolName(AiSshActionKind kind) => kind switch
    {
        AiSshActionKind.ServerStatus => "read_server_status",
        AiSshActionKind.ListDirectory => "list_selected_directory",
        AiSshActionKind.CreateDirectory => "create_selected_directory_child",
        AiSshActionKind.RestartContainer => "restart_selected_container",
        AiSshActionKind.RunShellCommand => "run_shell_command",
        _ => throw Error(AiErrorCategory.BlockedByLocalPolicy),
    };
}
