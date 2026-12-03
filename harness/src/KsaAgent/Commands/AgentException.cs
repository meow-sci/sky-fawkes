using System.Text.Json.Nodes;

namespace KsaAgent.Commands;

/// <summary>
/// A failure the command layer reports to its caller. Both faces turn it into the same JSON:
/// <c>{"ok":false,"error":{"code":...,"message":...},...details}</c>, so an agent can branch on the code.
/// </summary>
internal sealed class AgentException : Exception
{
    public AgentException(string code, string message, JsonObject? details = null)
        : base(message)
    {
        Code = code;
        Details = details;
    }

    public string Code { get; }

    /// <summary>Extra members merged into the failure document, such as log tails that explain a crash.</summary>
    public JsonObject? Details { get; }

    /// <summary>
    /// The exception as the command layer's failure: file system errors become <see cref="ErrorCodes.Io"/>, and
    /// anything else that escaped is a fault of the tool itself (<see cref="ErrorCodes.Unexpected"/>).
    /// </summary>
    public static AgentException From(Exception error) => error switch
    {
        AgentException agent => agent,
        IOException or UnauthorizedAccessException => new AgentException(ErrorCodes.Io, error.Message),
        _ => new AgentException(ErrorCodes.Unexpected, $"{error.GetType().Name}: {error.Message}"),
    };

    /// <summary>The failure document: <c>{"ok": false, "error": {"code", "message"}, ...details}</c>.</summary>
    public JsonObject ToJson()
    {
        var document = new JsonObject
        {
            ["ok"] = false,
            ["error"] = new JsonObject { ["code"] = Code, ["message"] = Message },
        };
        foreach ((string name, JsonNode? value) in Details ?? [])
        {
            document[name] = value?.DeepClone();
        }

        return document;
    }
}

/// <summary>The controller's own error codes. Bridge replies keep the bridge's codes (<c>BridgeProtocol.Errors</c>).</summary>
internal static class ErrorCodes
{
    /// <summary>The command line or tool arguments are wrong.</summary>
    public const string Usage = "usage";

    /// <summary>ksa-agent.json (or its local override) is missing, unreadable or invalid.</summary>
    public const string Config = "config";

    public const string NotFound = "not_found";
    public const string Io = "io";
    public const string GameNotFound = "game_not_found";
    public const string StarMapMissing = "starmap_missing";
    public const string InstanceMissing = "instance_missing";

    /// <summary>A mod's staged build folder is missing or incomplete.</summary>
    public const string StageMissing = "stage_missing";

    /// <summary>The instance's game is running, and the command must not change files under it.</summary>
    public const string Running = "running";

    public const string NotRunning = "not_running";

    /// <summary>Another ksa-agent command holds the instance's lock.</summary>
    public const string Locked = "locked";

    public const string BuildFailed = "build_failed";
    public const string DownloadFailed = "download_failed";
    public const string HashMismatch = "hash_mismatch";
    public const string LaunchFailed = "launch_failed";

    /// <summary>The game process ended while starting.</summary>
    public const string Crashed = "crashed";

    /// <summary>A log line that always means the run is broken (bad settings file, a mod that failed to load).</summary>
    public const string BadLogLine = "bad_log_line";

    public const string Timeout = "timeout";

    /// <summary>No bridge answers: no endpoint file, a stale one, or a refused connection.</summary>
    public const string BridgeUnreachable = "bridge_unreachable";

    /// <summary>The connection closed before the bridge replied.</summary>
    public const string BridgeDisconnected = "bridge_disconnected";

    /// <summary>The bridge answered with <c>ok:false</c>; the message carries its code.</summary>
    public const string BridgeError = "bridge_error";

    /// <summary>The recorded process could not be proven to be ours, so it was not touched.</summary>
    public const string KillRefused = "kill_refused";

    public const string Image = "image";
    public const string ScenarioInvalid = "scenario_invalid";
    public const string ScenarioFailed = "scenario_failed";

    /// <summary>A launch reached ready, but a startup call that is not optional failed; the game is left running.</summary>
    public const string StartupFailed = "startup_failed";

    /// <summary>One or more doctor checks failed.</summary>
    public const string Doctor = "doctor";

    /// <summary>OBS Studio is not installed where the harness looks (video).</summary>
    public const string ObsNotFound = "obs_not_found";

    /// <summary>OBS's WebSocket server is switched off, or OBS never wrote its configuration (video).</summary>
    public const string ObsWebSocketDisabled = "obs_websocket_disabled";

    /// <summary>Nothing answers on OBS's WebSocket port, or OBS closed the connection (video).</summary>
    public const string ObsUnreachable = "obs_unreachable";

    /// <summary>OBS refused the password from its own configuration (video).</summary>
    public const string ObsAuthFailed = "obs_auth_failed";

    /// <summary>OBS answered a request with an error status (video).</summary>
    public const string ObsRequestFailed = "obs_request_failed";

    /// <summary>OBS is recording, streaming or otherwise in use by someone else, so the harness leaves it alone (video).</summary>
    public const string ObsBusy = "obs_busy";

    /// <summary>OBS is running, and the command must not change its files (video setup).</summary>
    public const string ObsRunning = "obs_running";

    /// <summary>The game's window is not among the windows OBS can capture (video).</summary>
    public const string WindowNotFound = "window_not_found";

    /// <summary>This system offers no capture source the harness can drive without a person (video).</summary>
    public const string VideoUnsupported = "video_unsupported";

    /// <summary>ffmpeg (or ffprobe) is not installed where the harness looks.</summary>
    public const string FfmpegMissing = "ffmpeg_missing";

    /// <summary>ffmpeg ran and failed.</summary>
    public const string FfmpegFailed = "ffmpeg_failed";

    /// <summary>A recording started by the harness is already running (video start).</summary>
    public const string Recording = "recording";

    /// <summary>A fault in ksa-agent itself; the message names the exception.</summary>
    public const string Unexpected = "unexpected";
}
