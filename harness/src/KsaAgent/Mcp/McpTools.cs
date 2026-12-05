using System.Text.Json.Nodes;
using KsaAgent.Commands;
using KsaAgent.Common;
using KsaAgent.Imaging;

namespace KsaAgent.Mcp;

/// <summary>What a tool call produced: the command layer's JSON, and optionally a PNG to show the model.</summary>
internal sealed record ToolOutput(JsonObject Result, string? ImagePath = null);

/// <summary>One MCP tool: its name, description, input schema and the command-layer call behind it.</summary>
internal sealed record McpTool(string Name, string Description, JsonObject InputSchema, Func<Agent, ToolArguments, ToolOutput> Run);

/// <summary>
/// The tools of the MCP server, each a thin mapping from its arguments to one <see cref="Agent"/> method, exactly
/// as the CLI maps its options. Schemas are strict (<c>additionalProperties: false</c>), and arguments are checked
/// against them before anything runs.
/// </summary>
internal static class McpTools
{
    private static readonly string[] WaitStates = [Agent.WaitReady, Agent.WaitBridge, Agent.WaitNone];
    private static readonly string[] LogSourceNames = [.. Agent.LogSources, "all"];

    public static IReadOnlyList<McpTool> All { get; } = Create();

    public static McpTool? Find(string name) => All.FirstOrDefault(t => t.Name == name);

