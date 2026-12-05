using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using KsaAgent.Commands;
using KsaAgent.Common;
using KsaAgent.Imaging;
using KsaAgent.Mcp;

namespace KsaAgent.Cli;

/// <summary>
/// The command-line face of the command layer: parses arguments, calls one <see cref="Agent"/> method and prints
/// its JSON document. Standard output carries only that document (or, for <c>mcp</c>, protocol messages); progress
/// and diagnostics go to standard error.
/// </summary>
internal static class CliApp
{
    public const int ExitOk = 0;
    public const int ExitFailed = 1;
    public const int ExitUsage = 2;

    public static string Version { get; } = ReadVersion();

    public static int Run(string[] args)
    {
        Stream stdout = Console.OpenStandardOutput();
        TextWriter stderr = Console.Error;
        // Whatever else might write to Console.Out (a library, a stray debug line) lands on standard error, so
        // standard output stays exactly one JSON document or a clean protocol stream.
        Console.SetOut(stderr);
        return Run(args, stdout, stderr, Console.OpenStandardInput(), Directory.GetCurrentDirectory(), terminal: !Console.IsOutputRedirected);
    }

    /// <param name="contextFactory">Builds the command context; the checks pass their own. Null loads the configuration.</param>
    internal static int Run(
        IReadOnlyList<string> args,
        Stream stdout,
        TextWriter stderr,
        Stream stdin,
        string workingDirectory,
        bool terminal,
        Func<CliArgs, ProgressLog, AgentContext>? contextFactory = null)
    {
        CliArgs parsed;
        try
        {
            parsed = CliArgs.Parse(args);
        }
        catch (AgentException error)
        {
            stderr.WriteLine($"ksa-agent: {error.Message}");
            Write(stdout, error.ToJson(), indented: false);
            return ExitUsage;
        }

        if (parsed.Help || parsed.Spec is null)
        {
            string text = parsed.Spec is { } command ? HelpText.For(command)
                : parsed.Group is { } group ? HelpText.ForGroup(group)
                : HelpText.Root(Version);
            WriteText(stdout, text);
            return parsed.Help ? ExitOk : ExitUsage;
        }

        var log = new ProgressLog(stderr, parsed.Quiet);
        AgentContext CreateContext(ProgressLog progress) =>
            contextFactory?.Invoke(parsed, progress) ?? AgentContext.Load(parsed.Config, parsed.Instance, workingDirectory, progress);

        if (parsed.Spec.Name == "mcp")
        {
            var server = new McpServer(CreateContext, log);
            server.Run(new StreamReader(stdin, new UTF8Encoding(false)), stdout);
            return ExitOk;
        }

        bool indented = terminal && !parsed.Json;
        JsonObject result;
        try
        {
            var agent = new Agent(CreateContext(log));
            result = Execute(parsed, agent);
            if (parsed.Spec.Name == "commands" && parsed.Has("text") && (bool?)result["ok"] == true)
            {
                WriteText(stdout, CommandTable(result));
                return ExitOk;
            }
        }
        catch (Exception error)
        {
            AgentException failure = AgentException.From(error);
            log.Error(failure.Message);
            if (failure.Code == ErrorCodes.Unexpected)
            {
                stderr.WriteLine(error.ToString());
            }

            Write(stdout, failure.ToJson(), indented);
            return failure.Code == ErrorCodes.Usage ? ExitUsage : ExitFailed;
        }

        Write(stdout, result, indented);
        if ((bool?)result["ok"] == true)
        {
            return ExitOk;
        }

        log.Error((string?)result["error"]?["message"] ?? "failed");
        return ExitFailed;
    }

