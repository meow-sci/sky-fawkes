using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using KsaAgent.Bridge;
using KsaAgent.Cli;
using KsaAgent.Commands;
using KsaAgent.Common;
using KsaAgent.Configuration;
using KsaAgent.Imaging;
using KsaAgent.Protocol;
using KsaAgent.Scenarios;

namespace KsaAgent.Checks;

/// <summary>key=value parameters, scenario files from validation to report, and the bridge client.</summary>
public static class ScenarioChecks
{
    public static void Run(CheckRunner checks)
    {
        Parameters(checks);
        Templates(checks);
        Validation(checks);
        EndToEnd(checks);
        Client(checks);
    }

    private static void Parameters(CheckRunner checks)
    {
        checks.Group("key=value parameters");
        JsonObject p = ParamParser.Parse(["n=3", "f=1.5", "b=true", "z=null", "s=Sol", "q=\"42\"", "list=[1,\"a\"]", "obj={\"k\":1}", "a.b.c=x", "a.b.d=2", "eq=x=y", "empty="]);
        checks.Check((int?)p["n"] == 3 && (double?)p["f"] == 1.5 && (bool?)p["b"] == true && p.ContainsKey("z") && p["z"] is null, "numbers, booleans and null are JSON");
        checks.Check((string?)p["s"] == "Sol" && (string?)p["q"] == "42", "a word that is not JSON is a string; a quoted number stays a string");
        checks.Check(p["list"] is JsonArray { Count: 2 } && (int?)p["obj"]?["k"] == 1, "arrays and objects are JSON");
        checks.Check((string?)p["a"]?["b"]?["c"] == "x" && (int?)p["a"]?["b"]?["d"] == 2, "dotted keys make nested objects");
        checks.Check((string?)p["eq"] == "x=y" && (string?)p["empty"] == string.Empty, "only the first '=' splits; an empty value is an empty string");
        JsonObject merged = ParamParser.Parse(["b=2", "c.d=3"], """{ "a": 1, "b": 1, "c": { "e": 4 } }""");
        checks.Check((int?)merged["a"] == 1 && (int?)merged["b"] == 2 && (int?)merged["c"]?["d"] == 3 && (int?)merged["c"]?["e"] == 4, "key=value words go over --params, nested objects merge");
        checks.Check(ConfigChecks.Failure(() => ParamParser.Parse(["novalue"]))?.Code == ErrorCodes.Usage, "a word without '=' is a usage error");
        checks.Check(ConfigChecks.Failure(() => ParamParser.Parse(["a=1", "a.b=2"]))?.Message.Contains("already has the value 1") == true, "a key cannot be both a value and an object");
        checks.Check(ConfigChecks.Failure(() => ParamParser.Parse(["a..b=1"])) is not null && ConfigChecks.Failure(() => ParamParser.Parse([], "[1]")) is not null,
            "empty key parts and a --params that is not an object are refused");
    }

    private static void Templates(CheckRunner checks)
    {
        checks.Group("scenario references");
        var saved = new JsonObject
        {
            ["placed"] = new JsonObject { ["altitude"] = 70500.5, ["parts"] = new JsonArray(new JsonObject { ["name"] = "pod" }), ["ok"] = true },
            ["name"] = "orbit",
        };
        JsonNode? result = Template.Substitute(new JsonObject
        {
            ["whole"] = "${placed.altitude}",
            ["flag"] = "${placed.ok}",
            ["object"] = "${placed.parts[0]}",
            ["text"] = "alt=${placed.altitude} m, part ${placed.parts[0].name}, ${name}",
            ["escaped"] = "$${placed}",
            ["nested"] = new JsonArray("${name}", 3),
        }, saved);
        checks.Check((double?)result?["whole"] == 70500.5 && (bool?)result?["flag"] == true && (string?)result?["object"]?["name"] == "pod",
            "a whole-value reference keeps its JSON type");
        checks.Equal((string?)result?["text"], "alt=70500.5 m, part pod, orbit", "references inside text are written out");
        checks.Check((string?)result?["escaped"] == "${placed}" && (string?)result?["nested"]?[0] == "orbit", "$${ is a literal ${, and arrays are searched");
        checks.Check(Template.References(new JsonObject { ["a"] = "${x.y} ${z}" }).SequenceEqual(["x.y", "z"]), "references are listed for validation");
        checks.Check(Template.Problem(JsonValue.Create("${unclosed")) is not null && Template.Problem(JsonValue.Create("${a..b}")) is not null, "malformed references are found before running");
        AgentException? _ = null;
        bool missing = false;
        try
        {
            Template.Substitute(JsonValue.Create("${placed.nothing}"), saved);
        }
        catch (KeyNotFoundException error)
        {
            missing = error.Message.Contains("placed.nothing");
        }

        checks.Check(missing && _ is null, "a reference to a missing member fails with its path");
    }

