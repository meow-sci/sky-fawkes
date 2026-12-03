using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace KsaAgent.Protocol;

/// <summary>
/// The wire contract between the in-game bridge and anything that drives it. Compiled into both sides from this one
/// file, so neither can drift.
/// </summary>
/// <remarks>
/// Transport: TCP on the loopback interface. Each request is one line of UTF-8 JSON and gets exactly one line back;
/// a connection may carry any number of requests, one after another.
/// <code>
/// request   {"id":"7","token":"...","method":"vehicle.list","params":{...},"timeoutMs":30000}
/// success   {"id":"7","ok":true,"result":{...},"frame":1234,"ms":3.1}
/// failure   {"id":"7","ok":false,"error":{"code":"invalid_params","message":"..."},"frame":1234,"ms":0.2}
/// </code>
/// The bridge announces where it listens by writing <see cref="EndpointFile"/> into
/// <c>&lt;instance&gt;/<see cref="StateFolder"/>/</c>, where the instance is the game's user-data folder.
/// </remarks>
internal static class BridgeProtocol
{
    /// <summary>Raised when a message changes meaning or shape incompatibly.</summary>
    public const int Version = 1;

    /// <summary>Folder under the instance folder that holds everything the bridge writes.</summary>
    public const string StateFolder = "agent-bridge";

    public const string EndpointFile = "endpoint.json";

    /// <summary>Folder under <see cref="StateFolder"/> for images captured without an explicit path.</summary>
    public const string CaptureFolder = "captures";

    /// <summary>StarMap's variable for the instance (user-data) folder; the bridge and the controller both read it.</summary>
    public const string InstanceEnv = "STARMAP_INSTANCE_PATH";

    /// <summary>Optional fixed port. Unset or 0 lets the operating system choose a free one.</summary>
    public const string PortEnv = "KSA_AGENT_PORT";

    /// <summary>Optional fixed token. Unset makes the bridge generate one per run.</summary>
    public const string TokenEnv = "KSA_AGENT_TOKEN";

    public const int MaxLineBytes = 4 * 1024 * 1024;
    public const int DefaultTimeoutMs = 30_000;
    public const int MaxTimeoutMs = 3_600_000;

    public static class Errors
    {
        /// <summary>The line was not a JSON object with a string <c>method</c>.</summary>
        public const string BadRequest = "bad_request";
        public const string Unauthorized = "unauthorized";
        public const string UnknownMethod = "unknown_method";
        public const string InvalidParams = "invalid_params";

        /// <summary>The game is not in a state where the command makes sense (still loading, no vehicle, ...).</summary>
        public const string NotReady = "not_ready";

        /// <summary>The command started but did not finish within its time limit.</summary>
        public const string Timeout = "timeout";

        /// <summary>The game's main thread did not pick the command up in time (loading screen, modal loop, hang).</summary>
        public const string MainThreadIdle = "main_thread_idle";

        /// <summary>The command threw; <c>message</c> carries the exception.</summary>
        public const string Failed = "failed";
        public const string ShuttingDown = "shutting_down";
    }
}

/// <summary>What the bridge writes to disk so a controller can find and authenticate to it.</summary>
internal sealed record BridgeEndpoint(
    int Protocol,
    string Host,
    int Port,
    string Token,
    int Pid,
    string StartedUtc,
    string BridgeVersion,
    string GameVersion)
{
    public string ToJson()
    {
        var node = new JsonObject
        {
            ["protocol"] = Protocol,
            ["host"] = Host,
            ["port"] = Port,
            ["token"] = Token,
            ["pid"] = Pid,
            ["startedUtc"] = StartedUtc,
            ["bridgeVersion"] = BridgeVersion,
            ["gameVersion"] = GameVersion,
        };
        return node.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    public static BridgeEndpoint? TryParse(string json)
    {
        try
        {
            if (JsonNode.Parse(json) is not JsonObject node)
            {
                return null;
            }

            string? host = (string?)node["host"];
            string? token = (string?)node["token"];
            int port = (int?)node["port"] ?? 0;
            if (string.IsNullOrEmpty(host) || string.IsNullOrEmpty(token) || port is <= 0 or > 65535)
            {
                return null;
            }

            return new BridgeEndpoint(
                (int?)node["protocol"] ?? 0,
                host,
                port,
                token,
                (int?)node["pid"] ?? 0,
                (string?)node["startedUtc"] ?? string.Empty,
                (string?)node["bridgeVersion"] ?? string.Empty,
                (string?)node["gameVersion"] ?? string.Empty);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    public static string Timestamp(DateTime utc) => utc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
}
