using System.Text.Json.Nodes;
using KsaAgent.Bridge;
using KsaAgent.Common;
using KsaAgent.Configuration;
using KsaAgent.Deployment;
using KsaAgent.Logs;
using KsaAgent.Processes;
using KsaAgent.Protocol;

namespace KsaAgent.Commands;

/// <summary>
/// The command layer: one method per operation, each returning the JSON document that describes what it did, with
/// <c>"ok"</c> first. The CLI and the MCP server are two thin faces over these methods. A failure is either thrown
/// as an <see cref="AgentException"/> or, when the document itself explains it (doctor, a scenario, startup calls),
/// returned with <c>"ok": false</c> and an <c>"error"</c> member.
/// </summary>
internal sealed partial class Agent(AgentContext context)
{
    private GameSearch? _game;

    private AgentConfig Config => context.Config;

    private AgentLayout Layout => context.Layout;

    private ProgressLog Log => context.Log;

    public JsonObject Paths()
    {
        GameSearch game = FindGame();
        string? starMapVersion = Layout.StarMapVersionToUse(Config);
        string? starMapDir = starMapVersion is null ? null : Layout.StarMapDir(starMapVersion);
        HostInfo host = Host(game.Directory, starMapDir ?? Layout.StarMapDir("<not installed>"));
        return new JsonObject
        {
            ["ok"] = true,
            ["projectRoot"] = Config.ProjectRoot,
            ["configFile"] = Config.ConfigFile,
            ["localConfigFile"] = Config.LocalConfigFile,
            ["home"] = Layout.Home,
            ["instance"] = new JsonObject { ["name"] = Config.Instance, ["source"] = Config.InstanceSource, ["dir"] = Layout.InstanceDir },
            ["profile"] = ProfileSummary(null),
            ["game"] = GameJson(game),
            ["host"] = new JsonObject { ["kind"] = host.Kind, ["executable"] = host.Executable, ["leadingArgs"] = JsonText.Strings(host.LeadingArgs), ["problem"] = host.Problem },
            ["starmap"] = new JsonObject
            {
                ["configured"] = Config.StarMapVersion,
                ["version"] = starMapVersion,
                ["dir"] = starMapDir,
                ["installed"] = starMapDir is not null && File.Exists(Path.Combine(starMapDir, "StarMap.dll")),
            },
            ["files"] = new JsonObject
            {
                ["instanceDir"] = Layout.InstanceDir,
                ["settings"] = Layout.SettingsFile,
                ["manifest"] = Layout.ManifestFile,
                ["mods"] = Layout.ModsDir,
                ["endpoint"] = Layout.EndpointFile,
                ["runFile"] = Layout.RunFile,
                ["stdoutLog"] = Layout.StdoutLog,
                ["gameLogs"] = Layout.GameLogsDir,
                ["consoleLog"] = Layout.ConsoleLog,
                ["bridgeLog"] = Layout.BridgeLog,
                ["out"] = Layout.OutDir,
                ["videoOut"] = Layout.VideoOutDir,
                ["videoSession"] = Layout.VideoSessionFile,
            },
        };
    }

    /// <summary>
    /// The instance's state: <c>stopped</c>, <c>starting</c> (no bridge yet), <c>loading</c>, <c>ready</c>,
    /// <c>unresponsive</c> (the process lives but the bridge does not answer, or the main thread stalls) or
    /// <c>crashed</c> (the run was not stopped, yet its process is gone).
    /// </summary>
    public JsonObject Status()
    {
        RunRecord? run = RunRecord.Load(Layout.RunFile);
        var result = new JsonObject { ["ok"] = true, ["instance"] = Config.Instance };
        bool recordedRunning = run?.State == RunRecord.Running;
        ProcessState process = run is null ? ProcessState.Gone : Liveness(run);
        string state;
        JsonObject? bridgeStatus = null;
        string? bridgeError = null;
        if (run is not null && recordedRunning && process == ProcessState.Gone)
        {
            state = "crashed";
            result["logTail"] = LogTails(run, 20);
        }
        else
        {
            (bridgeStatus, bridgeError) = ProbeBridge(run);
            bool alive = process != ProcessState.Gone || bridgeStatus is not null;
            if (!alive)
            {
                state = "stopped";
            }
            else if (bridgeStatus is null)
            {
                bool young = run is not null && DateTime.UtcNow - run.StartedUtc < TimeSpan.FromSeconds(Config.ReadyTimeoutSeconds);
                state = young && !File.Exists(Layout.EndpointFile) ? "starting" : "unresponsive";
            }
            else
            {
                state = ClassifyBridge(bridgeStatus);
            }

            if (run is null || !recordedRunning)
            {
                result["note"] = alive ? "The game runs, but was not launched by ksa-agent (or its run was stopped); stop cannot end it." : null;
            }
        }

        result["state"] = state;
        result["profile"] = run?.Profile;
        result["run"] = run?.ToJson();
        result["process"] = run is null ? null : new JsonObject
        {
            ["launcherPid"] = run.LauncherPid,
            ["gamePid"] = run.GamePid,
            ["state"] = process.ToString().ToLowerInvariant(),
        };
        result["bridge"] = bridgeStatus;
        result["bridgeError"] = bridgeError;
        return result;
    }

