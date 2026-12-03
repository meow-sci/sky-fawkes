using System.Diagnostics;
using System.Text.Json.Nodes;
using KsaAgent.Bridge;
using KsaAgent.Common;
using KsaAgent.Configuration;
using KsaAgent.Logs;
using KsaAgent.Processes;
using KsaAgent.Protocol;
using KsaAgent.Scenarios;

namespace KsaAgent.Commands;

internal sealed partial class Agent
{
    public const string WaitReady = "ready";
    public const string WaitBridge = "bridge";
    public const string WaitNone = "none";

    /// <summary>How often a launch looks at the process, the logs and the bridge while it waits.</summary>
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Starts the game for this instance and waits until it reaches the requested state. Before starting, the
    /// selected profile's settings are always applied (mods and content only with <c>deploy</c> or <c>build</c>).
    /// After <c>ready</c>, the startup calls of the configuration and then of the profile run once, in order. A
    /// startup call that fails and is not optional makes the result <c>"ok": false</c> with code
    /// <c>startup_failed</c>; the game is left running either way.
    /// </summary>
    public JsonObject Launch(LaunchOptions options)
    {
        ProfileSpec? profile = SelectProfile(options.Profile);
        string wait = options.Wait;
        if (wait is not (WaitReady or WaitBridge or WaitNone))
        {
            throw new AgentException(ErrorCodes.Usage, $"--wait must be ready, bridge or none, not \"{wait}\".");
        }

        double timeoutSeconds = options.TimeoutSeconds ?? Config.ReadyTimeoutSeconds;
        if (timeoutSeconds <= 0 || double.IsNaN(timeoutSeconds))
        {
            throw new AgentException(ErrorCodes.Usage, "--timeout must be a positive number of seconds.");
        }

        var clock = Stopwatch.StartNew();
        JsonObject? deployed = null;
        JsonObject settings;
        RunRecord run;
        LaunchPlan plan;
        using (LockInstance())
        {
            RefuseSecondLaunch();
            if (options.Build || options.Deploy)
            {
                if (options.Build)
                {
                    BuildCore(null);
                }

                deployed = DeployCore(false, profile);
                deployed.Remove("ok");
            }

            string gameDir = RequireGame();
            string? starMapVersion = Layout.StarMapVersionToUse(Config);
            string? starMapDir = starMapVersion is null ? null : Layout.StarMapDir(starMapVersion);
            if (starMapDir is null || !File.Exists(Path.Combine(starMapDir, "StarMap.dll")))
            {
                throw new AgentException(ErrorCodes.StarMapMissing, $"StarMap {Config.StarMapVersion} is not installed under {Layout.StarMapRoot}. Run 'ksa-agent setup'.");
            }

            if (!Directory.Exists(Layout.InstanceDir))
            {
                throw new AgentException(ErrorCodes.InstanceMissing, $"The instance folder {Layout.InstanceDir} does not exist. Run 'ksa-agent setup'.");
            }

            if (!Directory.Exists(Path.Combine(Layout.ModsDir, Config.Bridge.Id)))
            {
                throw new AgentException(ErrorCodes.InstanceMissing,
                    $"The bridge mod is not installed in {Layout.ModsDir}. Run 'ksa-agent deploy' (or launch with --deploy).");
            }

            settings = ApplySettings(profile);
            WriteStarMapConfig(starMapDir, gameDir);
            DeleteStaleEndpoint();
            plan = Plan(gameDir, starMapDir, profile, options);
            long consoleOffset = LogFollower.LengthOf(Layout.ConsoleLog);
            Log.Info($"starting {plan.HostKind} host for instance '{Config.Instance}'" + (profile is null ? string.Empty : $" with profile '{profile.Name}'"));
            LaunchedProcess launched;
            try
            {
                launched = ProcessLauncher.Start(new LaunchRequest(plan.FileName, plan.Arguments, plan.WorkingDirectory, plan.Environment, Layout.StdoutLog));
            }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
            {
                throw new AgentException(ErrorCodes.LaunchFailed, $"Could not start {plan.FileName}: {error.Message}");
            }

            run = new RunRecord
            {
                Instance = Config.Instance,
                State = RunRecord.Running,
                LauncherPid = launched.Pid,
                LauncherStartUtc = launched.StartUtc,
                GamePid = launched.GameIsPid ? launched.Pid : null,
                GameStartUtc = launched.GameIsPid ? launched.StartUtc : null,
                StartedUtc = DateTime.UtcNow,
                CommandLine = launched.CommandLine,
                WorkingDirectory = plan.WorkingDirectory,
                StdoutLog = Layout.StdoutLog,
                HostKind = plan.HostKind,
                Strategy = launched.Strategy,
                Profile = profile?.Name ?? string.Empty,
                ConsoleOffset = consoleOffset,
            };
            run.Save(Layout.RunFile);
        }

        // The lock is released before waiting, so 'stop' and 'status' work while the game loads.
        var result = new JsonObject
        {
            ["ok"] = true,
            ["instance"] = Config.Instance,
            ["profile"] = profile?.Name,
            ["state"] = "started",
            ["wait"] = wait,
            ["pid"] = run.GamePid ?? run.LauncherPid,
            ["launcherPid"] = run.LauncherPid,
            ["gamePid"] = run.GamePid,
            ["seconds"] = 0,
            ["host"] = plan.HostKind,
            ["commandLine"] = JsonText.Strings(run.CommandLine),
            ["stdoutLog"] = run.StdoutLog,
        };
        if (deployed is not null)
        {
            result["deploy"] = deployed;
        }

        result["settings"] = settings;
        if (wait == WaitNone)
        {
            result["seconds"] = Math.Round(clock.Elapsed.TotalSeconds, 2);
            result["startup"] = new JsonObject { ["ran"] = false, ["note"] = "startup calls run only when the launch waits for ready", ["calls"] = new JsonArray() };
            return result;
        }

        (JsonObject status, List<string> loadedMods) = WaitFor(run, wait, TimeSpan.FromSeconds(timeoutSeconds), clock);
        result["state"] = wait == WaitReady ? "ready" : "bridge";
        result["pid"] = run.GamePid ?? run.LauncherPid;
        result["gamePid"] = run.GamePid;
        result["seconds"] = Math.Round(clock.Elapsed.TotalSeconds, 2);
        result["bridge"] = status;
        result["loadedMods"] = JsonText.Strings(loadedMods);
        result["startup"] = RunStartup(profile, wait, options.Startup, result);
        return result;
    }

