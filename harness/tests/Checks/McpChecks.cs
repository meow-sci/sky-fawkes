using System.Text;
using System.Text.Json.Nodes;
using KsaAgent.Cli;
using KsaAgent.Commands;
using KsaAgent.Imaging;
using KsaAgent.Mcp;

namespace KsaAgent.Checks;

/// <summary>The command line's output rules and exit codes, and the MCP server driven through in-memory streams.</summary>
public static class McpChecks
{
    public static void Run(CheckRunner checks)
    {
        CommandLine(checks);
        Server(checks);
    }

    internal static (int Exit, string Out, string Err) Cli(TestProject project, params string[] args)
    {
        using var stdout = new MemoryStream();
        using var stderr = new StringWriter();
        int exit = CliApp.Run(args, stdout, stderr, new MemoryStream(), project.Root, terminal: false, (_, log) => project.Context(log: log));
        return (exit, Encoding.UTF8.GetString(stdout.ToArray()), stderr.ToString());
    }

    private static void CommandLine(CheckRunner checks)
    {
        checks.Group("command line");
        using var project = new TestProject();
        Png.Save(StandInCommands.Gradient(40, 20), project.PathOf("pic.png"));

        (int exit, string output, string errors) = Cli(project, "--help");
        checks.Check(exit == CliApp.ExitOk && output.Contains("Usage: ksa-agent") && output.Contains("image diff") && errors.Length == 0, "--help prints the commands on stdout");
        (exit, output, _) = Cli(project, "launch", "--help");
        checks.Check(exit == CliApp.ExitOk && output.Contains("--no-startup") && output.Contains("--profile"), "each command has its own help");
        (exit, output, _) = Cli(project, "nonsense");
        JsonObject usage = JsonNode.Parse(output)!.AsObject();
        checks.Check(exit == CliApp.ExitUsage && (bool?)usage["ok"] == false && (string?)usage["error"]?["code"] == ErrorCodes.Usage, "an unknown command: exit 2 and a usage error document");
        checks.Check(Cli(project, "call").Exit == CliApp.ExitUsage && Cli(project, "image").Exit == CliApp.ExitUsage && Cli(project, "status", "extra").Exit == CliApp.ExitUsage,
            "missing or extra words are usage errors");
        checks.Check(Cli(project, "call", "bridge.ping", "--timeout-ms", "soon").Exit == CliApp.ExitUsage && Cli(project, "shot", "--max-width").Exit == CliApp.ExitUsage
            && Cli(project, "stop", "--force").Exit == CliApp.ExitUsage, "bad numbers, missing values and unknown options are usage errors");

        (exit, output, errors) = Cli(project, "image", "stats", "pic.png");
        string[] lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        checks.Check(exit == CliApp.ExitOk && lines.Length == 1 && (int?)JsonNode.Parse(lines[0])?["width"] == 40, "a command prints exactly one JSON document (one line when not on a terminal)");
        (exit, output, errors) = Cli(project, "image", "stats", "missing.png");
        checks.Check(exit == CliApp.ExitFailed && (string?)JsonNode.Parse(output)?["error"]?["code"] == ErrorCodes.NotFound && errors.Contains("error:"),
            "a failure: exit 1, the error document on stdout, the message on stderr");
        (exit, output, errors) = Cli(project, "--quiet", "paths", "--instance", "other");
        checks.Check(exit == CliApp.ExitOk && (bool?)JsonNode.Parse(output)?["ok"] == true, "global options may come before or after the command");
        (exit, output, _) = Cli(project, "logs", "--source=stdout", "--tail=5");
        checks.Check(exit == CliApp.ExitOk && JsonNode.Parse(output)?["stdout"] is JsonArray, "--name=value works too");
        (exit, output, _) = Cli(project, "call", "bridge.ping");
        checks.Check(exit == CliApp.ExitFailed && (string?)JsonNode.Parse(output)?["error"]?["code"] == ErrorCodes.BridgeUnreachable, "call without a game fails with bridge_unreachable");
        (exit, output, _) = Cli(project, "doctor");
        checks.Check(exit == CliApp.ExitFailed && (bool?)JsonNode.Parse(output)?["ok"] == false && JsonNode.Parse(output)?["checks"] is JsonArray, "doctor exits 1 when a check fails, with every check listed");
    }

