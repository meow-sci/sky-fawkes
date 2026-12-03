using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using AgentBridge.Core;
using KsaAgent.Commands;
using KsaAgent.Configuration;
using KsaAgent.Deployment;
using KsaAgent.Imaging;
using KsaAgent.Protocol;

namespace KsaAgent.Checks;

/// <summary>
/// Stand-ins for the game-side commands the controller relies on (they live in the bridge's game layer, which the
/// checks do not compile), plus a few commands that only exist for the checks. They are bridge built-ins of the
/// checks assembly, not extensions, so the bridge core's count of extension commands stays as it is.
/// </summary>
internal static class StandInCommands
{
    /// <summary>Every <c>test.mark</c> call's parameters, in order.</summary>
    public static readonly List<string> Marks = [];

    /// <summary>Set by <c>game.quit</c>; the stand-in game exits when it sees it.</summary>
    public static volatile bool QuitRequested;

    /// <summary>When set, <c>game.quit</c> is acknowledged but ignored, like a game stuck in a modal window.</summary>
    public static volatile bool IgnoreQuit;

    [BridgeCommand("capture.screenshot", "Stand-in: writes a generated 320x180 RGB gradient PNG to 'path'.",
        Params = ["path:string! - output .png", "ui:boolean", "hud:boolean", "scale:integer", "warmFrames:integer"])]
    private static object Screenshot(CommandContext context)
    {
        string path = context.RequireStr("path");
        RgbaImage image = Gradient(320, 180);
        Png.Save(image, path);
        return new JsonObject { ["path"] = path, ["width"] = image.Width, ["height"] = image.Height, ["bytes"] = new FileInfo(path).Length };
    }

    [BridgeCommand("game.quit", "Stand-in: asks the stand-in game to exit.")]
    private static object Quit(CommandContext context)
    {
        if (!IgnoreQuit)
        {
            QuitRequested = true;
        }

        return new JsonObject { ["quitting"] = true };
    }

    [BridgeCommand("test.mark", "Records its parameters and returns them.", Params = ["any:any"])]
    private static object Mark(CommandContext context)
    {
        lock (Marks)
        {
            Marks.Add(context.Params.ToJsonString());
        }

        return new JsonObject { ["marked"] = context.Params.DeepClone(), ["altitude"] = 70500.5, ["name"] = "orbit" };
    }

    [BridgeCommand("test.fail", "Always fails with not_ready.")]
    private static object Fail(CommandContext context) => throw new BridgeException(BridgeProtocol.Errors.NotReady, "the stand-in is never ready");

    public static RgbaImage Gradient(int width, int height)
    {
        var image = new RgbaImage(width, height, false);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                image.Set(x, y, (byte)(x * 255 / Math.Max(1, width - 1)), (byte)(y * 255 / Math.Max(1, height - 1)), 128);
            }
        }

        return image;
    }
}

/// <summary>
/// A bridge server in this process, pumped by a thread that stands in for the game's frame loop, writing its
/// endpoint file where the controller looks for it.
/// </summary>
internal sealed class InProcessBridge : IDisposable
{
    private readonly Thread _pump;
    private volatile bool _running = true;

    public InProcessBridge(string stateFolder, bool loaded = true)
    {
        Registry = new CommandRegistry();
        Dispatcher = new Dispatcher();
        BridgeCommands.Registry = Registry;
        BridgeCommands.Dispatcher = Dispatcher;
        BridgeCommands.Pacer = new FramePacer();
        BridgeCommands.GameStatus = () => new JsonObject { ["phase"] = Loaded ? "running" : "loading", ["loaded"] = Loaded };
        Registry.AddBuiltIns(typeof(BridgeServer).Assembly);
        Loaded = loaded;
        Server = new BridgeServer(Registry, Dispatcher, stateFolder, "checks", "v0.0.0.0");
        Server.Start();
        _pump = new Thread(() =>
        {
            while (_running)
            {
                Dispatcher.Pump();

                Thread.Sleep(2);
            }
        }) { IsBackground = true };
        _pump.Start();
    }

    public CommandRegistry Registry { get; }

    public Dispatcher Dispatcher { get; }

    public BridgeServer Server { get; }

    public volatile bool Loaded;

    public void Dispose()
    {
        _running = false;
        Server.Dispose();
        _pump.Join();
    }
}