    /// <summary>
    /// Ends the recorded run: asks the game to quit through the bridge, waits, and kills the recorded process tree
    /// if it is still there (or at once with <paramref name="kill"/>). Only the process named by the run record is
    /// touched, and only after its start time proves it is still that process. Stopping a stopped instance succeeds.
    /// </summary>
    public JsonObject Stop(double? timeoutSeconds, bool kill)
    {
        double timeout = timeoutSeconds ?? 30;
        if (timeout < 0 || double.IsNaN(timeout))
        {
            throw new AgentException(ErrorCodes.Usage, "--timeout must be zero or a positive number of seconds.");
        }

        var clock = Stopwatch.StartNew();
        using InstanceLock instanceLock = LockInstance();
        RunRecord? run = RunRecord.Load(Layout.RunFile);
        var result = new JsonObject { ["ok"] = true, ["instance"] = Config.Instance, ["wasRunning"] = false };
        if (run is null || run.State != RunRecord.Running)
        {
            result["note"] = run is null ? "nothing was ever launched for this instance" : "the instance is already stopped";
            return result;
        }

        DiscoverGamePid(run);
        if (Liveness(run) == ProcessState.Gone)
        {
            MarkStopped(run, "already-exited");
            result["note"] = "the game had already exited";
            result["how"] = "already-exited";
            result["run"] = run.ToJson();
            return result;
        }

        result["wasRunning"] = true;
        result["pid"] = run.GamePid ?? run.LauncherPid;
        var quit = new JsonObject { ["sent"] = false };
        if (!kill)
        {
            try
            {
                using BridgeClient client = BridgeClient.Open(Layout.EndpointFile);
                JsonObject reply = client.Call("game.quit", [], 10_000);
                quit["sent"] = true;
                quit["reply"] = reply;
                if ((bool?)reply["ok"] != true)
                {
                    quit["sent"] = false;
                }
            }
            catch (AgentException error) when (error.Code == ErrorCodes.BridgeDisconnected)
            {
                // The game closed the connection while quitting: that is the request working.
                quit["sent"] = true;
                quit["note"] = "the connection closed before the reply arrived";
            }
            catch (AgentException error)
            {
                quit["error"] = new JsonObject { ["code"] = error.Code, ["message"] = error.Message };
            }

            if ((bool?)quit["sent"] == true)
            {
                Log.Info($"asked the game to quit; waiting up to {timeout} s for it to exit");
                if (WaitForRunExit(run, TimeSpan.FromSeconds(timeout)))
                {
                    MarkStopped(run, "quit");
                    result["how"] = "quit";
                    result["quit"] = quit;
                    result["seconds"] = Math.Round(clock.Elapsed.TotalSeconds, 2);
                    result["run"] = run.ToJson();
                    return result;
                }

                Log.Warn("the game did not exit in time; killing it");
            }
        }

        result["quit"] = quit;
        foreach ((int pid, DateTime start) in Targets(run))
        {
            string? refused = ProcessProbe.KillTree(pid, start);
            if (refused is not null)
            {
                throw new AgentException(ErrorCodes.KillRefused, $"Did not kill process {pid}: {refused}", new JsonObject { ["run"] = run.ToJson() });
            }
        }

        if (!WaitForRunExit(run, TimeSpan.FromSeconds(10)))
        {
            throw new AgentException(ErrorCodes.Timeout, $"Process {run.GamePid ?? run.LauncherPid} was killed but has not exited after 10 s.");
        }

        DeleteStaleEndpoint();
        MarkStopped(run, "killed");
        result["how"] = "killed";
        result["seconds"] = Math.Round(clock.Elapsed.TotalSeconds, 2);
        result["run"] = run.ToJson();
        return result;
    }