    internal static List<JsonObject> Serve(TestProject project, params string[] lines)
    {
        using var output = new MemoryStream();
        var server = new McpServer(log => project.Context(log: log), ProgressLog.Silent);
        server.Run(new StringReader(string.Join("\n", lines) + "\n"), output);
        string text = Encoding.UTF8.GetString(output.ToArray());
        return [.. text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonNode.Parse(l)!.AsObject())];
    }

    internal static string Request(int id, string method, JsonObject? parameters = null) =>
        new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters }.ToJsonString();

    internal static string Call(int id, string tool, JsonObject? arguments = null) =>
        Request(id, "tools/call", new JsonObject { ["name"] = tool, ["arguments"] = arguments });

    private static void Server(CheckRunner checks)
    {
        checks.Group("mcp server");
        using var project = new TestProject();
        Png.Save(StandInCommands.Gradient(40, 20), project.PathOf("pic.png"));
        using var bridge = new InProcessBridge(project.Layout.BridgeStateDir);
        const string initialize = """{"jsonrpc":"2.0","id":3,"method":"initialize","params":{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"checks","version":"1"}}}""";
        List<JsonObject> replies = Serve(project,
            Request(1, "ping"),
            Request(2, "tools/list"),
            "this is not json",
            initialize,
            """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
            Request(4, "tools/list"),
            Call(5, "ksa_image_stats", new JsonObject { ["path"] = project.PathOf("pic.png") }),
            Call(6, "ksa_image_stats", []),
            Call(7, "ksa_nope", []),
            Request(8, "no/such"),
            Call(9, "ksa_image_stats", new JsonObject { ["path"] = "pic.png", ["extra"] = 1 }),
            Call(10, "ksa_screenshot", new JsonObject { ["maxWidth"] = 100 }),
            Call(11, "ksa_status"),
            Call(12, "ksa_launch", new JsonObject { ["wait"] = "soon" }),
            Call(13, "ksa_call", new JsonObject { ["method"] = "test.mark", ["params"] = new JsonObject { ["x"] = 1 } }),
            Call(14, "ksa_logs", new JsonObject { ["tail"] = "ten" }),
            """{"jsonrpc":"2.0","id":15,"method":"notifications/initialized"}""");
        JsonObject? Reply(int id) => replies.FirstOrDefault(r => (int?)r["id"] == id);
        JsonObject Result(int id) => JsonNode.Parse((string)Reply(id)!["result"]!["content"]![0]!["text"]!)!.AsObject();

        checks.Check(replies.All(r => (string?)r["jsonrpc"] == "2.0"), "every line on the output is a JSON-RPC message");
        checks.Check(replies.Count == 16, "one reply per request, none for the notification", $"{replies.Count} replies");
        checks.Check(Reply(1)?["result"] is JsonObject { Count: 0 }, "ping answers before initialize");
        checks.Check((int?)Reply(2)?["error"]?["code"] == McpServer.NotInitialized, "other requests before initialize get -32002");
        checks.Check(replies.Any(r => r["id"] is null && (int?)r["error"]?["code"] == McpServer.ParseError), "malformed JSON gets -32700 with a null id");
        JsonObject? init = Reply(3)?["result"]?.AsObject();
        checks.Check((string?)init?["protocolVersion"] == "2025-03-26" && init?["capabilities"]?["tools"] is JsonObject && (string?)init?["serverInfo"]?["name"] == "ksa-agent"
            && ((string?)init?["instructions"])!.Split('\n').Length is >= 5 and <= 14, "initialize echoes a known protocol version and gives the server's name and instructions");

        JsonArray tools = Reply(4)!["result"]!["tools"]!.AsArray();
        string[] names = [.. tools.Select(t => (string)t!["name"]!)];
        checks.Check(new[] { "ksa_status", "ksa_doctor", "ksa_setup", "ksa_build", "ksa_deploy", "ksa_launch", "ksa_stop", "ksa_restart", "ksa_commands", "ksa_call", "ksa_screenshot",
            "ksa_image_diff", "ksa_image_stats", "ksa_logs", "ksa_run_scenario" }.All(names.Contains), "tools/list has every tool", string.Join(", ", names));
        checks.Check(tools.All(t => (string?)t!["inputSchema"]?["type"] == "object" && (bool?)t["inputSchema"]?["additionalProperties"] == false
            && ((string?)t["description"])!.Length > 40 && (t["inputSchema"]?["required"] as JsonArray ?? []).All(r => t["inputSchema"]!["properties"]![(string)r!] is not null)),
            "each tool has a description and a strict object schema whose required properties exist");
        checks.Check(tools.All(t => t!["inputSchema"]!["properties"]!.AsObject().All(p => p.Value?["type"] is not null && p.Value?["description"] is not null)),
            "every property has a type and a description");
        JsonObject launchSchema = tools.First(t => (string?)t!["name"] == "ksa_launch")!["inputSchema"]!["properties"]!.AsObject();
        checks.Check(launchSchema.ContainsKey("profile") && launchSchema.ContainsKey("startup") && launchSchema["wait"]?["enum"] is JsonArray { Count: 3 }, "launch takes a profile, startup and a wait state");

        checks.Check((bool?)Reply(5)?["result"]?["isError"] == false && (int?)Result(5)["width"] == 40, "a successful tool call returns its JSON as text");
        checks.Check((bool?)Reply(6)?["result"]?["isError"] == true && ((string?)Result(6)["error"]?["message"])!.Contains("'path' is required"), "a missing argument is a tool error, not a protocol error");
        checks.Check((int?)Reply(7)?["error"]?["code"] == McpServer.InvalidParams, "an unknown tool is -32602");
        checks.Check((int?)Reply(8)?["error"]?["code"] == McpServer.MethodNotFound, "an unknown method is -32601");
        checks.Check((bool?)Reply(9)?["result"]?["isError"] == true && ((string?)Result(9)["error"]?["message"])!.Contains("unknown argument 'extra'"), "an unknown argument is refused");
        JsonArray shot = Reply(10)!["result"]!["content"]!.AsArray();
        checks.Check(shot.Count == 2 && (string?)shot[1]?["type"] == "image" && (string?)shot[1]?["mimeType"] == "image/png"
            && Png.Decode(Convert.FromBase64String((string)shot[1]!["data"]!)).Width == 100, "the screenshot tool returns the scaled picture as an image");
        checks.Check((bool?)Reply(11)?["result"]?["isError"] == false && (string?)Result(11)["state"] == "ready", "a tool without arguments works with none given");
        checks.Check((bool?)Reply(12)?["result"]?["isError"] == true && ((string?)Result(12)["error"]?["message"])!.Contains("one of ready, bridge, none"), "enumerated values are checked");
        checks.Check((bool?)Reply(13)?["result"]?["isError"] == false && (int?)Result(13)["result"]?["marked"]?["x"] == 1, "ksa_call passes parameters through to the bridge");
        checks.Check((bool?)Reply(14)?["result"]?["isError"] == true, "a wrongly typed argument is refused");
        checks.Check((int?)Reply(15)?["error"]?["code"] == McpServer.MethodNotFound, "a notification method sent as a request gets an error, not silence");

        List<JsonObject> other = Serve(project, """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"1999-01-01"}}""");
        checks.Check((string?)other[0]["result"]?["protocolVersion"] == McpServer.LatestProtocol, "an unknown protocol version is answered with the newest one");

        using var stdout = new MemoryStream();
        using var stderr = new StringWriter();
        byte[] input = Encoding.UTF8.GetBytes(initialize + "\n" + Call(2, "ksa_status") + "\n");
        int exit = CliApp.Run(["mcp"], stdout, stderr, new MemoryStream(input), project.Root, terminal: false, (_, log) => project.Context(log: log));
        string[] lines = Encoding.UTF8.GetString(stdout.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        checks.Check(exit == 0 && lines.Length == 2 && lines.All(l => (string?)JsonNode.Parse(l)?["jsonrpc"] == "2.0") && stderr.ToString().Contains("tool ksa_status"),
            "'ksa-agent mcp' writes only protocol lines on stdout; its progress goes to stderr");
    }
}