/// <summary>
/// A throw-away project: ksa-agent.json, a game folder with a KSA.dll, staged mods and an installed StarMap
/// placeholder, under a temporary folder whose name contains spaces.
/// </summary>
internal sealed class TestProject : IDisposable
{
    public const string DefaultConfig = """
        // A project for the checks.
        {
          "home": ".h",
          "game": { "path": "game folder", "version": "v1.2.3.4" },
          "starmap": { "version": "0.5.4", "sha256": "0000000000000000000000000000000000000000000000000000000000000000" },
          "instance": "test",
          "bridge": { "id": "agent-bridge", "stage": "stage/agent-bridge", "build": [] },
          "mods": [
            { "id": "mod-a", "stage": "stage/mod-a", "enabled": true },
            { "id": "mod-off", "stage": "stage/mod-off", "enabled": false },
          ],
          "content": [ { "from": "content/saves", "to": "saves" }, { "from": "content/none", "to": "nothing" } ],
          "vehicles": [ "designs", "missing designs" ],
          "settings": { "audio.masterVolume": 5 },
          "profile": "low",
          "profiles": {
            "low": {
              "description": "small",
              "settings": { "display.width": 960, "graphics.ambientOcclusion": false },
              "env": { "KSA_AGENT_FPS": "30" },
              "startup": [ { "call": "test.mark", "params": { "from": "profile" } } ],
            },
            "high": { "description": "big", "settings": { "display.width": 1280 }, "env": { "KSA_AGENT_FPS": "60" } },
          },
          "launch": {
            "readyTimeoutSeconds": 60,
            "startup": [ { "call": "test.mark", "params": { "from": "launch" } } ],
          },
        }
        """;

    private readonly Dictionary<string, string?> _environment = new(StringComparer.Ordinal);

    public TestProject(string config = DefaultConfig)
    {
        Root = Path.Combine(Path.GetTempPath(), "ksa agent checks " + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Root);
        GameDir = Path.Combine(Root, "game folder");
        Directory.CreateDirectory(GameDir);
        File.WriteAllText(Path.Combine(GameDir, "KSA.dll"), "not a real assembly");
        WriteFile("stage/agent-bridge/mod.toml", "name = \"agent-bridge\"\n\n[StarMap]\nEntryAssembly = \"AgentBridge\"\n");
        WriteFile("stage/agent-bridge/AgentBridge.dll", "bridge");
        WriteFile("stage/mod-a/mod.toml", "name = \"mod-a\"\n");
        WriteFile("stage/mod-a/mod-a.dll", "a");
        WriteFile("stage/mod-a/Assets/texture.bin", "texture");
        WriteFile(".h/starmap/0.5.4/StarMap.dll", "starmap");
        File.WriteAllText(Path.Combine(Root, AgentConfig.FileName), config);
    }

    public string Root { get; }

    public string GameDir { get; }

    /// <summary>Variables the project's commands see instead of the real environment (PATH and HOME still come through).</summary>
    public Dictionary<string, string?> Environment => _environment;

    /// <summary>The system the video commands see; null for the real one.</summary>
    public KsaAgent.Video.IVideoHost? VideoHost { get; set; }

    public string PathOf(string relative) => Path.Combine(Root, relative.Replace('/', Path.DirectorySeparatorChar));

    public void WriteFile(string relative, string text)
    {
        string path = PathOf(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    public string? Read(string name) =>
        _environment.TryGetValue(name, out string? value) ? value : name is "PATH" or "HOME" or "DOTNET_ROOT" ? System.Environment.GetEnvironmentVariable(name) : null;

    public AgentContext Context(Func<LaunchPlan, LaunchPlan>? planOverride = null, IDownloader? downloader = null, ProgressLog? log = null)
    {
        AgentConfig config = ConfigLoader.Load(null, Root, Read);
        return new AgentContext
        {
            Config = config,
            Layout = new AgentLayout(config),
            Log = log ?? ProgressLog.Silent,
            Environment = Read,
            WorkingDirectory = Root,
            Downloader = downloader ?? new NoNetwork(),
            GameFolders = [],
            PlanOverride = planOverride,
            VideoHost = VideoHost,
        };
    }

    public Agent Agent(Func<LaunchPlan, LaunchPlan>? planOverride = null) => new(Context(planOverride));

    public AgentLayout Layout => new(ConfigLoader.Load(null, Root, Read));

    public void Dispose()
    {
        for (int attempt = 0; attempt < 5 && Directory.Exists(Root); attempt++)
        {
            try
            {
                FolderSync.DeleteFolder(Root);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(200);
            }
        }
    }

    private sealed class NoNetwork : IDownloader
    {
        public string GetText(Uri uri) => throw new InvalidOperationException($"the checks do not use the network ({uri})");

        public void Download(Uri uri, string destination) => throw new InvalidOperationException($"the checks do not use the network ({uri})");
    }
}

/// <summary>Starts this checks program again in one of its stand-in modes.</summary>
internal static class SelfProcess
{
    /// <summary>The program and leading arguments that run this checks program.</summary>
    public static (string FileName, List<string> Arguments) Command(params string[] arguments)
    {
        string host = System.Environment.ProcessPath!;
        string dll = typeof(SelfProcess).Assembly.Location;
        // Run as "dotnet KsaAgent.Checks.dll" the host is the muxer, which needs the assembly; the app host does not.
        bool muxer = Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase);
        return (host, muxer ? [dll, .. arguments] : [.. arguments]);
    }

    /// <summary>A plan override that starts the stand-in game instead of StarMap, keeping the arguments and environment.</summary>
    public static Func<LaunchPlan, LaunchPlan> FakeGame(string mode = "normal") => plan =>
    {
        (string host, List<string> arguments) = Command(["--fake-game", .. plan.Arguments]);
        var environment = new Dictionary<string, string?>(plan.Environment) { [Checks.FakeGame.ModeEnv] = mode };
        return plan with { FileName = host, Arguments = arguments, Environment = environment };
    };

    public static Process Start(IReadOnlyList<string> arguments, bool redirect)
    {
        (string host, List<string> leading) = Command([.. arguments]);
        var info = new ProcessStartInfo(host)
        {
            UseShellExecute = false,
            RedirectStandardOutput = redirect,
            RedirectStandardError = redirect,
            RedirectStandardInput = redirect,
            CreateNoWindow = true,
        };
        foreach (string argument in leading)
        {
            info.ArgumentList.Add(argument);
        }

        return Process.Start(info)!;
    }
}

/// <summary>
/// The stand-in game started by the launcher checks: a bridge server in the instance folder, the log lines the
/// controller looks for, and an exit when <c>game.quit</c> arrives.
/// </summary>
internal static class FakeGame
{
    public const string ModeEnv = "KSA_AGENT_CHECKS_FAKE_MODE";