    /// <summary>Stops the instance when it runs, then launches it; the result is the launch's, with the stop's under <c>stop</c>.</summary>
    public JsonObject Restart(LaunchOptions options, double? stopTimeoutSeconds = null)
    {
        SelectProfile(options.Profile);
        JsonObject stop = Stop(stopTimeoutSeconds, kill: false);
        stop.Remove("ok");
        JsonObject launch = Launch(options);
        launch["stop"] = stop;
        return launch;
    }

    /// <summary>The program, arguments, folder and environment for StarMap, before any override by the checks.</summary>
    private LaunchPlan Plan(string gameDir, string starMapDir, ProfileSpec? profile, LaunchOptions options)
    {
        HostInfo host = Host(gameDir, starMapDir);
        if (host.Problem is not null || host.Executable is null)
        {
            throw new AgentException(ErrorCodes.LaunchFailed, host.Problem ?? "No program to start StarMap with was found.");
        }

        List<string> arguments = [.. host.LeadingArgs, "-InstancePath", Layout.InstanceDir, .. Config.LaunchArgs];
        if (!string.IsNullOrWhiteSpace(options.Load))
        {
            arguments.AddRange(["-load", options.Load]);
        }

        arguments.AddRange(options.ExtraArgs ?? []);
        var environment = new Dictionary<string, string?>(StringComparer.Ordinal) { [BridgeProtocol.InstanceEnv] = Layout.InstanceDir };
        // A port or token left in the caller's environment (from a test, or another instance) must not leak into the
        // game: the bridge would listen where the caller expects another game.
        environment[BridgeProtocol.PortEnv] = null;
        environment[BridgeProtocol.TokenEnv] = null;
        foreach ((string name, string? value) in Config.LaunchEnv.Concat(profile?.Env ?? new Dictionary<string, string?>()))
        {
            environment[name] = value;
        }

        var plan = new LaunchPlan(host.Executable, arguments, starMapDir, environment, host.Kind);
        return context.PlanOverride?.Invoke(plan) ?? plan;
    }

    /// <summary>StarMap reads this from its working folder at every start; without it, it writes a template and exits.</summary>
    private static void WriteStarMapConfig(string starMapDir, string gameDir)
    {
        var config = new JsonObject
        {
            ["GameLocation"] = gameDir,
            ["RepositoryLocation"] = string.Empty,
            ["GameArguments"] = new JsonArray(),
        };
        WriteIfChanged(Path.Combine(starMapDir, "StarMapConfig.json"), JsonText.ToIndented(config) + "\n");
    }

    private void DeleteStaleEndpoint()
    {
        if (!File.Exists(Layout.EndpointFile))
        {
            return;
        }

        try
        {
            File.Delete(Layout.EndpointFile);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new AgentException(ErrorCodes.Io, $"Could not delete the old endpoint file {Layout.EndpointFile}: {error.Message}");
        }
    }

