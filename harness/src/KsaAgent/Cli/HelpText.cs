using System.Text;

namespace KsaAgent.Cli;

/// <summary>Every command's options and its help text, in the order <c>ksa-agent --help</c> lists them.</summary>
internal static class HelpText
{
    /// <summary>Words that only group sub-commands ("image stats", "image diff", ...).</summary>
    public static readonly string[] Groups = ["image", "video"];

    private const string ProfileOption = "  --profile <name>      the launch profile whose settings (and, for launch, environment and startup calls) apply;\n" +
                                         "                        default: KSA_AGENT_PROFILE, then \"profile\" in ksa-agent.json\n";

    private const string LaunchOptions =
        "  --load <save>         load this save game (passed to the game as -load <save>)\n" +
        "  --wait <state>        ready (default): the game is loaded and its main thread runs (two polls in a row)\n" +
        "                        bridge: the bridge answers;  none: return as soon as the process started\n" +
        "  --timeout <s>         how long to wait (default launch.readyTimeoutSeconds)\n" +
        "  --deploy              deploy first;  --build: build and deploy first\n" +
        ProfileOption +
        "  --no-startup          do not run the startup calls (launch.startup, then the profile's) after ready\n" +
        "  -- <args>             extra arguments for the game\n" +
        "The profile's settings are written to settings.toml before every start. A startup call that fails and is not\n" +
        "optional makes the result ok:false with code startup_failed; the game keeps running.\n";

