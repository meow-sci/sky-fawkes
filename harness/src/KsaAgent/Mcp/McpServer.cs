using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using KsaAgent.Cli;
using KsaAgent.Commands;
using KsaAgent.Common;

namespace KsaAgent.Mcp;

/// <summary>
/// A Model Context Protocol server over standard input and output: JSON-RPC 2.0, one message per line, UTF-8.
/// Only protocol messages are written to the output; progress goes to the log (standard error).
/// </summary>
/// <remarks>
/// Tool calls run on a worker, one at a time and in arrival order, so a long launch does not keep the server
/// from answering <c>ping</c> or <c>tools/list</c>. The configuration is loaded again for every tool call, so
/// edits to ksa-agent.json apply without restarting the server, and a broken file only fails the calls.
/// </remarks>
internal sealed class McpServer(Func<ProgressLog, AgentContext> contextFactory, ProgressLog log)
{
    public static readonly string[] ProtocolVersions = ["2024-11-05", "2025-03-26", "2025-06-18"];
    public const string LatestProtocol = "2025-06-18";

    public const int ParseError = -32700;
    public const int InvalidRequest = -32600;
    public const int MethodNotFound = -32601;
    public const int InvalidParams = -32602;
    public const int NotInitialized = -32002;

    public const string Instructions =
        "ksa-agent drives the game for automated mod tests. Every tool returns JSON text with \"ok\"; on failure\n" +
        "isError is true and error.code / error.message say what went wrong and what fixes it.\n" +
        "1. ksa_doctor shows what is missing; ksa_setup fixes a fresh checkout (StarMap, instance, build, deploy).\n" +
        "2. ksa_launch starts the game and waits until it is ready (about a minute); it applies the launch profile.\n" +
        "   ksa_doctor lists the profiles; pass profile to ksa_launch / ksa_restart to pick another.\n" +
        "3. While it runs: ksa_status, ksa_commands (the live list of bridge commands, including the mods' own),\n" +
        "   ksa_call {method, params} for any of them, ksa_screenshot to see the game, ksa_logs to read logs,\n" +
        "   ksa_run_scenario for a scripted sequence with expectations.\n" +
        "4. After changing code: ksa_restart {build: true} (mods load only at start). ksa_stop when done.\n" +
        "5. Video of fast motion: ksa_video_start, run what is to be seen, ksa_video_stop, then ksa_video_frames to read\n" +
        "   consecutive frames as one image. ksa_video_setup says what is missing (OBS, its WebSocket server, ffmpeg).\n" +
        "Main-thread commands fail with main_thread_idle while the game loads; wait for ksa_status state \"ready\".";

    private readonly object _writeGate = new();
    private readonly SemaphoreSlim _toolGate = new(1, 1);
    private readonly List<Task> _running = [];
    private Stream? _output;
    private bool _initialized;

    /// <summary>Serves until the input ends, then waits for running tool calls to finish.</summary>
    public void Run(TextReader input, Stream output)
    {
        _output = output;
        log.Info($"MCP server {CliApp.Version} ready");
        while (input.ReadLine() is { } line)
        {
            if (line.Trim().Length > 0)
            {
                Handle(line);
            }
        }

        Task[] running;
        lock (_running)
        {
            running = [.. _running];
        }

        Task.WaitAll(running);
    }