    private static void Validation(CheckRunner checks)
    {
        checks.Group("scenario validation");
        var problems = new List<string>();
        JsonObject root = JsonText.ParseObject("""
            {
              "name": "bad",
              "extra": 1,
              "steps": [
                { "log": "fine" },
                { "call": "", "params": [] },
                { "expect": { "path": "never.saved", "equals": 1 } },
                { "shot": "bad name!", "maxWidth": -1 },
                { "sleep": "long" },
                { "call": "a.b", "shot": "x" },
                { "call": "a.b", "params": { "x": "${later.y}" } },
                { "call": "a.b", "save": "later", "bogus": true },
                { "expect": { "path": "later.y", "min": "low" } },
                7
              ]
            }
            """);
        Scenario parsed = ScenarioParser.Parse(root, "bad.json", problems);
        string all = string.Join("\n", problems);
        checks.Check(problems.Count >= 10, "every problem in the file is reported at once", all);
        checks.Check(all.Contains("unknown top-level key 'extra'") && all.Contains("steps[1]: 'call'") && all.Contains("steps[1]: 'params'"), "keys are named with their step index");
        checks.Check(all.Contains("steps[2]") && all.Contains("steps[6]") && all.Contains("later"), "a reference to a name no earlier step saves is refused");
        checks.Check(all.Contains("steps[3]: 'shot'") && all.Contains("steps[3]: 'maxWidth'") && all.Contains("steps[4]: 'sleep'"), "shot names and numbers are checked");
        checks.Check(all.Contains("steps[5]") && all.Contains("steps[7]: 'bogus'") && all.Contains("steps[8]") && all.Contains("steps[9]"), "two kinds in one step, unknown keys, wrong types and non-objects");
        checks.Check(parsed.Steps.Count >= 1, "the steps that are fine are still parsed");

        using var project = new TestProject();
        project.WriteFile("bad.json", root.ToJsonString());
        AgentException? invalid = ConfigChecks.Failure(() => project.Agent().RunScenario("bad.json", null, false));
        checks.Check(invalid?.Code == ErrorCodes.ScenarioInvalid && invalid.Details?["problems"] is JsonArray { Count: >= 10 }, "running an invalid file runs nothing and lists the problems");
    }