    /// <summary>One command line, one command-layer call.</summary>
    private static JsonObject Execute(CliArgs args, Agent agent)
    {
        List<string> words = args.Words;
        return args.Spec!.Name switch
        {
            "paths" => agent.Paths(),
            "doctor" => agent.Doctor(),
            "setup" => agent.Setup(args.Has("force"), args.Value("profile")),
            "build" => agent.Build(args.List("only")),
            "deploy" => agent.Deploy(args.Has("build"), args.Has("force"), args.Value("profile")),
            "launch" => agent.Launch(LaunchOptionsFrom(args)),
            "restart" => agent.Restart(LaunchOptionsFrom(args)),
            "stop" => agent.Stop(args.Number("timeout"), args.Has("kill")),
            "status" => agent.Status(),
            "call" => agent.Call(words[0], ParamParser.Parse(words.Skip(1), args.Value("params")), args.Int("timeout-ms")),
            "commands" => agent.Commands(words.FirstOrDefault()),
            "shot" => agent.Shot(new ShotOptions(args.Value("out"), args.Has("ui"), args.Has("hud"), args.Int("scale"), args.Int("max-width") ?? 1280, args.Int("warm-frames"))),
            "image stats" => agent.ImageStats(words[0]),
            "image diff" => agent.ImageDiff(words[0], words[1], args.Value("out"), args.Int("threshold") ?? 12),
            "image crop" => agent.ImageCrop(words[0], Required(args, "rect"), Required(args, "out")),
            "image scale" => agent.ImageScale(words[0], args.Int("max-width") ?? throw CliArgs.Usage("--max-width is required."), Required(args, "out")),
            "logs" => agent.Logs(new LogsOptions(args.Value("source") ?? "all", args.Int("tail") ?? 60, args.Value("grep"), args.Has("since-launch"))),
            "image sheet" => agent.ImageSheet(words, Required(args, "out"), args.Int("columns") ?? 0, args.Int("max-width") ?? ContactSheet.DefaultMaxWidth, args.List("labels")),
            "run" => args.Has("check") ? agent.CheckScenario(words[0]) : agent.RunScenario(words[0], args.Value("out"), args.Has("continue-on-error")),
            "video setup" => agent.VideoSetup(args.Has("enable-websocket")),
            "video start" => agent.VideoStart(VideoStartFrom(args)),
            "video stop" => agent.VideoStop(args.Has("keep-obs")),
            "video record" => agent.VideoRecord(args.Number("seconds") ?? throw CliArgs.Usage("--seconds is required."), VideoStartFrom(args), args.Has("keep-obs")),
            "video frames" => agent.VideoFrames(new VideoFramesOptions(
                words[0],
                args.Number("at") ?? throw CliArgs.Usage("--at is required."),
                Required(args, "out"),
                args.Int("count") ?? 8,
                args.Int("every") ?? 1,
                args.Value("rect"),
                args.Int("columns") ?? 0,
                args.Int("max-width") ?? ContactSheet.DefaultMaxWidth)),
            _ => throw CliArgs.Usage($"'{args.Spec.Name}' is not handled."),
        };
    }

    private static LaunchOptions LaunchOptionsFrom(CliArgs args) => new(
        Profile: args.Value("profile"),
        Load: args.Value("load"),
        Wait: args.Value("wait") ?? Agent.WaitReady,
        TimeoutSeconds: args.Number("timeout"),
        Build: args.Has("build"),
        Deploy: args.Has("deploy"),
        Startup: !args.Has("no-startup"),
        ExtraArgs: args.Rest);

    private static VideoStartOptions VideoStartFrom(CliArgs args) =>
        new(args.Int("fps") ?? Agent.DefaultVideoFps, args.Value("out"), args.Has("empty"), args.Value("size"));

    private static string Required(CliArgs args, string name) => args.Value(name) ?? throw CliArgs.Usage($"--{name} is required.");

    /// <summary>The bridge's command list as a table for people: name, thread, summary, then one line per parameter.</summary>
    internal static string CommandTable(JsonObject reply)
    {
        var text = new StringBuilder();
        JsonArray commands = reply["result"]?["commands"] as JsonArray ?? [];
        int width = Math.Max(8, commands.Select(c => ((string?)c?["name"])?.Length ?? 0).DefaultIfEmpty(0).Max());
        foreach (JsonNode? command in commands)
        {
            string name = (string?)command?["name"] ?? "?";
            string thread = (bool?)command?["mainThread"] == true ? "main" : "any ";
            text.Append($"{name.PadRight(width)}  {thread}  {(string?)command?["summary"]}\n");
            foreach (JsonNode? parameter in command?["params"] as JsonArray ?? [])
            {
                text.Append($"{new string(' ', width + 8)}{(string?)parameter}\n");
            }
        }

        text.Append($"{commands.Count} commands; \"main\" ones run on the game's main thread.\n");
        return text.ToString();
    }

    internal static void Write(Stream stdout, JsonObject document, bool indented) =>
        WriteText(stdout, (indented ? JsonText.ToIndented(document) : JsonText.ToCompact(document)) + "\n");

    private static void WriteText(Stream stdout, string text)
    {
        byte[] bytes = new UTF8Encoding(false).GetBytes(text);
        try
        {
            stdout.Write(bytes);
            stdout.Flush();
        }
        catch (IOException)
        {
            // The reader went away (a closed pipe); there is no one left to tell.
        }
    }

    private static string ReadVersion()
    {
        string version = typeof(CliApp).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";
        int plus = version.IndexOf('+');
        return plus < 0 ? version : version[..plus];
    }
}