    private static List<McpTool> Create()
    {
        JsonObject Profile() => Text("Launch profile to apply (its settings, environment and startup calls). Default: KSA_AGENT_PROFILE, then the configuration's \"profile\". ksa_doctor lists the profiles.");
        JsonObject LaunchSchema(string extra = "") => Schema(new()
        {
            ["load"] = Text("Save game to load at start (passed to the game as -load <save>)."),
            ["wait"] = Choice("What to wait for: ready (default; loaded with a running main thread), bridge (the bridge answers) or none.", WaitStates),
            ["timeoutSeconds"] = Number("How long to wait, in seconds. Default: the configuration's launch.readyTimeoutSeconds."),
            ["build"] = Flag("Build the bridge and mods, and deploy, before starting."),
            ["deploy"] = Flag("Deploy mods, content and vehicle designs before starting."),
            ["args"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "Extra arguments for the game." },
            ["profile"] = Profile(),
            ["startup"] = Flag("Run the startup calls (launch.startup, then the profile's) once the game is ready. Default true." + extra),
        });

        return
        [
            new("ksa_status",
                "The instance's state: stopped, starting, loading, ready, unresponsive or crashed, with the run record and bridge.status when the bridge answers. Cheap; use it to see whether the game is up.",
                Schema([]), (agent, _) => new(agent.Status())),
            new("ksa_doctor",
                "Checks everything a launch needs without changing anything: dotnet, game folder and version, StarMap, instance, settings.toml, manifest.toml, each mod's stage and installed copy, content and vehicle folders, profiles, running state. Each failed check names its fix.",
                Schema([]), (agent, _) => new(agent.Doctor())),
            new("ksa_paths",
                "Where everything is: project root, configuration files, home, instance, game folder, StarMap, and every log and state file.",
                Schema([]), (agent, _) => new(agent.Paths())),
            new("ksa_setup",
                "One-time preparation: installs StarMap (verified download), creates the instance, builds mods whose stage is missing, then deploys. Safe to repeat.",
                Schema(new() { ["force"] = Flag("Download and unpack StarMap again."), ["profile"] = Profile() }),
                (agent, a) => new(agent.Setup(a.Bool("force"), a.Str("profile")))),
            new("ksa_build",
                "Runs the build command of the bridge and each enabled mod (or only the named ones). Output goes to the server's stderr; a failure returns the last lines.",
                Schema(new() { ["only"] = Text("Comma-separated mod ids to build; default: the bridge and every enabled mod.") }),
                (agent, a) => new(agent.Build(a.Str("only")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)))),
            new("ksa_deploy",
                "Brings the instance up to date: mirrors staged mods into mods/, removes unlisted mod folders, writes manifest.toml, copies content and vehicle designs (never deleting the player's files), applies settings.toml. Refuses while the game runs unless force.",
                Schema(new() { ["build"] = Flag("Build first."), ["force"] = Flag("Deploy even though the game is running (it keeps what it already loaded)."), ["profile"] = Profile() }),
                (agent, a) => new(agent.Deploy(a.Bool("build"), a.Bool("force"), a.Str("profile")))),
            new("ksa_launch",
                "Starts the game for this instance and waits until it is ready (by default). Applies the profile's settings.toml values first; after ready, runs the startup calls. Fails early with log tails when the game dies or logs a fatal line. A failed startup call gives error code startup_failed with the game left running. Fails if the instance already runs: use ksa_restart.",
                LaunchSchema(), (agent, a) => new(agent.Launch(LaunchOptionsFrom(a)))),
            new("ksa_stop",
                "Ends the game this instance launched: asks it to quit through the bridge, waits, then kills the recorded process if needed. Never touches other processes. Succeeds when already stopped.",
                Schema(new() { ["kill"] = Flag("Kill at once without asking the game to quit."), ["timeoutSeconds"] = Number("How long to wait for a clean exit (default 30).") }),
                (agent, a) => new(agent.Stop(a.Num("timeoutSeconds"), a.Bool("kill")))),
            new("ksa_restart",
                "Stops the instance if it runs, then launches it (same options as ksa_launch). Use it after code changes with build: true, since mods load only at start.",
                LaunchSchema(), (agent, a) => new(agent.Restart(LaunchOptionsFrom(a)))),
            new("ksa_commands",
                "The running game's bridge commands with their parameters (\"name:type! - description\", ! = required) and whether they run on the main thread. Mods add their own; check here before ksa_call.",
                Schema(new() { ["prefix"] = Text("Only commands whose name starts with this, e.g. \"vehicle.\".") }),
                (agent, a) => new(agent.Commands(a.Str("prefix")))),
            new("ksa_call",
                "Calls any bridge command and returns its reply {ok, result | error, frame, ms}. Main-thread commands fail with main_thread_idle while the game loads.",
                Schema(new()
                {
                    ["method"] = Text("The command, e.g. \"bridge.status\"."),
                    ["params"] = new JsonObject { ["type"] = "object", ["description"] = "The command's parameters." },
                    ["timeoutMs"] = Integer("Time limit in milliseconds (default 30000)."),
                }, "method"),
                (agent, a) =>
                {
                    JsonObject reply = agent.Call(a.Str("method")!, a.Object("params"), a.Int("timeoutMs"));
                    return new(reply);
                }),
            new("ksa_screenshot",
                "Captures the game window to a PNG (default under the home's out/ folder) and returns the paths, sizes and, by default, the image itself scaled to maxWidth.",
                Schema(new()
                {
                    ["ui"] = Flag("Include the game's windows."),
                    ["hud"] = Flag("Include the flight HUD."),
                    ["scale"] = Integer("Render at this multiple of the window size."),
                    ["maxWidth"] = Integer("Width of the scaled copy (default 1280; 0 = no copy)."),
                    ["warmFrames"] = Integer("Frames to render before capturing."),
                    ["out"] = Text("Where to save the PNG."),
                    ["includeImage"] = Flag("Return the (scaled) image to the model. Default true."),
                }),
                (agent, a) =>
                {
                    JsonObject shot = agent.Shot(new ShotOptions(a.Str("out"), a.Bool("ui"), a.Bool("hud"), a.Int("scale"), a.Int("maxWidth") ?? 1280, a.Int("warmFrames")));
                    string? image = a.Bool("includeImage", true) ? (string?)shot["small"]?["path"] ?? (string?)shot["path"] : null;
                    return new(shot, image);
                }),
            new("ksa_image_diff",
                "Compares two PNG files of the same size: mean absolute difference per channel, fraction of changed pixels and their bounding box. With out (or includeImage) also writes a picture: image A dimmed, changed pixels red.",
                Schema(new()
                {
                    ["a"] = Text("First PNG."),
                    ["b"] = Text("Second PNG."),
                    ["out"] = Text("Where to write the difference picture."),
                    ["threshold"] = Integer("A pixel counts as changed when a channel differs by more than this (0-255, default 12)."),
                    ["includeImage"] = Flag("Return the difference picture (scaled to 1280 wide) to the model. Default false."),
                }, "a", "b"),
                (agent, a) =>
                {
                    bool include = a.Bool("includeImage");
                    string? output = a.Str("out") ?? (include ? agent.DefaultOutFile("diff") : null);
                    JsonObject diff = agent.ImageDiff(a.Str("a")!, a.Str("b")!, output, a.Int("threshold") ?? 12);
                    return new(diff, include ? agent.ScaledForModel((string)diff["out"]!) : null);
                }),
            new("ksa_image_sheet",
                "Several PNG files as one labelled grid, returned as an image: the way to look at a set of screenshots side by side in one call. Pictures are shrunk to fit, never enlarged.",
                Schema(new()
                {
                    ["paths"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "The PNG files, in reading order." },
                    ["labels"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "One label per picture (default: the file names)." },
                    ["out"] = Text("Where to write the sheet (default under the home's out/ folder)."),
                    ["columns"] = Integer("Pictures per row (default: the most nearly square grid)."),
                    ["maxWidth"] = Integer("Width of the sheet at most (default 1600)."),
                    ["includeImage"] = Flag("Return the sheet to the model. Default true."),
                }, "paths"),
                (agent, a) =>
                {
                    JsonObject sheet = agent.ImageSheet(a.Strings("paths") ?? [], a.Str("out") ?? agent.DefaultOutFile("sheet"), a.Int("columns") ?? 0, a.Int("maxWidth") ?? ContactSheet.DefaultMaxWidth, a.Strings("labels") ?? []);
                    return new(sheet, a.Bool("includeImage", true) ? agent.ScaledForModel((string)sheet["out"]!) : null);
                }),
            new("ksa_image_stats",
                "Brightness statistics of a PNG: mean/min/max of R, G, B and luma, and the fractions of bright (luma > 200) and dark (< 16) pixels. Tells a rendered scene from a black or blown-out frame.",
                Schema(new() { ["path"] = Text("The PNG file.") }, "path"),
                (agent, a) => new(agent.ImageStats(a.Str("path")!))),
            new("ksa_logs",
                "The last lines of the game's newest log, the macOS console log, the run's stdout and the bridge's log, colour escapes removed.",
                Schema(new()
                {
                    ["source"] = Choice("Which log (default all).", LogSourceNames),
                    ["tail"] = Integer("Lines per source (default 60; 0 = all)."),
                    ["grep"] = Text("Only lines containing this text (any case)."),
                    ["sinceLaunch"] = Flag("Only what the current run wrote."),
                }),
                (agent, a) => new(agent.Logs(new LogsOptions(a.Str("source") ?? "all", a.Int("tail") ?? 60, a.Str("grep"), a.Bool("sinceLaunch"))))),
            new("ksa_run_scenario",
                "Runs a scenario file (steps: call, shot, sleep, expect, log) against the running game and returns its report (also written to <out>/report.json) and, when it took pictures, all of them as one labelled grid (<out>/sheet.png). With check, only validates the file, which needs no game.",
                Schema(new()
                {
                    ["path"] = Text("The scenario JSON file."),
                    ["out"] = Text("Output folder (default under the home's out/ folder)."),
                    ["continueOnError"] = Flag("Run the remaining steps after a failed one."),
                    ["check"] = Flag("Only read and validate the file."),
                    ["includeImage"] = Flag("Return the grid of the run's pictures to the model. Default true."),
                }, "path"),
                (agent, a) =>
                {
                    if (a.Bool("check"))
                    {
                        return new(agent.CheckScenario(a.Str("path")!));
                    }

                    JsonObject run = agent.RunScenario(a.Str("path")!, a.Str("out"), a.Bool("continueOnError"));
                    return new(run, a.Bool("includeImage", true) && (string?)run["sheet"] is { } sheet ? agent.ScaledForModel(sheet) : null);
                }),
            new("ksa_video_setup",
                "What recording video needs: whether OBS Studio is installed and running, its WebSocket server settings (enabled, port, password required; never the password), and whether ffmpeg/ffprobe were found. enableWebsocket switches OBS's WebSocket server on in its configuration (refused while OBS runs).",
                Schema(new() { ["enableWebsocket"] = Flag("Switch OBS's WebSocket server on in its configuration file. Refused while OBS is running.") }),
                (agent, a) => new(agent.VideoSetup(a.Bool("enableWebsocket")))),
            new("ksa_video_start",
                "Starts recording the game window with OBS (started hidden when not running) in the harness's own OBS profile and scene collection: one source capturing the game window, title bar cropped, cursor hidden, canvas = the game's picture size. The user's OBS profile and scene collection are restored by ksa_video_stop. Fails when the game is not running or its window is not found. Agents cannot watch video: stop, then read it with ksa_video_frames.",
                Schema(VideoStartSchema()),
                (agent, a) => new(agent.VideoStart(VideoStartFrom(a)))),
            new("ksa_video_stop",
                "Stops the recording, waits until OBS has finished the file, moves it to start's out, switches OBS back to the user's profile and scene collection and quits OBS if the harness started it. Returns the file's path, size, duration and (with ffprobe) width, height and frame rate.",
                Schema(new() { ["keepObs"] = Flag("Leave an OBS the harness started running, for the next recording.") }),
                (agent, a) => new(agent.VideoStop(a.Bool("keepObs")))),
            new("ksa_video_record",
                "ksa_video_start, a wait of seconds, then ksa_video_stop, in one call. The game draws at its own capped frame rate (4 fps when no command runs), so to judge motion use start/stop around a scenario or bridge.wait, and raise the caps with bridge.pacing (fps=60, idleFps=60) for a new picture in every frame at 60 fps.",
                Schema(new(VideoStartSchema()) { ["seconds"] = Number("How long to record, in seconds."), ["keepObs"] = Flag("Leave an OBS the harness started running.") }, "seconds"),
                (agent, a) => new(agent.VideoRecord(a.Num("seconds")!.Value, VideoStartFrom(a), a.Bool("keepObs")))),
            new("ksa_video_frames",
                "Consecutive frames of a video (or every n-th) from a time on, cut out with ffmpeg and returned as one labelled sheet image: the way to look at fast motion. Labels are the frames' times; \" =\" marks a frame identical to the one before (no new picture was drawn). Needs ffmpeg.",
                Schema(new()
                {
                    ["file"] = Text("The video file (.mkv, .mp4, .mov)."),
                    ["at"] = Number("Time of the first frame, in seconds."),
                    ["count"] = Integer("How many frames (default 8, at most 64)."),
                    ["every"] = Integer("Take every n-th frame (default 1: consecutive)."),
                    ["rect"] = Text("Only this part of each frame: \"x,y,width,height\" in the video's pixels."),
                    ["columns"] = Integer("Frames per row (default: the most nearly square grid)."),
                    ["maxWidth"] = Integer("Width of the sheet at most (default 1600)."),
                    ["out"] = Text("Where to write the sheet PNG (default under the home's out/ folder)."),
                    ["includeImage"] = Flag("Return the sheet to the model. Default true."),
                }, "file", "at"),
                (agent, a) =>
                {
                    JsonObject strip = agent.VideoFrames(new VideoFramesOptions(
                        a.Str("file")!, a.Num("at")!.Value, a.Str("out") ?? agent.DefaultOutFile("frames"), a.Int("count") ?? 8, a.Int("every") ?? 1,
                        a.Str("rect"), a.Int("columns") ?? 0, a.Int("maxWidth") ?? ContactSheet.DefaultMaxWidth));
                    return new(strip, a.Bool("includeImage", true) ? agent.ScaledForModel((string)strip["out"]!) : null);
                }),
        ];
    }

    private static Dictionary<string, JsonObject> VideoStartSchema() => new()
    {
        ["fps"] = Integer("Frames per second of the video (default 60)."),
        ["out"] = Text("Where the finished file goes: .mkv, .mp4 or .mov (default: OBS's name under the home's out/video folder)."),
        ["empty"] = Flag("Record an empty scene instead of the game: checks the OBS setup without a game."),
        ["size"] = Text("The empty scene's size, WIDTHxHEIGHT (default 1280x720)."),
    };

    private static VideoStartOptions VideoStartFrom(ToolArguments a) => new(a.Int("fps") ?? Agent.DefaultVideoFps, a.Str("out"), a.Bool("empty"), a.Str("size"));

    private static LaunchOptions LaunchOptionsFrom(ToolArguments a) => new(
        Profile: a.Str("profile"),
        Load: a.Str("load"),
        Wait: a.Str("wait") ?? Agent.WaitReady,
        TimeoutSeconds: a.Num("timeoutSeconds"),
        Build: a.Bool("build"),
        Deploy: a.Bool("deploy"),
        Startup: a.Bool("startup", true),
        ExtraArgs: a.Strings("args"));

    private static JsonObject Schema(Dictionary<string, JsonObject> properties, params string[] required)
    {
        var schema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject([.. properties.Select(p => KeyValuePair.Create(p.Key, (JsonNode?)p.Value))]),
            ["additionalProperties"] = false,
        };
        if (required.Length > 0)
        {
            schema["required"] = JsonText.Strings(required);
        }

        return schema;
    }

    private static JsonObject Text(string description) => new() { ["type"] = "string", ["description"] = description };

    private static JsonObject Flag(string description) => new() { ["type"] = "boolean", ["description"] = description };

    private static JsonObject Integer(string description) => new() { ["type"] = "integer", ["description"] = description };

    private static JsonObject Number(string description) => new() { ["type"] = "number", ["description"] = description };

    private static JsonObject Choice(string description, string[] values) =>
        new() { ["type"] = "string", ["enum"] = JsonText.Strings(values), ["description"] = description };
}

