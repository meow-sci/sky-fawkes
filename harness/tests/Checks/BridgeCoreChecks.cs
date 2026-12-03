using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using AgentBridge.Core;
using KsaAgent.Protocol;

namespace KsaAgent.Checks;

/// <summary>A mod's own marker attribute, as another mod would declare it: matched by name, not by reference.</summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class AgentCommandAttribute(string name) : Attribute
{
    public string Name { get; } = name;
    public string Summary { get; set; } = "";
    public string[] Params { get; set; } = [];
}

internal static class SampleModCommands
{
    public static int Counter = 5;
    public static readonly List<string> Names = ["alpha", "beta"];
    public static Dictionary<string, double> Table = new() { ["one"] = 1.0 };
    public static SamplePoint Point = new() { X = 1, Y = 2 };
    public static SampleMode Mode = SampleMode.Idle;
    public static object? Held = null;
    private static string Secret => "hidden";

    [AgentCommand("sample.echo", Summary = "Returns its parameters.", Params = ["text:string - anything"])]
    private static string Echo(string json) => json;

    [AgentCommand("sample.count")]
    internal static object Count() => new { counter = Counter };

    [AgentCommand("sample.boom")]
    internal static string Boom() => throw new InvalidOperationException("sample failure");

    [AgentCommand("sample.picky")]
    internal static string Picky(string json) => throw new ArgumentException("'size' must be Low or High.");

    public static int Add(int a, int b) => a + b;

    public static string Describe(SamplePoint point, SampleMode mode) => $"{point.X},{point.Y},{mode}";

    public static int Length(List<string> names) => names.Count;
}

internal sealed class SamplePoint
{
    public double X;
    public double Y { get; set; }
    public SamplePoint? Next = null;
}

internal enum SampleMode
{
    Idle,
    Busy,
}