    public static readonly CommandSpec[] Commands =
    [
        new("paths", "ksa-agent paths", "where everything is: project, home, game, StarMap, instance, logs",
            "Resolved locations: project root, config files, home, instance, selected profile, game folder and how it\n" +
            "was found, the program that starts StarMap, the StarMap folder and every file the harness reads or writes.\n",
            [], []),
        new("doctor", "ksa-agent doctor", "check everything a launch needs, changing nothing",
            "Checks dotnet, the game folder, its version, StarMap, the host program, the instance, settings.toml,\n" +
            "manifest.toml, each mod's stage and installed copy, content and vehicle folders, profiles, what recording\n" +
            "video needs (OBS, its WebSocket server, ffmpeg; only ever warnings) and the running state. Every check has name,\n" +
            "ok, detail and, when it fails, a fix. Exit 1 when a check fails.\n",
            [], []),
        new("setup", "ksa-agent setup [--force] [--profile <name>]", "install StarMap, create the instance, build what is missing, deploy",
            "Downloads StarMap (verifying its SHA-256) when it is not installed, creates the instance folder, builds\n" +
            "the mods whose stage folder is missing, then deploys. Safe to run again.\n" +
            "  --force               download and unpack StarMap again\n" + ProfileOption,
            ["profile"], ["force"]),
        new("build", "ksa-agent build [--only <id>[,<id>]]", "run the build command of the bridge and the enabled mods",
            "Runs each build command (no shell, in the project root), streaming its output to stderr.\n" +
            "  --only <id>           build only these mods (repeat the option or separate ids with commas)\n",
            ["only"], []),
        new("deploy", "ksa-agent deploy [--build] [--force] [--profile <name>]", "bring the instance up to date",
            "Mirrors each enabled mod's stage folder into <instance>/mods/<id>, deletes mod folders the configuration\n" +
            "does not name, writes manifest.toml, copies content folders (adding and replacing files, never deleting),\n" +
            "installs vehicle designs into <instance>/Vehicles (never deleting other designs) and applies settings.toml.\n" +
            "  --build               build first\n" +
            "  --force               deploy even though the game is running (it keeps what it already loaded)\n" + ProfileOption,
            ["profile"], ["build", "force"]),
        new("launch", "ksa-agent launch [--load <save>] [--wait ready|bridge|none] [--timeout <s>] [--deploy] [--build] [--profile <name>] [--no-startup] [-- <args>]",
            "start the game and wait until it is ready",
            "Starts StarMap and the game detached (output in <home>/runs/<instance>.stdout.log) and waits. Fails early\n" +
            "when the process dies or a log shows a line that always means failure.\n" + LaunchOptions,
            ["load", "wait", "timeout", "profile"], ["deploy", "build", "no-startup"], AllowRest: true),
        new("stop", "ksa-agent stop [--timeout <s>] [--kill]", "end the game this instance launched",
            "Asks the game to quit through the bridge, waits, then kills the recorded process tree if it is still there.\n" +
            "Only the recorded process is ever touched, after checking its start time. Stopping twice is fine.\n" +
            "  --timeout <s>         how long to wait for a clean exit (default 30)\n" +
            "  --kill                kill at once, without asking the game to quit\n",
            ["timeout"], ["kill"]),
        new("restart", "ksa-agent restart [launch options]", "stop (if running), then launch",
            "Stops the instance when it runs, then launches it with the given options.\n" + LaunchOptions,
            ["load", "wait", "timeout", "profile"], ["deploy", "build", "no-startup"], AllowRest: true),
        new("status", "ksa-agent status", "stopped, starting, loading, ready, unresponsive or crashed",
            "The run record, whether its process lives and, when the bridge answers, bridge.status.\n",
            [], []),
        new("call", "ksa-agent call <method> [key=value ...] [--params <json>] [--timeout-ms <n>]", "call one bridge command",
            "Prints the bridge's reply: {ok, result | error, frame, ms}. Exit 1 when ok is false.\n" +
            "  key=value             a parameter; the value is JSON when it parses (3, true, null, \"text\", [1,2], {...}),\n" +
            "                        else a string; a.b=1 makes {\"a\":{\"b\":1}}\n" +
            "  --params <json>       a JSON object of parameters (key=value words are applied over it)\n" +
            "  --timeout-ms <n>      the command's time limit (default 30000)\n" +
            "'ksa-agent commands' lists the methods the running game offers.\n",
            ["params", "timeout-ms"], [], MinWords: 1, MaxWords: int.MaxValue),
        new("commands", "ksa-agent commands [prefix] [--text]", "list the bridge's commands",
            "The bridge's bridge.commands reply: {ok, result:{commands:[{name, summary, params, mainThread, source}]}}.\n" +
            "  prefix                only commands whose name starts with it, e.g. vehicle.\n" +
            "  --text                a readable table instead of JSON\n",
            [], ["text"], MaxWords: 1),
        new("shot", "ksa-agent shot [--out <file.png>] [--ui] [--hud] [--scale <n>] [--max-width <px>] [--warm-frames <n>]", "take a screenshot",
            "Captures the game window through capture.screenshot and, when it is wider than --max-width, writes a smaller\n" +
            "copy beside it (<name>.small.png).\n" +
            "  --out <file.png>      where to save it (default <home>/out/shot-<UTC time>.png)\n" +
            "  --ui                  include the game's windows;  --hud: include the flight HUD\n" +
            "  --scale <n>           render at n times the window size\n" +
            "  --max-width <px>      width of the small copy (default 1280; 0: no copy)\n" +
            "  --warm-frames <n>     frames to render before capturing\n",
            ["out", "scale", "max-width", "warm-frames"], ["ui", "hud"]),
        new("image stats", "ksa-agent image stats <png>", "brightness statistics of a PNG",
            "Width, height; mean, min and max of R, G, B and luma (0-255); the fraction of pixels brighter than luma 200\n" +
            "and darker than 16.\n",
            [], [], MinWords: 1, MaxWords: 1),
        new("image diff", "ksa-agent image diff <a.png> <b.png> [--out <diff.png>] [--threshold <0-255>]", "compare two PNGs of the same size",
            "Mean absolute difference per channel and overall, the fraction of pixels whose largest channel difference\n" +
            "exceeds the threshold (default 12) and their bounding box.\n" +
            "  --out <diff.png>      also write a picture: image A dimmed to grey, changed pixels red\n",
            ["out", "threshold"], [], MinWords: 2, MaxWords: 2),
        new("image crop", "ksa-agent image crop <png> --rect x,y,w,h --out <png>", "cut a rectangle out of a PNG",
            "Writes the rectangle (in pixels) to a new PNG.\n",
            ["rect", "out"], [], MinWords: 1, MaxWords: 1),
        new("image scale", "ksa-agent image scale <png> --max-width <px> --out <png>", "shrink a PNG to a maximum width",
            "Writes a copy no wider than --max-width (area-averaged in linear light).\n",
            ["max-width", "out"], [], MinWords: 1, MaxWords: 1),
        new("image sheet", "ksa-agent image sheet <png> [<png> ...] --out <png> [--columns <n>] [--max-width <px>] [--labels a,b,...]", "several PNGs as one labelled grid",
            "Shrinks the pictures into a grid in the order given, each above its label, so a set of screenshots can be\n" +
            "read and compared in one look. Pictures are never enlarged.\n" +
            "  --out <png>           where to write the sheet\n" +
            "  --columns <n>         pictures per row (default: the most nearly square grid)\n" +
            "  --max-width <px>      width of the sheet at most (default 1600)\n" +
            "  --labels a,b,...      one label per picture (default: the file names); capitals, digits and - _ . , : / ( ) % + = #\n",
            ["out", "columns", "max-width", "labels"], [], MinWords: 1, MaxWords: int.MaxValue),
        new("logs", "ksa-agent logs [--source game|console|stdout|bridge|all] [--tail <n>] [--grep <text>] [--since-launch]", "read the logs",
            "The newest game log, the macOS console log, the run's standard output and the bridge's log, colour escapes\n" +
            "removed: {ok, files:{source: path}, <source>: [lines]}.\n" +
            "  --source <name>       one source, or all (default)\n" +
            "  --tail <n>            the last n lines of each (default 60; 0: all)\n" +
            "  --grep <text>         only lines containing the text (any case)\n" +
            "  --since-launch        only what the current run wrote\n",
            ["source", "tail", "grep"], ["since-launch"]),
        new("run", "ksa-agent run <scenario.json> [--out <dir>] [--continue-on-error] [--check]", "run a scenario file",
            "Runs the steps (call, shot, sleep, expect, log) against the running game and writes <out>/report.json and,\n" +
            "when the run took pictures, <out>/sheet.png: all of them in one labelled grid.\n" +
            "A sleep step is a bridge.wait, so the game keeps its working frame rate while it waits.\n" +
            "  --out <dir>           output folder (default <home>/out/<name>-<UTC time>)\n" +
            "  --continue-on-error   run the remaining steps after a failed one\n" +
            "  --check               only read and validate the file; needs no game\n",
            ["out"], ["continue-on-error", "check"], MinWords: 1, MaxWords: 1),
        new("video setup", "ksa-agent video setup [--enable-websocket]", "what recording needs: OBS, its WebSocket server, ffmpeg",
            "Reports whether OBS Studio is installed (where, which version) and running, its WebSocket server settings\n" +
            "(enabled, port, whether a password is required; never the password) and whether ffmpeg and ffprobe were found.\n" +
            "  --enable-websocket    switch OBS's WebSocket server on in its configuration file (the only change the harness\n" +
            "                        makes to the user's OBS setup); refused while OBS runs\n",
            [], ["enable-websocket"]),
        new("video start", "ksa-agent video start [--fps <n>] [--out <file>] [--empty] [--size WxH]", "start recording the game window with OBS",
            VideoStartText, ["fps", "out", "size"], ["empty"]),
        new("video stop", "ksa-agent video stop [--keep-obs]", "stop recording, finish the file, switch OBS back",
            "Stops the recording, waits until OBS has finished the file, moves it to start's --out, switches OBS back to the\n" +
            "profile and scene collection it had before, and quits OBS if the harness started it. Prints the file's path,\n" +
            "size and duration and, when ffprobe is found, its width, height and average frame rate.\n" +
            "  --keep-obs            leave an OBS the harness started running, for the next recording\n",
            [], ["keep-obs"]),
        new("video record", "ksa-agent video record --seconds <n> [--fps <n>] [--out <file>] [--empty] [--size WxH] [--keep-obs]", "start, wait, stop in one command",
            "video start, a wait of --seconds in this process, then video stop. The game keeps its own frame rate: 30 fps\n" +
            "while commands run and 4 fps when idle in the low profile, so a wait here shows little motion. To judge motion,\n" +
            "use video start and stop around a scenario or a bridge.wait, and for a new picture in every frame of a 60 fps\n" +
            "video raise the caps first ('call bridge.pacing fps=60 idleFps=60'; put them back afterwards).\n" +
            "  --seconds <n>         how long to record\n" + VideoStartOptions +
            "  --keep-obs            leave an OBS the harness started running\n",
            ["seconds", "fps", "out", "size"], ["empty", "keep-obs"]),
        new("video frames", "ksa-agent video frames <file> --at <s> --out <strip.png> [--count <n>] [--every <n>] [--rect x,y,w,h] [--columns <n>] [--max-width <px>]",
            "consecutive frames of a video as one labelled sheet (needs ffmpeg)",
            "Cuts frames out of a video with ffmpeg, from --at seconds on, and lays them out as one labelled grid (like\n" +
            "image sheet). Each label is the frame's time in the file; \" =\" after it marks a frame that differs from the one\n" +
            "before only by the encoder's noise (no pixel by more than 64 levels): no new picture was drawn in between.\n" +
            "The single frames stay in <out>-frames/.\n" +
            "  --at <s>              the time of the first frame, in seconds\n" +
            "  --out <strip.png>     where to write the sheet\n" +
            "  --count <n>           how many frames (default 8, at most 64)\n" +
            "  --every <n>           take every n-th frame (default 1: consecutive frames)\n" +
            "  --rect x,y,w,h        only this part of each frame, in the video's pixels\n" +
            "  --columns <n>         frames per row (default: the most nearly square grid)\n" +
            "  --max-width <px>      width of the sheet at most (default 1600)\n",
            ["at", "out", "count", "every", "rect", "columns", "max-width"], [], MinWords: 1, MaxWords: 1),
        new("mcp", "ksa-agent mcp", "serve the same commands as MCP tools over standard input and output",
            "A Model Context Protocol server (JSON-RPC 2.0, one message per line). The configuration is read again for\n" +
            "every tool call. Progress goes to stderr.\n",
            [], []),
    ];