    public static int Run(string[] args)
    {
        string mode = System.Environment.GetEnvironmentVariable(ModeEnv) ?? "normal";
        string instance = System.Environment.GetEnvironmentVariable(BridgeProtocol.InstanceEnv) ?? throw new InvalidOperationException("no instance");
        int argument = Array.IndexOf(args, "-InstancePath");
        var seen = new JsonObject
        {
            ["args"] = new JsonArray([.. args.Select(a => (JsonNode?)JsonValue.Create(a))]),
            ["instancePath"] = argument >= 0 && argument + 1 < args.Length ? args[argument + 1] : null,
            ["instanceEnv"] = instance,
            ["fps"] = System.Environment.GetEnvironmentVariable("KSA_AGENT_FPS"),
            ["port"] = System.Environment.GetEnvironmentVariable(BridgeProtocol.PortEnv),
            ["cwd"] = System.Environment.CurrentDirectory,
            ["stdinAtEnd"] = Console.In.Peek() == -1,
        };
        File.WriteAllText(Path.Combine(instance, "fake-game.json"), seen.ToJsonString());
        Console.WriteLine("StarMap info: 'StarMap - Loaded mod: agent-bridge from manifest'");
        Console.WriteLine("\u001b[32mStarMap info: 'StarMap - Loaded mod: mod-a from manifest'\u001b[0m");
        string logs = Path.Combine(instance, "logs");
        Directory.CreateDirectory(logs);
        string log = Path.Combine(logs, $"KittenSpaceAgency.{DateTime.Now.ToString("yyMMdd-HHmmss", CultureInfo.InvariantCulture)}.{System.Environment.ProcessId}.log");
        File.AppendAllText(log, "found mod 'agent-bridge'\n");
        if (mode == "crash")
        {
            Console.Error.WriteLine("fatal: the stand-in crashes on purpose");
            Thread.Sleep(300);
            return 3;
        }

        if (mode == "bad-line")
        {
            File.AppendAllText(log, "error failed to load settings file\n");
        }

        StandInCommands.IgnoreQuit = mode == "ignore-quit";
        using var bridge = new InProcessBridge(Path.Combine(instance, BridgeProtocol.StateFolder), loaded: false);
        var clock = Stopwatch.StartNew();
        while (!StandInCommands.QuitRequested && clock.Elapsed < TimeSpan.FromMinutes(2))
        {
            if (!bridge.Loaded && clock.Elapsed > TimeSpan.FromSeconds(0.8))
            {
                bridge.Loaded = true;
                File.AppendAllText(log, "Application Initialization Complete\n");
            }

            Thread.Sleep(20);
        }

        // Give the reply to game.quit a moment to leave before the server closes.
        Thread.Sleep(100);
        return 0;
    }

    /// <summary>A program that prints a line, then sleeps: the stand-in for a long-running child.</summary>
    public static int Sleeper(string[] args)
    {
        double seconds = double.Parse(args[0], CultureInfo.InvariantCulture);
        Console.WriteLine($"sleeper {System.Environment.ProcessId} started");
        Console.Out.Flush();
        Thread.Sleep(TimeSpan.FromSeconds(seconds));
        return 0;
    }

    /// <summary>
    /// A short-lived parent: starts a sleeper through the launcher, writes its process id and start time to a
    /// file and exits. Its caller checks that it finishes while the sleeper lives on.
    /// </summary>
    public static int LaunchChild(string[] args)
    {
        string log = args[0];
        string record = args[1];
        (string host, List<string> arguments) = SelfProcess.Command("--sleeper", "30");
        var launched = KsaAgent.Processes.ProcessLauncher.Start(new KsaAgent.Processes.LaunchRequest(
            host, arguments, Path.GetDirectoryName(log)!, new Dictionary<string, string?> { ["KSA_AGENT_CHECKS_MARK"] = "1" }, log));
        File.WriteAllText(record, $"{launched.Pid} {launched.StartUtc.Ticks.ToString(CultureInfo.InvariantCulture)} {launched.Strategy}");
        Console.WriteLine("parent done");
        return 0;
    }
}
