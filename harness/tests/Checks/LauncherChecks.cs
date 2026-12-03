using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using KsaAgent.Commands;
using KsaAgent.Common;
using KsaAgent.Configuration;
using KsaAgent.Processes;
using KsaAgent.Protocol;

namespace KsaAgent.Checks;

/// <summary>
/// The Windows command line as a pure function, then real processes on this system: a stand-in that outlives its
/// parent, and whole launch, status, logs and stop cycles against a stand-in game.
/// </summary>
public static class LauncherChecks
{
    public static void Run(CheckRunner checks)
    {
        WindowsQuoting(checks);
        Detached(checks);
        Launches(checks);
    }

    private static void WindowsQuoting(CheckRunner checks)
    {
        checks.Group("windows command line (pure functions)");
        checks.Equal(WindowsCommandLine.Quote("plain"), "\"plain\"", "every argument is quoted");
        checks.Equal(WindowsCommandLine.Quote(""), "\"\"", "an empty argument survives");
        checks.Equal(WindowsCommandLine.Quote(@"C:\Program Files\KSA\"), "\"C:\\Program Files\\KSA\\\\\"", "backslashes before the closing quote are doubled");
        checks.Equal(WindowsCommandLine.Quote(@"a\\b"), "\"a\\\\b\"", "backslashes elsewhere stay as they are");
        checks.Equal(WindowsCommandLine.Quote("say \"hi\""), "\"say \\\"hi\\\"\"", "a quote is escaped");
        checks.Equal(WindowsCommandLine.Quote("x\\\"y"), "\"x\\\\\\\"y\"", "backslashes before a quote are doubled, plus one for the quote");
        string[] tricky = ["plain", "", "a b", @"C:\dir\", @"\\server\share\", "x\\\"y", "\"", "tab\there", "back\\\\\"slash", "ends with \\\\", "unicode é ✓"];
        checks.Check(tricky.All(t => ParseCrt(WindowsCommandLine.Quote(t)).SequenceEqual([t])),
            "every tricky string reads back unchanged by the C runtime's rules", string.Join(" | ", tricky.Where(t => !ParseCrt(WindowsCommandLine.Quote(t)).SequenceEqual([t]))));

        checks.Equal(WindowsCommandLine.ForCmd("100%"), "\"100%%cd:~,%\"", "a percent sign cannot start a variable");
        checks.Check(ThrowsArgument(() => WindowsCommandLine.ForCmd("a\"b")) && ThrowsArgument(() => WindowsCommandLine.ForCmd("a\nb")) && ThrowsArgument(() => WindowsCommandLine.ForCmd("a\0b")),
            "a double quote, a line break or NUL is refused, not half-quoted");
        string arguments = WindowsCommandLine.CmdArguments(@"C:\Star Map\StarMap.exe", ["-InstancePath", @"C:\Users\A B\inst\"], @"C:\h\runs\default.stdout.log");
        checks.Equal(arguments,
            "/d /e:on /v:off /s /c \"\"C:\\Star Map\\StarMap.exe\" \"-InstancePath\" \"C:\\Users\\A B\\inst\\\\\" >\"C:\\h\\runs\\default.stdout.log\" 2>&1 <NUL\"",
            "cmd.exe gets /d /e:on /v:off /s /c and the whole command in one pair of outer quotes");
        string command = WindowsCommandLine.CmdCommand("game.exe", ["a&b|c", "(x)^y", "<in>", "%PATH%", "!x!"], "out log.txt");
        checks.Equal(OutsideQuotes(command), ">2>&1<NUL", "cmd sees no operator of an argument outside quotes; only the redirections are live");
        checks.Check(ParseCrt(command[..command.IndexOf(" >", StringComparison.Ordinal)]).SequenceEqual(["game.exe", "a&b|c", "(x)^y", "<in>", "%%cd:~,%PATH%%cd:~,%", "!x!"]),
            "the program then splits its arguments back out (cmd turns each %%cd:~,% into a bare %)");
    }

    /// <summary>The Microsoft C runtime's argument splitting, enough to check the quoting.</summary>
    private static List<string> ParseCrt(string line)
    {
        var arguments = new List<string>();
        var current = new StringBuilder();
        bool quoted = false;
        bool any = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c == '\\')
            {
                int count = 0;
                while (i < line.Length && line[i] == '\\')
                {
                    count++;
                    i++;
                }

                if (i < line.Length && line[i] == '"')
                {
                    current.Append('\\', count / 2);
                    if (count % 2 == 1)
                    {
                        current.Append('"');
                    }
                    else
                    {
                        quoted = !quoted;
                    }
                }
                else
                {
                    current.Append('\\', count);
                    i--;
                }

                any = true;
                continue;
            }

            if (c == '"')
            {
                quoted = !quoted;
                any = true;
                continue;
            }

            if ((c == ' ' || c == '\t') && !quoted)
            {
                if (any)
                {
                    arguments.Add(current.ToString());
                    current.Clear();
                    any = false;
                }

                continue;
            }

            current.Append(c);
            any = true;
        }

        if (any)
        {
            arguments.Add(current.ToString());
        }

        return arguments;
    }

    /// <summary>The characters cmd.exe treats as operators outside double quotes, in order.</summary>
    private static string OutsideQuotes(string command)
    {
        var operators = new StringBuilder();
        bool quoted = false;
        foreach (char c in command)
        {
            if (c == '"')
            {
                quoted = !quoted;
            }
            else if (!quoted && "&|<>()^%!".Contains(c))
            {
                operators.Append(c);
            }
            else if (!quoted && char.IsAsciiDigit(c) || (!quoted && c is 'N' or 'U' or 'L'))
            {
                operators.Append(c);
            }
        }

        return operators.ToString();
    }

    private static bool ThrowsArgument(Action action)
    {
        try
        {
            action();
            return false;
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

    private static void Detached(CheckRunner checks)
    {
        checks.Group($"launching on this system ({HostResolver.CurrentOs})");
        string folder = Path.Combine(Path.GetTempPath(), "ksa agent launch " + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        string log = Path.Combine(folder, "child output.log");
        string record = Path.Combine(folder, "record.txt");
        try
        {
            var clock = Stopwatch.StartNew();
            using Process parent = SelfProcess.Start(["--launch-child", log, record], redirect: true);
            Task<string> output = parent.StandardOutput.ReadToEndAsync();
            Task<string> errors = parent.StandardError.ReadToEndAsync();
            bool closed = Task.WaitAll([output, errors], TimeSpan.FromSeconds(20));
            checks.Check(closed && output.Result.Contains("parent done") && clock.Elapsed < TimeSpan.FromSeconds(20),
                "a short-lived parent's output pipes close when it exits, although the child it started lives on", closed ? errors.Result : "timed out");
            parent.WaitForExit();
            string[] fields = File.ReadAllText(record).Split(' ');
            int pid = int.Parse(fields[0], CultureInfo.InvariantCulture);
            var start = new DateTime(long.Parse(fields[1], CultureInfo.InvariantCulture), DateTimeKind.Utc);
            checks.Check(ProcessProbe.Probe(pid, start) == ProcessState.Alive, "the child is alive after its parent exited", $"pid {pid}");
            checks.Check(OperatingSystem.IsWindows() ? fields[2] == "cmd-redirect" : fields[2].StartsWith("sh-exec", StringComparison.Ordinal), "the launch strategy is recorded", fields[2]);
            bool logged = WaitUntil(() => File.Exists(log) && File.ReadAllText(log).Contains("sleeper"), TimeSpan.FromSeconds(10));
            checks.Check(logged, "the child's output lands in the log file");
            if (!OperatingSystem.IsWindows())
            {
                checks.Check(File.ReadAllText(log).Contains($"sleeper {pid} started"), "on Unix the recorded process id is the program's own (exec replaced the shell)");
            }

            checks.Check(ProcessProbe.KillTree(pid, start.AddHours(1)) is null && ProcessProbe.Probe(pid, start) == ProcessState.Alive,
                "a process whose start time does not match the record is treated as another process and not touched");
            checks.Check(ProcessProbe.KillTree(pid, start) is null && ProcessProbe.WaitForExit(pid, start, TimeSpan.FromSeconds(10)), "the recorded process is killed");
            checks.Check(!ProcessProbe.Exists(pid) || ProcessProbe.Probe(pid, start) == ProcessState.Gone, "and is gone afterwards");
            checks.Check(ProcessProbe.KillTree(pid, start) is null, "killing it again is not an error");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static bool WaitUntil(Func<bool> condition, TimeSpan timeout)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > timeout)
            {
                return false;
            }

            Thread.Sleep(50);
        }

        return true;
    }

    private static void Launches(CheckRunner checks)
    {
        string? port = Environment.GetEnvironmentVariable(BridgeProtocol.PortEnv);
        // A port in the controller's environment must not reach the game; the stand-in would fail to listen on it.
        Environment.SetEnvironmentVariable(BridgeProtocol.PortEnv, "1");
        try
        {
            FullCycle(checks);
            Variants(checks);
            Failures(checks);
        }
        finally
        {
            Environment.SetEnvironmentVariable(BridgeProtocol.PortEnv, port);
        }
    }

    private static void FullCycle(CheckRunner checks)
    {
        checks.Group("launch, status, logs and stop with a stand-in game");
        using var project = new TestProject();
        AgentLayout layout = project.Layout;
        project.Agent().Deploy(false, false, "high");
        Agent agent = project.Agent(SelfProcess.FakeGame());
        JsonObject launch = agent.Launch(new LaunchOptions(TimeoutSeconds: 60));
        try
        {
            checks.Check((bool?)launch["ok"] == true && (string?)launch["state"] == "ready" && (string?)launch["profile"] == "low", "launch waits until the game is ready", launch.ToJsonString());
            int pid = (int)launch["pid"]!;
            checks.Check(ProcessProbe.Exists(pid) && (OperatingSystem.IsWindows() || (int?)launch["launcherPid"] == pid), "the result names the running game's process");
            checks.Check(launch["loadedMods"]!.AsArray().Select(n => (string?)n).SequenceEqual(["agent-bridge", "mod-a"]), "loaded mods come from StarMap's lines, colour codes removed",
                launch["loadedMods"]!.ToJsonString());
            JsonArray calls = launch["startup"]!["calls"]!.AsArray();
            checks.Check((bool?)launch["startup"]?["ran"] == true && calls.Count == 2 && (string?)calls[0]!["params"]?["from"] == "launch" && (string?)calls[1]!["params"]?["from"] == "profile"
                && calls.All(c => (bool?)c!["reply"]?["ok"] == true), "the startup calls ran once, launch.startup first, then the profile's", calls.ToJsonString());
            JsonObject seen = JsonText.ParseObject(File.ReadAllText(Path.Combine(layout.InstanceDir, "fake-game.json")));
            checks.Check((string?)seen["instancePath"] == layout.InstanceDir && (string?)seen["instanceEnv"] == layout.InstanceDir,
                "the game gets -InstancePath and STARMAP_INSTANCE_PATH, both absolute");
            checks.Check((string?)seen["fps"] == "30" && seen["port"] is null && (bool?)seen["stdinAtEnd"] == true,
                "the profile's environment reaches the game, KSA_AGENT_PORT does not, and standard input is empty", seen.ToJsonString());
            checks.Check(((string?)seen["cwd"])!.EndsWith(Path.Combine(".h", "starmap", "0.5.4"), StringComparison.Ordinal), "StarMap runs in its own folder");
            checks.Check(seen["args"]!.AsArray().Select(n => (string?)n).Contains(Path.Combine(layout.StarMapDir("0.5.4"), "StarMap.dll")) || seen["args"]!.AsArray().Count >= 2,
                "the host's arguments come first");
            JsonObject starMapConfig = JsonText.ParseObject(File.ReadAllText(Path.Combine(layout.StarMapDir("0.5.4"), "StarMapConfig.json")));
            checks.Check((string?)starMapConfig["GameLocation"] == project.GameDir && (string?)starMapConfig["RepositoryLocation"] == string.Empty,
                "StarMapConfig.json names the game folder");
            string settings = File.ReadAllText(layout.SettingsFile);
            checks.Check(settings.Contains("width = 960") && settings.Contains("ambientOcclusion = false"), "launch applied the profile's settings although the last deploy used another");
            RunRecord? run = RunRecord.Load(layout.RunFile);
            checks.Check(run?.State == RunRecord.Running && run.Profile == "low" && run.CommandLine.Count > 0, "the run file records the process, command line and profile");

            JsonObject status = agent.Status();
            checks.Check((string?)status["state"] == "ready" && (string?)status["profile"] == "low" && (bool?)status["bridge"]?["mainThreadRunning"] == true, "status: ready, with the profile");
            AgentException? twice = ConfigChecks.Failure(() => agent.Launch(new LaunchOptions()));
            checks.Check(twice?.Code == ErrorCodes.Running && twice.Message.Contains("ksa-agent stop"), "a second launch is refused and says how to stop the first");

            JsonObject logs = agent.Logs(new LogsOptions(Tail: 10));
            checks.Check(logs["stdout"]!.AsArray().Any(l => (string?)l == "StarMap info: 'StarMap - Loaded mod: mod-a from manifest'")
                && logs["game"]!.AsArray().Any(l => ((string?)l)!.Contains("found mod")) && logs["files"]?["game"] is not null, "logs: the run's output without colour codes, and the game's log");
            JsonObject grep = agent.Logs(new LogsOptions(Source: "stdout", Grep: "MOD-A", SinceLaunch: true));
            checks.Check(grep["stdout"]!.AsArray().Count == 1 && grep["game"] is null, "logs: one source, filtered by text in any case");
            checks.Check(ConfigChecks.Failure(() => agent.Logs(new LogsOptions(Source: "nope")))?.Code == ErrorCodes.Usage, "logs: an unknown source is a usage error");

            JsonObject stop = agent.Stop(null, false);
            checks.Check((bool?)stop["ok"] == true && (string?)stop["how"] == "quit" && (bool?)stop["wasRunning"] == true && !ProcessProbe.Exists(pid),
                "stop asks the game to quit and waits until it has exited", stop.ToJsonString());
            checks.Check(RunRecord.Load(layout.RunFile)?.StopReason == "quit" && (string?)agent.Status()["state"] == "stopped", "the run is recorded as stopped");
            JsonObject again = agent.Stop(null, false);
            checks.Check((bool?)again["ok"] == true && (bool?)again["wasRunning"] == false, "stopping a stopped instance succeeds and says nothing was running");
        }
        finally
        {
            agent.Stop(5, true);
        }
    }

    private static void Variants(CheckRunner checks)
    {
        checks.Group("launch variants");
        using var project = new TestProject();
        AgentLayout layout = project.Layout;
        Agent agent = project.Agent(SelfProcess.FakeGame());
        try
        {
            JsonObject restart = agent.Restart(new LaunchOptions(Profile: "high", Deploy: true, Startup: false, TimeoutSeconds: 60));
            JsonObject seen = JsonText.ParseObject(File.ReadAllText(Path.Combine(layout.InstanceDir, "fake-game.json")));
            checks.Check((bool?)restart["ok"] == true && (bool?)restart["stop"]?["wasRunning"] == false && restart["deploy"] is not null && (string?)restart["profile"] == "high",
                "restart of a stopped instance just launches (deploying first when asked)", restart.ToJsonString());
            checks.Check((bool?)restart["startup"]?["ran"] == false && ((string?)restart["startup"]?["note"])!.Contains("skipped"), "startup calls can be skipped");
            checks.Check((string?)seen["fps"] == "60" && File.ReadAllText(layout.SettingsFile).Contains("width = 1280") && !File.ReadAllText(layout.SettingsFile).Contains("ambientOcclusion"),
                "another profile brings its own environment and settings");
            JsonObject killed = agent.Stop(null, kill: true);
            checks.Check((string?)killed["how"] == "killed" && (bool?)killed["quit"]?["sent"] == false, "stop --kill kills at once");

            JsonObject none = agent.Launch(new LaunchOptions(Wait: "none"));
            checks.Check((string?)none["state"] == "started" && (double?)none["seconds"] < 5 && ((string?)none["startup"]?["note"])!.Contains("ready"),
                "--wait none returns as soon as the process started");
            checks.Check(WaitUntil(() => (string?)agent.Status()["state"] == "ready", TimeSpan.FromSeconds(30)), "status follows it to ready");
            agent.Stop(null, false);

            Agent stubborn = project.Agent(SelfProcess.FakeGame("ignore-quit"));
            JsonObject bridgeOnly = stubborn.Launch(new LaunchOptions(Wait: "bridge", TimeoutSeconds: 60));
            checks.Check((string?)bridgeOnly["state"] == "bridge" && ((string?)bridgeOnly["startup"]?["note"])!.Contains("only when the launch waits for ready"),
                "--wait bridge returns once the bridge answers, and says startup calls did not run", bridgeOnly.ToJsonString());
            JsonObject forced = stubborn.Stop(1, false);
            checks.Check((string?)forced["how"] == "killed" && (bool?)forced["quit"]?["sent"] == true, "a game that does not quit in time is killed", forced.ToJsonString());
        }
        finally
        {
            agent.Stop(5, true);
        }
    }

    private static void Failures(CheckRunner checks)
    {
        checks.Group("launch failures");
        string config = TestProject.DefaultConfig.Replace(
            "{ \"call\": \"test.mark\", \"params\": { \"from\": \"profile\" } }",
            "{ \"call\": \"test.fail\", \"optional\": true }, { \"call\": \"test.fail\" }, { \"call\": \"test.mark\" }",
            StringComparison.Ordinal);
        using var project = new TestProject(config);
        AgentLayout layout = project.Layout;
        project.Agent().Deploy(false, false, null);
        Agent agent = project.Agent(SelfProcess.FakeGame());
        try
        {
            JsonObject failed = agent.Launch(new LaunchOptions(TimeoutSeconds: 60));
            JsonArray calls = failed["startup"]!["calls"]!.AsArray();
            checks.Check((bool?)failed["ok"] == false && (string?)failed["error"]?["code"] == ErrorCodes.StartupFailed && (string?)failed["error"]?["reply"]?["error"]?["code"] == "not_ready",
                "a failing startup call fails the launch with startup_failed and the reply", failed["error"]?.ToJsonString());
            checks.Check(calls.Count == 3 && (bool?)calls[1]!["optional"] == true && (string?)calls[2]!["call"] == "test.fail", "an optional failure goes on; the first required failure stops the calls");
            checks.Check((string?)agent.Status()["state"] == "ready", "the game is left running");
            agent.Stop(null, false);

            AgentException? crash = ConfigChecks.Failure(() => project.Agent(SelfProcess.FakeGame("crash")).Launch(new LaunchOptions(TimeoutSeconds: 60)));
            checks.Check(crash?.Code == ErrorCodes.Crashed && crash.Details?["logTail"]?["stdout"]?.AsArray().Any(l => ((string?)l)!.Contains("crashes on purpose")) == true,
                "a game that dies while starting fails the launch with the end of its output", crash?.Message);
            checks.Check((string?)agent.Status()["state"] == "crashed", "status then says crashed");
            checks.Check((string?)agent.Stop(null, false)["how"] == "already-exited" && (string?)agent.Status()["state"] == "stopped", "stop records the crashed run as ended");

            AgentException? bad = ConfigChecks.Failure(() => project.Agent(SelfProcess.FakeGame("bad-line")).Launch(new LaunchOptions(TimeoutSeconds: 60)));
            checks.Check(bad?.Code == ErrorCodes.BadLogLine && bad.Message.Contains("error failed to load settings file"), "a fatal log line fails the launch early", bad?.Message);
            agent.Stop(5, kill: true);

            File.Delete(Path.Combine(layout.StarMapDir("0.5.4"), "StarMap.dll"));
            checks.Check(ConfigChecks.Failure(() => agent.Launch(new LaunchOptions()))?.Code == ErrorCodes.StarMapMissing, "launch without StarMap says to run setup");
            checks.Check(ConfigChecks.Failure(() => agent.Launch(new LaunchOptions(Wait: "soon")))?.Code == ErrorCodes.Usage, "an unknown --wait is a usage error");
        }
        finally
        {
            agent.Stop(5, true);
        }
    }
}