/// <summary>A tool call's arguments, checked against the tool's schema before use.</summary>
internal sealed class ToolArguments
{
    private readonly JsonObject _values;

    private ToolArguments(JsonObject values) => _values = values;

    /// <summary>Checks <paramref name="arguments"/> against <paramref name="schema"/>; throws a usage error listing every problem.</summary>
    public static ToolArguments Check(JsonObject schema, JsonNode? arguments)
    {
        if (arguments is not null and not JsonObject)
        {
            throw new AgentException(ErrorCodes.Usage, "The tool's arguments must be a JSON object.");
        }

        var values = (JsonObject?)arguments ?? [];
        var properties = (JsonObject)schema["properties"]!;
        var problems = new List<string>();
        foreach ((string name, JsonNode? value) in values)
        {
            if (properties[name] is not JsonObject property)
            {
                problems.Add($"unknown argument '{name}' (the tool takes {(properties.Count == 0 ? "no arguments" : string.Join(", ", properties.Select(p => p.Key)))})");
                continue;
            }

            if (value is null)
            {
                // A null argument means "not given".
                continue;
            }

            string type = (string)property["type"]!;
            bool ok = type switch
            {
                "string" => value is JsonValue v && v.TryGetValue(out string? _),
                "boolean" => value is JsonValue v && v.TryGetValue(out bool _),
                "integer" => JsonText.TryNumber(value, out double n) && n == Math.Floor(n) && Math.Abs(n) <= int.MaxValue,
                "number" => JsonText.TryNumber(value, out _),
                "object" => value is JsonObject,
                "array" => value is JsonArray array && array.All(item => item is JsonValue s && s.TryGetValue(out string? _)),
                _ => true,
            };
            if (!ok)
            {
                problems.Add($"'{name}' must be {(type == "array" ? "an array of strings" : (type is "integer" or "object" ? "an " : "a ") + type)}, not {JsonText.ToCompact(value)}");
                continue;
            }

            if (property["enum"] is JsonArray choices && !choices.Any(c => (string?)c == (string?)value))
            {
                problems.Add($"'{name}' must be one of {string.Join(", ", choices.Select(c => (string?)c))}, not {JsonText.ToCompact(value)}");
            }
        }

        foreach (JsonNode? required in schema["required"] as JsonArray ?? [])
        {
            if (values[(string)required!] is null)
            {
                problems.Add($"'{(string?)required}' is required");
            }
        }

        if (problems.Count > 0)
        {
            throw new AgentException(ErrorCodes.Usage, $"Invalid arguments: {string.Join("; ", problems)}.");
        }

        return new ToolArguments(values);
    }

    public string? Str(string name) => (string?)_values[name];

    public bool Bool(string name, bool fallback = false) => (bool?)_values[name] ?? fallback;

    public int? Int(string name) => _values[name] is JsonNode node && JsonText.TryNumber(node, out double n) ? (int)n : null;

    public double? Num(string name) => _values[name] is JsonNode node && JsonText.TryNumber(node, out double n) ? n : null;

    public JsonObject? Object(string name) => _values[name]?.DeepClone() as JsonObject;

    public List<string>? Strings(string name) => _values[name] is JsonArray array ? [.. array.Select(i => (string)i!)] : null;
}