    private const string VideoStartOptions =
        "  --fps <n>             frames per second of the video (default 60)\n" +
        "  --out <file>          where the finished file goes (.mkv, .mp4 or .mov; default: OBS's name under <home>/out/video)\n" +
        "  --empty               record an empty scene instead of the game: checks the OBS setup without a game\n" +
        "  --size WxH            the empty scene's size (default 1280x720)\n";

    private const string VideoStartText =
        "Starts OBS when it is not running (hidden; the harness remembers that it started it), connects to its WebSocket\n" +
        "server with the password from OBS's own configuration, switches to the profile and scene collection \"ksa-agent\"\n" +
        "(created when missing; the current ones are remembered and restored by video stop), makes the scene hold exactly\n" +
        "one source capturing the game's window (title bar cropped, cursor hidden), sets the canvas to the game's picture\n" +
        "size and the frame rate, and starts recording to <home>/out/video. Fails when the game is not running, its window\n" +
        "is not found, the WebSocket server is off, the password is refused, or OBS refuses a step; a failure half-way\n" +
        "switches OBS back and quits it if the harness started it.\n" + VideoStartOptions;

    public static CommandSpec? Find(string name) => Commands.FirstOrDefault(c => c.Name == name);

    public static string Root(string version)
    {
        var text = new StringBuilder();
        text.Append($"ksa-agent {version}: build, deploy, launch and drive the game for automated tests.\n\n");
        text.Append("Usage: ksa-agent [global options] <command> [options]\n\nCommands:\n");
        foreach (CommandSpec command in Commands)
        {
            text.Append($"  {command.Name,-14} {command.Summary}\n");
        }

        text.Append("\nGlobal options:\n");
        text.Append("  --config <file>       ksa-agent.json to use (default: found by walking up from the current folder)\n");
        text.Append("  --instance <name>     the instance to work on (default: KSA_AGENT_INSTANCE, then \"instance\" in the file)\n");
        text.Append("  --json                print the result as one line of JSON (the default when stdout is not a terminal)\n");
        text.Append("  --quiet               no progress messages on stderr (errors still appear)\n");
        text.Append("  --help                this text, or a command's help after its name\n\n");
        text.Append("Every command prints one JSON document on stdout ({\"ok\": true, ...} or {\"ok\": false, \"error\": {\"code\", \"message\"}})\n");
        text.Append("and progress on stderr. Exit codes: 0 success, 1 failure, 2 wrong usage.\n");
        return text.ToString();
    }

    public static string For(CommandSpec command) => $"Usage: {command.Usage}\n\n{command.Summary}.\n\n{command.Details}";

    public static string ForGroup(string group)
    {
        var text = new StringBuilder($"Usage: ksa-agent {group} <command> ...\n\n");
        foreach (CommandSpec command in Commands.Where(c => c.Name.StartsWith(group + " ", StringComparison.Ordinal)))
        {
            text.Append($"  {command.Usage}\n      {command.Summary}\n");
        }

        return text.ToString();
    }
}