    /// <summary>Refuses when the recorded run lives, or when a game that this tool did not start answers on the instance's endpoint.</summary>
    private void RefuseSecondLaunch()
    {
        if (IsRunning(out RunRecord? run))
        {
            throw new AgentException(ErrorCodes.Running,
                $"Instance '{Config.Instance}' is already running (process {run!.GamePid ?? run.LauncherPid}, started {JsonText.Timestamp(run.StartedUtc)}). " +
                "Stop it with 'ksa-agent stop', or use 'ksa-agent restart'.");
        }

        try
        {
            using BridgeClient client = BridgeClient.Open(Layout.EndpointFile);
            JsonObject reply = client.Call("bridge.ping", null, 2_000);
            if ((bool?)reply["ok"] == true)
            {
                throw new AgentException(ErrorCodes.Running,
                    $"A game that ksa-agent did not start is using instance '{Config.Instance}' (process {client.Endpoint.Pid}). Close that game first.");
            }
        }
        catch (AgentException error) when (error.Code != ErrorCodes.Running)
        {
            // No live bridge: nothing else uses the instance.
        }
    }

    /// <summary>
    /// Waits until the bridge answers (and, for ready, until the game reports loaded with a running main thread in
    /// two polls in a row), failing early when the process dies or a log shows a line that always means failure.
    /// </summary>
    private (JsonObject Status, List<string> LoadedMods) WaitFor(RunRecord run, string wait, TimeSpan timeout, Stopwatch clock)
    {
        var followers = new List<LogFollower> { new(Layout.StdoutLog), new(Layout.ConsoleLog, run.ConsoleOffset) };
        LogFollower? gameLog = null;
        var lines = new List<string>();
        BridgeClient? client = null;
        bool answered = false;
        int readyPolls = 0;
        string phase = string.Empty;
        JsonObject? status = null;
        string? bridgeProblem = null;
        try
        {
            while (true)
            {
                // Looked up on every poll, and only a log written since this process started counts, so an earlier
                // run's log is never read as this one's; the log named after the game's process id wins when there is one.
                string? newest = LogFiles.NewestGameLog(Layout.GameLogsDir, run.LauncherStartUtc, run.GamePid);
                if (newest is not null && newest != gameLog?.Path)
                {
                    if (gameLog is not null)
                    {
                        followers.Remove(gameLog);
                    }

                    gameLog = new LogFollower(newest);
                    followers.Add(gameLog);
                }

                foreach (LogFollower follower in followers)
                {
                    List<string> fresh = follower.ReadNew();
                    lines.AddRange(fresh);
                    if (LogFiles.FindBadLine(fresh) is { } bad)
                    {
                        throw WaitFailure(run, ErrorCodes.BadLogLine,
                            $"The game logged \"{bad.Trim()}\" in {follower.Path}. The game is still running; 'ksa-agent stop' ends it.", clock, status);
                    }
                }

                if (Liveness(run) == ProcessState.Gone)
                {
                    throw WaitFailure(run, ErrorCodes.Crashed,
                        $"The game exited {clock.Elapsed.TotalSeconds:0.0} s after it was started, before it was {wait}.", clock, status);
                }

                if (File.Exists(Layout.EndpointFile))
                {
                    try
                    {
                        client ??= BridgeClient.Open(Layout.EndpointFile);
                        if (!answered)
                        {
                            JsonObject ping = client.Call("bridge.ping", null, 5_000);
                            answered = (bool?)ping["ok"] == true;
                            if (answered)
                            {
                                DiscoverGamePid(run);
                                Log.Info($"bridge answered after {clock.Elapsed.TotalSeconds:0.0} s");
                            }
                        }

                        if (answered)
                        {
                            JsonObject reply = client.Call("bridge.status", null, 5_000);
                            status = reply["result"]?.DeepClone() as JsonObject ?? status;
                            if (status is not null)
                            {
                                if (wait == WaitBridge)
                                {
                                    return (status, LogFiles.LoadedMods(lines));
                                }

                                string now = (string?)status["game"]?["phase"] ?? string.Empty;
                                if (now != phase)
                                {
                                    phase = now;
                                    Log.Info($"game phase: {phase}");
                                }

                                readyPolls = ClassifyBridge(status) == "ready" ? readyPolls + 1 : 0;
                                if (readyPolls >= 2)
                                {
                                    Log.Info($"ready after {clock.Elapsed.TotalSeconds:0.0} s");
                                    return (status, LogFiles.LoadedMods(lines));
                                }
                            }
                        }

                        bridgeProblem = null;
                    }
                    catch (AgentException error)
                    {
                        bridgeProblem = error.Message;
                        client?.Dispose();
                        client = null;
                    }
                }

                if (clock.Elapsed > timeout)
                {
                    string where = !answered ? "the bridge never answered" : $"the game is {(status is null ? "not reporting" : ClassifyBridge(status))}";
                    throw WaitFailure(run, ErrorCodes.Timeout,
                        $"The game was not {wait} after {timeout.TotalSeconds:0} s ({where}{(bridgeProblem is null ? string.Empty : ": " + bridgeProblem)}). " +
                        "It is still running: look at 'ksa-agent logs', or end it with 'ksa-agent stop'.", clock, status);
                }

                Thread.Sleep(PollInterval);
            }
        }
        finally
        {
            client?.Dispose();
        }
    }