    private static void EndToEnd(CheckRunner checks)
    {
        checks.Group("scenario run against a bridge");
        using var project = new TestProject();
        AgentLayout layout = project.Layout;
        using var bridge = new InProcessBridge(layout.BridgeStateDir);
        project.WriteFile("scenario.json", """
            // A scenario that uses every step type.
            {
              "name": "demo",
              "description": "every step type",
              "steps": [
                { "log": "starting" },
                { "call": "test.mark", "params": { "n": 1 }, "save": "first" },
                { "call": "test.mark", "params": { "copy": "${first.marked.n}", "text": "alt ${first.altitude} m", "lit": "$${first}" }, "save": "second" },
                { "expect": { "path": "second.marked.copy", "equals": 1 } },
                { "expect": { "path": "first.altitude", "min": 60000, "max": 80000 } },
                { "expect": { "path": "first.nothing", "exists": false } },
                { "sleep": 0.3 },
                { "shot": "after", "maxWidth": 160, "save": "pic" },
                { "expect": { "path": "pic.small.width", "equals": 160 } },
                { "call": "test.fail", "optional": true },
                { "expect": { "path": "first.altitude", "max": 10 }, "optional": true },
              ],
            }
            """);
        var clock = Stopwatch.StartNew();
        JsonObject report = project.Agent().RunScenario("scenario.json", "out/demo", false);
        JsonArray steps = report["steps"]!.AsArray();
        checks.Check((bool?)report["ok"] == true && (int?)report["passed"] == 9 && (int?)report["failed"] == 2 && (int?)report["skipped"] == 0,
            "a scenario whose only failures are optional passes", $"{report["passed"]} passed, {report["failed"]} failed: {report["error"]}");
        checks.Check(File.Exists(project.PathOf("out/demo/report.json")) && JsonText.ParseObject(File.ReadAllText(project.PathOf("out/demo/report.json")))["steps"]!.AsArray().Count == 11,
            "report.json is written with every step");
        JsonObject second = steps[2]!.AsObject();
        checks.Check((int?)second["params"]?["copy"] == 1 && (string?)second["params"]?["text"] == "alt 70500.5 m" && (string?)second["params"]?["lit"] == "${first}",
            "the report shows parameters after substitution", second["params"]?.ToJsonString());
        checks.Check((bool?)second["reply"]?["ok"] == true && second["seconds"] is not null && (string?)second["status"] == "passed", "each step has its reply, duration and status");
        JsonObject sleep = steps[6]!.AsObject();
        checks.Check((string?)sleep["call"] == "bridge.wait" && (double?)sleep["params"]?["seconds"] == 0.3 && (double?)sleep["reply"]?["result"]?["seconds"] >= 0.3
            && (int?)sleep["timeoutMs"] == 30_300, "a sleep is a bridge.wait with a time limit of the sleep plus 30 s", sleep.ToJsonString());
        JsonObject shot = steps[7]!.AsObject();
        checks.Check((string?)shot["files"]?["path"] == project.PathOf("out/demo/07-after.png") && (string?)shot["files"]?["small"] == project.PathOf("out/demo/07-after.small.png")
            && Png.Load(project.PathOf("out/demo/07-after.small.png")).Width == 160, "a shot step saves the picture and its smaller copy, numbered by step");
        checks.Check((string?)steps[9]!["status"] == "failed" && ((string?)steps[9]!["message"])!.Contains("not_ready") && (bool?)steps[9]!["optional"] == true,
            "an optional failed step is reported with the bridge's error");
        checks.Check(((string?)steps[10]!["message"])!.Contains("above the maximum 10"), "a failed expectation says what was found");
        checks.Check(clock.Elapsed < TimeSpan.FromSeconds(20), "the run takes the time of its steps");

        project.WriteFile("stops.json", """
            { "steps": [ { "call": "test.mark", "save": "m" }, { "call": "test.fail" }, { "log": "never" }, { "expect": { "path": "m.name", "equals": "orbit" } } ] }
            """);
        JsonObject stopped = project.Agent().RunScenario("stops.json", "out/stops", false);
        checks.Check((bool?)stopped["ok"] == false && (string?)stopped["error"]?["code"] == ErrorCodes.ScenarioFailed && ((string?)stopped["error"]?["message"])!.Contains("step 1 (call test.fail)")
            && (string?)stopped["steps"]![2]!["status"] == "skipped" && (int?)stopped["skipped"] == 2, "a failed step stops the run; the rest are listed as skipped");
        checks.Check((string?)stopped["name"] == "stops", "a scenario without a name is named after its file");
        JsonObject continued = project.Agent().RunScenario("stops.json", "out/continued", true);
        checks.Check((bool?)continued["ok"] == false && (int?)continued["passed"] == 3 && (int?)continued["skipped"] == 0, "--continue-on-error runs the remaining steps but still fails");

        checks.Group("bridge commands through the controller");
        Agent agent = project.Agent();
        JsonObject pong = agent.Call("bridge.ping", null, null);
        checks.Check((bool?)pong["ok"] == true && pong["frame"] is not null && pong["id"] is null, "call returns the bridge's reply");
        checks.Check((string?)agent.Call("no.such", [], 1000)["error"]?["code"] == BridgeProtocol.Errors.UnknownMethod, "an unknown method comes back as the bridge's error reply");
        JsonObject commands = agent.Commands("test.");
        checks.Check(commands["result"]?["commands"]?.AsArray().Count == 2 && CliApp.CommandTable(commands).Contains("test.mark"), "commands lists by prefix and prints as a table");
        JsonObject photo = agent.Shot(new ShotOptions(Out: "pics/one.png", MaxWidth: 100));
        checks.Check((int?)photo["width"] == 320 && (int?)photo["small"]?["width"] == 100 && (string?)photo["small"]?["path"] == project.PathOf("pics/one.small.png"), "shot saves the picture and a copy no wider than --max-width");
        JsonObject full = agent.Shot(new ShotOptions(MaxWidth: 0));
        checks.Check(full["small"] is null && ((string?)full["path"])!.StartsWith(layout.OutDir, StringComparison.Ordinal), "with --max-width 0 there is no copy; the default folder is <home>/out");
        checks.Check(ConfigChecks.Failure(() => agent.Shot(new ShotOptions(Out: "x.jpg")))?.Code == ErrorCodes.Usage, "a screenshot must be a .png");
        JsonObject status = agent.Status();
        checks.Check((string?)status["state"] == "ready" && status["note"] is not null, "status: a bridge that answers without a run record is ready, with a note that stop cannot end it");
        bridge.Loaded = false;
        checks.Check((string?)agent.Status()["state"] == "loading", "status: loading until the game reports loaded");
        bridge.Loaded = true;
    }