    /// <summary>"ready", "loading" or "unresponsive" from a <c>bridge.status</c> result.</summary>
    public static string ClassifyBridge(JsonObject status)
    {
        bool loaded = (bool?)status["game"]?["loaded"] == true;
        bool running = (bool?)status["mainThreadRunning"] == true;
        return loaded ? running ? "ready" : "unresponsive" : "loading";
    }

    /// <summary>The selected profile (option, then KSA_AGENT_PROFILE, then the file), or null when none is selected.</summary>
    public ProfileSpec? SelectProfile(string? option)
    {
        string name = string.IsNullOrWhiteSpace(option) ? Config.Profile : option.Trim();
        if (name.Length == 0)
        {
            return null;
        }

        return Config.FindProfile(name)
            ?? throw new AgentException(ErrorCodes.Usage, $"There is no profile \"{name}\"; {ConfigLoader.DescribeProfiles(Config.Profiles)}.");
    }

    internal GameSearch FindGame() =>
        _game ??= GameLocator.Locate(Config, context.GameFolders ?? GameLocator.ConventionalFolders(context.Os, context.Environment));

    private string RequireGame()
    {
        GameSearch game = FindGame();
        if (game.Directory is not null)
        {
            return game.Directory;
        }

        throw new AgentException(ErrorCodes.GameNotFound,
            game.Problem ?? $"The game folder (the one with KSA.dll) was not found. Set game.path in {AgentConfig.LocalFileName} or {ConfigLoader.GameDirEnv}.",
            new JsonObject { ["tried"] = JsonText.Strings(game.Tried) });
    }

    /// <summary>The version for settings.toml and meta.toml: the configured one, else the one KSA.dll reports.</summary>
    private string? GameVersion()
    {
        if (Config.GameVersion.Length > 0)
        {
            return Config.GameVersion;
        }

        return FindGame().Directory is { } dir ? GameLocator.ReadVersion(dir) : null;
    }

    private HostInfo Host(string? gameDir, string starMapDir) => HostResolver.Resolve(context.Os, gameDir, starMapDir, context.Environment, File.Exists);

    private JsonObject GameJson(GameSearch game) => new()
    {
        ["dir"] = game.Directory,
        ["foundBy"] = game.Directory is null ? null : game.FoundBy,
        ["version"] = game.Directory is null ? null : GameLocator.ReadVersion(game.Directory),
        ["configuredVersion"] = Config.GameVersion.Length == 0 ? null : Config.GameVersion,
        ["problem"] = game.Problem,
        ["tried"] = game.Directory is null ? JsonText.Strings(game.Tried) : null,
    };

    private JsonObject ProfileSummary(string? option)
    {
        string name = string.IsNullOrWhiteSpace(option) ? Config.Profile : option.Trim();
        string source = string.IsNullOrWhiteSpace(option) ? Config.ProfileSource : "--profile";
        return new JsonObject
        {
            ["selected"] = name.Length == 0 ? null : name,
            ["source"] = name.Length == 0 ? null : source,
            ["available"] = new JsonArray([.. Config.Profiles.Select(p => (JsonNode?)new JsonObject { ["name"] = p.Name, ["description"] = p.Description })]),
        };
    }