    private AgentException WaitFailure(RunRecord run, string code, string message, Stopwatch clock, JsonObject? status) =>
        new(code, message, new JsonObject
        {
            ["pid"] = run.GamePid ?? run.LauncherPid,
            ["seconds"] = Math.Round(clock.Elapsed.TotalSeconds, 2),
            ["bridge"] = status?.DeepClone(),
            ["logTail"] = LogTails(run, 40),
        });

    /// <summary>Runs the startup calls after a ready launch; returns their report and fails the launch result when one fails.</summary>
    private JsonObject RunStartup(ProfileSpec? profile, string wait, bool enabled, JsonObject result)
    {
        List<CallStep> steps = [.. Config.LaunchStartup, .. profile?.Startup ?? []];
        var calls = new JsonArray();
        var report = new JsonObject { ["ran"] = false, ["calls"] = calls };
        if (steps.Count == 0)
        {
            return report;
        }

        if (wait != WaitReady)
        {
            report["note"] = $"{steps.Count} startup call(s) not run: they run only when the launch waits for ready";
            return report;
        }

        if (!enabled)
        {
            report["note"] = $"{steps.Count} startup call(s) skipped on request";
            return report;
        }

        report["ran"] = true;
        using BridgeClient client = OpenBridge();
        var host = new BridgeHost(this, client);
        for (int i = 0; i < steps.Count; i++)
        {
            CallStep step = steps[i];
            JsonObject entry = ScenarioRunner.RunCall(step, [], host);
            bool ok = (bool?)entry["ok"] == true;
            entry["optional"] = step.Optional;
            calls.Add(entry);
            if (ok)
            {
                continue;
            }

            Log.Warn($"startup call {i} ({step.Method}) failed{(step.Optional ? " (optional)" : string.Empty)}: {(string?)entry["message"]}");
            if (!step.Optional)
            {
                result["ok"] = false;
                result["error"] = new JsonObject
                {
                    ["code"] = ErrorCodes.StartupFailed,
                    ["message"] = $"Startup call {i} ({step.Method}) failed: {(string?)entry["message"]}. The game is ready and still running.",
                    ["reply"] = entry["reply"]?.DeepClone(),
                };
                break;
            }
        }

        return report;
    }

    /// <summary>The recorded processes to kill: the launcher, and the game when it is a different process.</summary>
    private static List<(int Pid, DateTime Start)> Targets(RunRecord run)
    {
        var targets = new List<(int, DateTime)> { (run.LauncherPid, run.LauncherStartUtc) };
        if (run.GamePid is int game && run.GameStartUtc is DateTime start && game != run.LauncherPid)
        {
            targets.Add((game, start));
        }

        return targets;
    }

    private static bool WaitForRunExit(RunRecord run, TimeSpan timeout)
    {
        var clock = Stopwatch.StartNew();
        while (Liveness(run) != ProcessState.Gone)
        {
            if (clock.Elapsed >= timeout)
            {
                return false;
            }

            Thread.Sleep(100);
        }

        return true;
    }

    private void MarkStopped(RunRecord run, string reason)
    {
        run.State = RunRecord.Stopped;
        run.StoppedUtc = DateTime.UtcNow;
        run.StopReason = reason;
        run.Save(Layout.RunFile);
    }
}