    private static void Client(CheckRunner checks)
    {
        checks.Group("bridge client");
        using var project = new TestProject();
        AgentLayout layout = project.Layout;
        AgentException? none = ConfigChecks.Failure(() => BridgeClient.Open(layout.EndpointFile));
        checks.Check(none?.Code == ErrorCodes.BridgeUnreachable && none.Message.Contains("no bridge endpoint file"), "no endpoint file: unreachable, saying why");
        AgentException? notRunning = ConfigChecks.Failure(() => project.Agent().Call("bridge.ping", null, null));
        checks.Check(notRunning?.Message.Contains("ksa-agent launch") == true, "call without a game says how to start one");

        Process exited = SelfProcess.Start(["--sleeper", "0"], redirect: true);
        exited.WaitForExit();
        Directory.CreateDirectory(layout.BridgeStateDir);
        File.WriteAllText(layout.EndpointFile, new BridgeEndpoint(BridgeProtocol.Version, "127.0.0.1", 1, "t", exited.Id, "", "", "").ToJson());
        AgentException? stale = ConfigChecks.Failure(() => BridgeClient.Open(layout.EndpointFile));
        checks.Check(stale?.Code == ErrorCodes.BridgeUnreachable && stale.Message.Contains("stale"), "an endpoint file left by a process that exited is stale", stale?.Message);
        File.WriteAllText(layout.EndpointFile, "{ damaged");
        checks.Check(ConfigChecks.Failure(() => BridgeClient.Open(layout.EndpointFile))?.Message.Contains("damaged") == true, "a damaged endpoint file says so");
        File.WriteAllText(layout.EndpointFile, new BridgeEndpoint(BridgeProtocol.Version + 1, "127.0.0.1", 1, "t", Environment.ProcessId, "", "", "").ToJson());
        checks.Check(ConfigChecks.Failure(() => BridgeClient.Open(layout.EndpointFile))?.Message.Contains("protocol") == true, "another protocol version is refused");
        File.Delete(layout.EndpointFile);

        using (var first = new InProcessBridge(layout.BridgeStateDir))
        {
            using BridgeClient client = BridgeClient.Open(layout.EndpointFile);
            checks.Check((bool?)client.Call("bridge.ping")["ok"] == true, "the client talks to a running bridge");
            JsonObject slow = client.Call("bridge.wait", new JsonObject { ["seconds"] = 5 }, 200);
            checks.Check((string?)slow["error"]?["code"] == BridgeProtocol.Errors.Timeout, "the bridge's own time limit comes back as an error reply, not an exception");
            checks.Check((bool?)client.Call("bridge.ping")["ok"] == true, "the same connection keeps working afterwards");
            first.Dispose();
            using var second = new InProcessBridge(layout.BridgeStateDir);
            JsonObject again = client.Call("bridge.ping");
            checks.Check((bool?)again["ok"] == true && client.Endpoint.Port == second.Server.Port, "after the bridge restarts on another port, the client reconnects by itself");
        }

        var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        int port = ((IPEndPoint)silent.LocalEndpoint).Port;
        File.WriteAllText(layout.EndpointFile, new BridgeEndpoint(BridgeProtocol.Version, "127.0.0.1", port, "t", Environment.ProcessId, "", "", "").ToJson());
        var accepted = new List<TcpClient>();
        var acceptor = new Thread(() =>
        {
            try
            {
                while (true)
                {
                    accepted.Add(silent.AcceptTcpClient());
                }
            }
            catch (SocketException)
            {
                // The listener was stopped.
            }
        }) { IsBackground = true };
        acceptor.Start();
        using (BridgeClient client = BridgeClient.Open(layout.EndpointFile))
        {
            var clock = Stopwatch.StartNew();
            AgentException? timeout = ConfigChecks.Failure(() => client.Call("bridge.ping", null, 100));
            checks.Check(timeout?.Code == ErrorCodes.Timeout && clock.Elapsed < TimeSpan.FromSeconds(BridgeClient.GraceMs / 1000.0 + 3),
                "a bridge that never answers times out after the limit plus a grace period", timeout?.Message);
        }

        silent.Stop();
        foreach (TcpClient connection in accepted)
        {
            connection.Dispose();
        }

        var closing = new TcpListener(IPAddress.Loopback, 0);
        closing.Start();
        port = ((IPEndPoint)closing.LocalEndpoint).Port;
        File.WriteAllText(layout.EndpointFile, new BridgeEndpoint(BridgeProtocol.Version, "127.0.0.1", port, "t", Environment.ProcessId, "", "", "").ToJson());
        var closer = new Thread(() =>
        {
            using TcpClient connection = closing.AcceptTcpClient();
            using var reader = new StreamReader(connection.GetStream());
            reader.ReadLine();
        }) { IsBackground = true };
        closer.Start();
        using (BridgeClient client = BridgeClient.Open(layout.EndpointFile))
        {
            AgentException? dropped = ConfigChecks.Failure(() => client.Call("game.quit", null, 2000));
            checks.Check(dropped?.Code == ErrorCodes.BridgeDisconnected, "a connection closed after the request is 'bridge_disconnected' (stop counts that as the game quitting)", dropped?.Message);
        }

        closer.Join();
        closing.Stop();
    }
}