    private void Handle(string line)
    {
        JsonNode? message;
        try
        {
            message = JsonNode.Parse(line);
        }
        catch (JsonException error)
        {
            SendError(null, ParseError, $"Parse error: {error.Message}");
            return;
        }

        if (message is not JsonObject request)
        {
            SendError(null, InvalidRequest, "Invalid request: a message must be a JSON object (batches are not supported).");
            return;
        }

        JsonNode? id = request["id"]?.DeepClone();
        bool isRequest = request.ContainsKey("id");
        if (request["method"] is not JsonValue methodValue || !methodValue.TryGetValue(out string? method))
        {
            // A response to a request this server never sends, or a malformed message.
            if (isRequest && !request.ContainsKey("result") && !request.ContainsKey("error"))
            {
                SendError(id, InvalidRequest, "Invalid request: 'method' is missing.");
            }

            return;
        }

        if ((string?)request["jsonrpc"] != "2.0")
        {
            if (isRequest)
            {
                SendError(id, InvalidRequest, "Invalid request: 'jsonrpc' must be \"2.0\".");
            }

            return;
        }

        if (!isRequest)
        {
            // Notifications: initialized, cancelled, progress... none needs an answer.
            if (method == "notifications/initialized")
            {
                _initialized = true;
            }

            return;
        }

        JsonObject? parameters = request["params"] as JsonObject;
        switch (method)
        {
            case "initialize":
                _initialized = true;
                SendResult(id, Initialize(parameters));
                return;
            case "ping":
                SendResult(id, []);
                return;
        }

        if (!_initialized)
        {
            SendError(id, NotInitialized, "Server not initialized: send 'initialize' first.");
            return;
        }

        switch (method)
        {
            case "tools/list":
                SendResult(id, new JsonObject { ["tools"] = new JsonArray([.. McpTools.All.Select(ToolDescription)]) });
                return;
            case "tools/call":
                string? name = (string?)parameters?["name"];
                McpTool? tool = name is null ? null : McpTools.Find(name);
                if (tool is null)
                {
                    SendError(id, InvalidParams, name is null ? "tools/call needs 'name'." : $"Unknown tool '{name}'.");
                    return;
                }

                JsonNode? arguments = parameters?["arguments"]?.DeepClone();
                Task task = Task.Run(() =>
                {
                    _toolGate.Wait();
                    try
                    {
                        SendResult(id, CallTool(tool, arguments));
                    }
                    finally
                    {
                        _toolGate.Release();
                    }
                });
                lock (_running)
                {
                    _running.RemoveAll(t => t.IsCompleted);
                    _running.Add(task);
                }

                return;
            default:
                SendError(id, MethodNotFound, $"Method not found: {method}");
                return;
        }
    }

    private static JsonObject Initialize(JsonObject? parameters)
    {
        string? requested = (string?)parameters?["protocolVersion"];
        return new JsonObject
        {
            ["protocolVersion"] = requested is not null && ProtocolVersions.Contains(requested) ? requested : LatestProtocol,
            ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
            ["serverInfo"] = new JsonObject { ["name"] = "ksa-agent", ["version"] = CliApp.Version },
            ["instructions"] = Instructions,
        };
    }

    private static JsonNode ToolDescription(McpTool tool) => new JsonObject
    {
        ["name"] = tool.Name,
        ["description"] = tool.Description,
        ["inputSchema"] = tool.InputSchema.DeepClone(),
    };

    /// <summary>Runs a tool; a failure of the command is a tool result with isError, not a protocol error.</summary>
    internal JsonObject CallTool(McpTool tool, JsonNode? arguments)
    {
        log.Info($"tool {tool.Name}");
        JsonObject result;
        string? image = null;
        try
        {
            ToolArguments checkedArguments = ToolArguments.Check(tool.InputSchema, arguments);
            var agent = new Agent(contextFactory(log));
            ToolOutput output = tool.Run(agent, checkedArguments);
            result = output.Result;
            // A failed scenario still has pictures worth seeing, so the file decides, not the result.
            image = output.ImagePath is { } picture && File.Exists(picture) ? picture : null;
        }
        catch (Exception error)
        {
            AgentException failure = AgentException.From(error);
            log.Error(failure.Message);
            if (failure.Code == ErrorCodes.Unexpected)
            {
                log.Error(error.ToString());
            }

            result = failure.ToJson();
        }

        var content = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = JsonText.ToIndented(result) } };
        if (image is not null)
        {
            try
            {
                content.Add(new JsonObject { ["type"] = "image", ["data"] = Convert.ToBase64String(File.ReadAllBytes(image)), ["mimeType"] = "image/png" });
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                log.Warn($"could not read {image}: {error.Message}");
            }
        }

        return new JsonObject { ["content"] = content, ["isError"] = (bool?)result["ok"] != true };
    }

    private void SendResult(JsonNode? id, JsonObject result) =>
        Send(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["result"] = result });

    private void SendError(JsonNode? id, int code, string message) =>
        Send(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["error"] = new JsonObject { ["code"] = code, ["message"] = message } });

    /// <summary>One message, one line: the serializer escapes every control character, so no newline can appear inside.</summary>
    private void Send(JsonObject message)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(JsonText.ToCompact(message) + "\n");
        lock (_writeGate)
        {
            try
            {
                _output!.Write(bytes);
                _output.Flush();
            }
            catch (IOException error)
            {
                log.Error($"could not write to the client: {error.Message}");
            }
        }
    }
}