    /// <summary>
    /// Whether the recorded run's process still lives. The launcher decides on Unix (it is the game); on Windows
    /// the game's own process counts too, because cmd.exe may be gone while the game is not.
    /// </summary>
    private static ProcessState Liveness(RunRecord run)
    {
        ProcessState launcher = ProcessProbe.Probe(run.LauncherPid, run.LauncherStartUtc);
        if (launcher != ProcessState.Gone || run.GamePid is not int game || run.GameStartUtc is not DateTime gameStart || game == run.LauncherPid)
        {
            return launcher;
        }

        return ProcessProbe.Probe(game, gameStart);
    }

    /// <summary>True when the recorded run may still be running (a process that cannot be identified counts as running).</summary>
    private bool IsRunning(out RunRecord? run)
    {
        run = RunRecord.Load(Layout.RunFile);
        return run is not null && run.State == RunRecord.Running && Liveness(run) != ProcessState.Gone;
    }

    /// <summary>
    /// Records the game's process from the endpoint file when the launcher is not the game (Windows): the bridge
    /// reports its own process id, which is accepted when that process started after the launch.
    /// </summary>
    private void DiscoverGamePid(RunRecord run)
    {
        if (run.GamePid is not null)
        {
            return;
        }

        try
        {
            BridgeEndpoint endpoint = BridgeClient.ReadEndpoint(Layout.EndpointFile);
            DateTime? started = ProcessProbe.StartTimeUtc(endpoint.Pid);
            if (started is DateTime time && time >= run.LauncherStartUtc - ProcessProbe.Tolerance && time <= DateTime.UtcNow)
            {
                run.GamePid = endpoint.Pid;
                run.GameStartUtc = time;
                run.Save(Layout.RunFile);
            }
        }
        catch (AgentException)
        {
            // No bridge yet: try again later.
        }
    }

    /// <summary><c>bridge.status</c> with a short limit, or the reason it is not available.</summary>
    private (JsonObject? Status, string? Error) ProbeBridge(RunRecord? run)
    {
        try
        {
            using BridgeClient client = BridgeClient.Open(Layout.EndpointFile);
            JsonObject reply = client.Call("bridge.status", null, 3_000);
            if (run is not null && run.State == RunRecord.Running)
            {
                DiscoverGamePid(run);
            }

            return (bool?)reply["ok"] == true ? (reply["result"]?.DeepClone() as JsonObject, null) : (null, (string?)reply["error"]?["message"]);
        }
        catch (AgentException error)
        {
            return (null, error.Message);
        }
    }

    /// <summary>The last lines of the run's output and of the newest game log, to explain a crash.</summary>
    private JsonObject LogTails(RunRecord? run, int lines)
    {
        string stdout = run?.StdoutLog is { Length: > 0 } path ? path : Layout.StdoutLog;
        string? gameLog = LogFiles.NewestGameLog(Layout.GameLogsDir, run?.StartedUtc.AddSeconds(-2), run?.GamePid);
        var tails = new JsonObject
        {
            ["stdout"] = JsonText.Strings(LogFiles.Tail(LogFiles.ReadLines(stdout), lines)),
            ["stdoutFile"] = stdout,
        };
        if (gameLog is not null)
        {
            tails["game"] = JsonText.Strings(LogFiles.Tail(LogFiles.ReadLines(gameLog), lines));
            tails["gameFile"] = gameLog;
        }

        if (File.Exists(Layout.ConsoleLog) && File.GetLastWriteTimeUtc(Layout.ConsoleLog) >= (run?.StartedUtc ?? DateTime.MinValue).AddSeconds(-2))
        {
            tails["console"] = JsonText.Strings(LogFiles.Tail(LogFiles.ReadLines(Layout.ConsoleLog), lines));
        }

        return tails;
    }

    private BridgeClient OpenBridge()
    {
        try
        {
            return BridgeClient.Open(Layout.EndpointFile);
        }
        catch (AgentException error) when (error.Code == ErrorCodes.BridgeUnreachable)
        {
            bool running = IsRunning(out _);
            throw new AgentException(ErrorCodes.BridgeUnreachable,
                error.Message + (running
                    ? " The game process is running; it may still be starting ('ksa-agent status')."
                    : $" Instance '{Config.Instance}' is not running; start it with 'ksa-agent launch'."));
        }
    }
}