/// <summary>The bridge's core, run without the game: a thread stands in for the game's frame loop.</summary>
public static class BridgeCoreChecks
{
    public static void Run(CheckRunner checks)
    {
        string folder = Path.Combine(Path.GetTempPath(), "ksa-agent-checks-" + Guid.NewGuid().ToString("N"));
        var registry = new CommandRegistry();
        var dispatcher = new Dispatcher();
        BridgeCommands.Registry = registry;
        BridgeCommands.Dispatcher = dispatcher;
        BridgeCommands.GameStatus = () => new JsonObject { ["phase"] = "checks" };
        BridgeCommands.Pacer = new FramePacer();
        registry.AddBuiltIns(typeof(BridgeServer).Assembly);
        int extensions = registry.AddExtensions(AppDomain.CurrentDomain.GetAssemblies(), bridge: typeof(string).Assembly);
        BridgeCommands.Rescan = () => registry.AddExtensions(AppDomain.CurrentDomain.GetAssemblies(), bridge: typeof(string).Assembly);

        using var server = new BridgeServer(registry, dispatcher, folder, "test", "none");
        bool pumping = true;
        bool paused = false;
        var pump = new Thread(() =>
        {
            while (pumping)
            {
                if (!paused)
                {
                    dispatcher.Pump();
                }

                Thread.Sleep(2);
            }
        }) { IsBackground = true };

        try
        {
            server.Start();
            pump.Start();

            checks.Group("endpoint file");
            BridgeEndpoint? endpoint = BridgeEndpoint.TryParse(File.ReadAllText(server.EndpointPath));
            checks.Check(endpoint is not null && endpoint.Port == server.Port && endpoint.Token == server.Token && endpoint.Pid == Environment.ProcessId,
                "the endpoint file names the port, token and process");
            checks.Check(endpoint!.Protocol == BridgeProtocol.Version && endpoint.Host == "127.0.0.1", "it names the protocol version and the loopback address");
            checks.Check(BridgeEndpoint.TryParse("{}") is null && BridgeEndpoint.TryParse("not json") is null, "a damaged endpoint file is rejected, not thrown on");

            using var client = new Client(server.Port, server.Token);

            checks.Group("requests");
            JsonObject pong = client.Call("bridge.ping");
            checks.Check((bool?)pong["ok"] == true && (bool?)pong["result"]?["pong"] == true, "bridge.ping answers");
            checks.Check((string?)client.Raw("{\"id\":1,\"method\":\"bridge.ping\"}")["error"]?["code"] == BridgeProtocol.Errors.Unauthorized, "a request without the token is refused");
            checks.Check((string?)client.Raw("{\"id\":1,\"token\":\"wrong\",\"method\":\"bridge.ping\"}")["error"]?["code"] == BridgeProtocol.Errors.Unauthorized, "a wrong token is refused");
            checks.Check((string?)client.Raw("this is not json")["error"]?["code"] == BridgeProtocol.Errors.BadRequest, "a line that is not JSON gets bad_request, and the connection survives");
            checks.Check((string?)client.Call("no.such")["error"]?["code"] == BridgeProtocol.Errors.UnknownMethod, "an unknown method is reported");
            JsonObject withId = client.Raw($"{{\"id\":\"abc\",\"token\":\"{server.Token}\",\"method\":\"bridge.ping\"}}");
            checks.Check((string?)withId["id"] == "abc", "the reply echoes the request id");

            checks.Group("status and listing");
            JsonObject status = client.Call("bridge.status");
            checks.Check((string?)status["result"]?["game"]?["phase"] == "checks" && (bool?)status["result"]?["mainThreadRunning"] == true, "bridge.status reports the game part and a running main thread");

            JsonObject pacing = client.Call("bridge.pacing", new JsonObject { ["fps"] = 24, ["idleFps"] = 2, ["idleAfterSeconds"] = 5 });
            checks.Check(
                (double?)pacing["result"]?["fps"] == 24 && (double?)pacing["result"]?["idleFps"] == 2 && (double?)pacing["result"]?["idleAfterSeconds"] == 5,
                "bridge.pacing changes the frame caps and reports them",
                pacing.ToJsonString());
            checks.Check((double?)client.Call("bridge.status")["result"]?["pacing"]?["fps"] == 24, "bridge.status includes the frame caps");
            JsonObject listing = client.Call("bridge.commands", new JsonObject { ["prefix"] = "sample." });
            JsonArray listed = listing["result"]!["commands"]!.AsArray();
            checks.Check(extensions == 4 && listed.Count == 4, "four commands were found in the other 'mod' by attribute name", $"added {extensions}, listed {listed.Count}");
            checks.Check((string?)listed[2]!["name"] == "sample.echo" && (string?)listed[2]!["summary"] == "Returns its parameters." && listed[2]!["params"]!.AsArray().Count == 1,
                "an extension's summary and parameters come from its own attribute");
            checks.Check(client.Call("bridge.commands")["result"]!["commands"]!.AsArray().Count >= 12, "the built-in commands are listed");

            checks.Group("commands on the frame thread");
            JsonObject waited = client.Call("bridge.wait", new JsonObject { ["frames"] = 5 });
            checks.Check((long?)waited["result"]?["frames"] >= 5, "bridge.wait spans frames");
            JsonObject timed = client.Call("bridge.frameTimes", new JsonObject { ["frames"] = 6, ["uncapped"] = true });
            checks.Check(
                (int?)timed["result"]?["frames"] == 6 && (double?)timed["result"]?["ms"]?["mean"] > 0
                    && (double?)timed["result"]?["ms"]?["max"] >= (double?)timed["result"]?["ms"]?["median"]
                    && (bool?)timed["result"]?["uncapped"] == true,
                "bridge.frameTimes measures the time between frames",
                timed.ToJsonString());
            checks.Check((double?)client.Call("bridge.status")["result"]?["pacing"]?["fps"] == 24, "bridge.frameTimes puts the frame cap back after an uncapped measurement");
            checks.Check((string?)client.Call("bridge.frameTimes", new JsonObject { ["frames"] = 1 })["error"]?["code"] == BridgeProtocol.Errors.InvalidParams,
                "bridge.frameTimes refuses fewer than two frames");
            JsonObject echo = client.Call("sample.echo", new JsonObject { ["text"] = "héllo\nworld", ["n"] = 3 });
            checks.Check((string?)echo["result"]?["text"] == "héllo\nworld" && (int?)echo["result"]?["n"] == 3, "an extension returning JSON text gets JSON back, non-ASCII and newlines intact");
            checks.Check((int?)client.Call("sample.count")["result"]?["counter"] == 5, "an extension returning an object is serialised");
            JsonObject boom = client.Call("sample.boom");
            checks.Check((string?)boom["error"]?["code"] == BridgeProtocol.Errors.Failed && ((string?)boom["error"]?["message"])!.Contains("sample failure"), "an exception in a command becomes an error reply");
            JsonObject picky = client.Call("sample.picky", new JsonObject { ["size"] = "Huge" });
            checks.Check(
                (string?)picky["error"]?["code"] == BridgeProtocol.Errors.InvalidParams && (string?)picky["error"]?["message"] == "'size' must be Low or High.",
                "an extension's ArgumentException is reported as invalid parameters, message intact",
                picky.ToJsonString());
            checks.Check((bool?)client.Call("bridge.ping")["ok"] == true, "the bridge still answers after a failed command");

            checks.Group("reflection");
            checks.Check((int?)Get(client, "KsaAgent.Checks.SampleModCommands.Counter") == 5, "reads a static field");
            checks.Check((string?)Get(client, "KsaAgent.Checks.SampleModCommands.Secret") == "hidden", "reads a private static property");
            checks.Check((string?)Get(client, "KsaAgent.Checks.SampleModCommands.Names[1]") == "beta", "indexes a list");
            checks.Check((double?)Get(client, "KsaAgent.Checks.SampleModCommands.Table[\"one\"]") == 1.0 && (double?)Get(client, "KsaAgent.Checks.SampleModCommands.Table[one]") == 1.0,
                "indexes a dictionary by a quoted or bare key");
            checks.Check((int?)Get(client, "KsaAgent.Checks.SampleModCommands.Add(2, 40)") == 42, "calls a static method inside a path");
            checks.Check((int?)Get(client, "KsaAgent.Checks.SampleModCommands.Names.Count") == 2, "follows members of a value");
            checks.Check((int?)Get(client, "System.Math.Max(3, 9)") == 9 && (int?)Get(client, "System.Environment.ProcessId") == Environment.ProcessId, "reaches framework types");
            JsonNode? point = Get(client, "KsaAgent.Checks.SampleModCommands.Point");
            checks.Check((double?)point?["X"] == 1.0 && (double?)point?["Y"] == 2.0 && point?["Next"] is null && (string?)point?["$type"] == "SamplePoint", "an object is shown as its fields and properties");

            checks.Check((int?)client.Call("reflect.set", new JsonObject { ["path"] = "KsaAgent.Checks.SampleModCommands.Counter", ["value"] = 9 })["result"]?["value"] == 9 && SampleModCommands.Counter == 9,
                "sets a static field");
            client.Call("reflect.set", new JsonObject { ["path"] = "KsaAgent.Checks.SampleModCommands.Point.Y", ["value"] = 7.5 });
            client.Call("reflect.set", new JsonObject { ["path"] = "KsaAgent.Checks.SampleModCommands.Mode", ["value"] = "busy" });
            client.Call("reflect.set", new JsonObject { ["path"] = "KsaAgent.Checks.SampleModCommands.Names[0]", ["value"] = "first" });
            client.Call("reflect.set", new JsonObject { ["path"] = "KsaAgent.Checks.SampleModCommands.Table[\"two\"]", ["value"] = 2 });
            checks.Check(SampleModCommands.Point.Y == 7.5 && SampleModCommands.Mode == SampleMode.Busy && SampleModCommands.Names[0] == "first" && SampleModCommands.Table["two"] == 2.0,
                "sets a property of an object, an enum by name, a list item and a dictionary entry");
            client.Call("reflect.set", new JsonObject { ["path"] = "KsaAgent.Checks.SampleModCommands.Held", ["value"] = "@KsaAgent.Checks.SampleModCommands.Point" });
            checks.Check(ReferenceEquals(SampleModCommands.Held, SampleModCommands.Point), "a value starting with @ is passed by reference");
            JsonObject described = client.Call("reflect.call", new JsonObject
            {
                ["path"] = "KsaAgent.Checks.SampleModCommands",
                ["method"] = "Describe",
                ["args"] = new JsonArray("@KsaAgent.Checks.SampleModCommands.Point", "Busy"),
            });
            checks.Check((string?)described["result"]?["value"] == "1,7.5,Busy", "reflect.call converts arguments, including references and enums");
            checks.Check((int?)client.Call("reflect.call", new JsonObject { ["path"] = "KsaAgent.Checks.SampleModCommands.Names", ["method"] = "IndexOf", ["args"] = new JsonArray("beta") })["result"]?["value"] == 1,
                "reflect.call calls an instance method");
            JsonObject members = client.Call("reflect.members", new JsonObject { ["path"] = "KsaAgent.Checks.SampleModCommands", ["filter"] = "e" });
            checks.Check(members["result"]!["methods"]!.AsArray().Any(m => ((string?)m)!.Contains("Describe(SamplePoint point, SampleMode mode)")), "reflect.members lists signatures");
            checks.Check(client.Call("reflect.types", new JsonObject { ["text"] = "samplemodcommands" })["result"]!["types"]!.AsArray().Count == 1, "reflect.types finds a type by part of its name");
            checks.Check((string?)client.Call("reflect.get", new JsonObject { ["path"] = "No.Such.Type.Member" })["error"]?["code"] == BridgeProtocol.Errors.InvalidParams, "a path with no type is invalid_params");
            checks.Check((string?)client.Call("reflect.get", new JsonObject { ["path"] = "KsaAgent.Checks.SampleModCommands.Nope" })["error"]?["code"] == BridgeProtocol.Errors.InvalidParams, "a missing member is invalid_params");
            checks.Check((string?)client.Call("reflect.get", new JsonObject { ["path"] = "KsaAgent.Checks.SampleModCommands.Point.Next.X" })["error"]?["code"] == BridgeProtocol.Errors.InvalidParams, "reading through null says so");

            checks.Group("time limits");
            JsonObject slow = client.Call("bridge.wait", new JsonObject { ["seconds"] = 5 }, timeoutMs: 150);
            checks.Check((string?)slow["error"]?["code"] == BridgeProtocol.Errors.Timeout, "a command that runs past its limit reports timeout");
            paused = true;
            Thread.Sleep(30);
            JsonObject idle = client.Call("bridge.wait", timeoutMs: 150);
            checks.Check((string?)idle["error"]?["code"] == BridgeProtocol.Errors.MainThreadIdle, "a command the frame thread never picks up reports main_thread_idle");
            checks.Check((bool?)client.Call("bridge.status")["ok"] == true, "bridge.status still answers while the frame thread is stopped");
            paused = false;
            checks.Check((bool?)client.Call("bridge.wait")["ok"] == true, "commands run again once frames resume");

            checks.Group("several clients");
            int ok = 0;
            Thread[] threads = [.. Enumerable.Range(0, 6).Select(_ => new Thread(() =>
            {
                using var other = new Client(server.Port, server.Token);
                for (int i = 0; i < 20; i++)
                {
                    if ((int?)other.Call("reflect.get", new JsonObject { ["path"] = "KsaAgent.Checks.SampleModCommands.Add(1, 2)" })["result"]?["value"] == 3)
                    {
                        Interlocked.Increment(ref ok);
                    }
                }
            }))];
            foreach (Thread thread in threads)
            {
                thread.Start();
            }

            foreach (Thread thread in threads)
            {
                thread.Join();
            }

            checks.Check(ok == 120, "six connections, 120 calls, all answered", $"{ok} answered");

            checks.Group("shutdown");
            dispatcher.Close();
            checks.Check((string?)client.Call("bridge.wait")["error"]?["code"] == BridgeProtocol.Errors.ShuttingDown, "after closing, commands are refused");
            server.Dispose();
            checks.Check(!File.Exists(server.EndpointPath), "the endpoint file is removed when the server stops");
        }
        finally
        {
            pumping = false;
            server.Dispose();
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
    }

    private static JsonNode? Get(Client client, string path)
    {
        JsonObject reply = client.Call("reflect.get", new JsonObject { ["path"] = path });
        return (bool?)reply["ok"] == true ? reply["result"]!["value"] : throw new InvalidOperationException($"{path}: {reply["error"]}");
    }

    /// <summary>A minimal protocol client, written here on purpose so the checks do not share the controller's client.</summary>
    private sealed class Client : IDisposable
    {
        private readonly TcpClient _tcp;
        private readonly StreamReader _reader;
        private readonly NetworkStream _stream;
        private readonly string _token;
        private int _next;

        public Client(int port, string token)
        {
            _tcp = new TcpClient();
            _tcp.Connect("127.0.0.1", port);
            _stream = _tcp.GetStream();
            _reader = new StreamReader(_stream, new UTF8Encoding(false));
            _token = token;
        }

        public JsonObject Call(string method, JsonObject? parameters = null, int? timeoutMs = null)
        {
            var request = new JsonObject { ["id"] = ++_next, ["token"] = _token, ["method"] = method, ["params"] = parameters };
            if (timeoutMs is not null)
            {
                request["timeoutMs"] = timeoutMs;
            }

            return Raw(request.ToJsonString());
        }

        public JsonObject Raw(string line)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(line + "\n");
            _stream.Write(bytes, 0, bytes.Length);
            string reply = _reader.ReadLine() ?? throw new IOException("the bridge closed the connection");
            return JsonNode.Parse(reply)!.AsObject();
        }

        public void Dispose() => _tcp.Dispose();
    }
}
