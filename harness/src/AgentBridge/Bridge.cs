using AgentBridge.Core;
using AgentBridge.Game;
using KsaAgent.Protocol;

namespace AgentBridge;

/// <summary>Owns the bridge's parts and ties them to the game's lifecycle. Nothing here may throw into the game.</summary>
internal static class Bridge
{
    private static readonly CommandRegistry Registry = new();
    private static readonly Dispatcher Dispatcher = new();
    private static readonly FramePacer Pacer = new();
    private static BridgeServer? _server;
    private static bool _started;
    private static bool _pumpedThisFrame;

    /// <summary>
    /// True while commands are running at the simulation point: last frame's solver jobs have been applied and the
    /// next ones have not started, so simulation state may be changed directly.
    /// </summary>
    internal static bool AtSimPointNow { get; private set; }

    /// <summary>The instance (user-data) folder this game runs with.</summary>
    internal static string InstanceFolder { get; private set; } = string.Empty;

    /// <summary>Where the bridge keeps its endpoint file, log and captures.</summary>
    internal static string StateFolder => Path.Combine(InstanceFolder, BridgeProtocol.StateFolder);

    internal static void Start()
    {
        if (_started)
        {
            return;
        }

        _started = true;
        try
        {
            InstanceFolder = FindInstanceFolder();
            BridgeLog.OpenFile(Path.Combine(StateFolder, "bridge.log"));
            BridgeCommands.Registry = Registry;
            BridgeCommands.Dispatcher = Dispatcher;
            BridgeCommands.GameStatus = GameProbe.Status;
            BridgeCommands.Rescan = ScanExtensions;
            BridgeCommands.Pacer = Pacer;
            Pacer.ReadEnvironment(Environment.GetEnvironmentVariable);
            Pacer.HasWork = () => Dispatcher.Busy;
            Dispatcher.Submitted += Pacer.NoteActivity;
            Registry.AddBuiltIns(typeof(Bridge).Assembly);
            _server = new BridgeServer(Registry, Dispatcher, StateFolder, BridgeCommands.BridgeVersion, GameProbe.GameVersion());
            _server.Start();
            GameHooks.Install();
            BridgeLog.Info($"bridge {BridgeCommands.BridgeVersion} started with {Registry.Count} commands; instance folder {InstanceFolder}");
            BridgeLog.Info($"game patches: {GameHooks.Status().ToJsonString()}; frame caps: {Pacer.ActiveFps:0.#} fps running, {Pacer.IdleFps:0.#} fps idle (0 = none)");
        }
        catch (Exception error)
        {
            BridgeLog.Error("The bridge could not start; the game runs without it", error);
        }
    }

    internal static void AllModsLoaded()
    {
        try
        {
            GameProbe.MarkModsLoaded();
            int added = ScanExtensions();
            BridgeLog.Info($"all mods loaded; {added} command(s) contributed by other mods");
        }
        catch (Exception error)
        {
            BridgeLog.Error("all-mods-loaded handling", error);
        }
    }

    /// <summary>
    /// Called from the game's frame preparation, right after it has applied its own queued input events. This is
    /// where commands run: see <see cref="GameHooks"/>.
    /// </summary>
    internal static void AtSimPoint()
    {
        _pumpedThisFrame = true;
        AtSimPointNow = true;
        try
        {
            Placement.ApplyHeld();
        }
        catch (Exception error)
        {
            BridgeLog.ErrorOnce("held placements", error);
        }

        try
        {
            Dispatcher.Pump();
        }
        catch (Exception error)
        {
            BridgeLog.ErrorOnce("command pump", error);
        }
        finally
        {
            AtSimPointNow = false;
        }
    }

    internal static void AfterFrame(double playerTime, double dtPlayer)
    {
        try
        {
            GameProbe.Update(playerTime, dtPlayer);
        }
        catch (Exception error)
        {
            BridgeLog.ErrorOnce("status snapshot", error);
        }

        // Without the simulation-point patch (a game update moved its target) commands still run, here, and the
        // ones that change simulation state directly refuse.
        if (!_pumpedThisFrame)
        {
            try
            {
                Dispatcher.Pump();
            }
            catch (Exception error)
            {
                BridgeLog.ErrorOnce("command pump", error);
            }
        }

        _pumpedThisFrame = false;
        try
        {
            Pacer.EndFrame(Dispatcher.Busy);
        }
        catch (Exception error)
        {
            BridgeLog.ErrorOnce("frame pacing", error);
        }
    }

    internal static void Stop()
    {
        try
        {
            Dispatcher.Close();
            GameHooks.Remove();
            _server?.Dispose();
            BridgeLog.Info("bridge stopped");
            BridgeLog.Close();
        }
        catch (Exception error)
        {
            BridgeLog.Error("stopping the bridge", error);
        }
    }

    private static int ScanExtensions() => Registry.AddExtensions(AppDomain.CurrentDomain.GetAssemblies(), typeof(Bridge).Assembly);

    private static string FindInstanceFolder()
    {
        // StarMap's own two ways of naming the instance come first: they are right before any game code has run.
        string[] arguments = Environment.GetCommandLineArgs();
        for (int i = 0; i + 1 < arguments.Length; i++)
        {
            if (string.Equals(arguments[i], "-InstancePath", StringComparison.OrdinalIgnoreCase))
            {
                return Path.GetFullPath(arguments[i + 1]);
            }
        }

        string? fromEnvironment = Environment.GetEnvironmentVariable(BridgeProtocol.InstanceEnv);
        if (!string.IsNullOrWhiteSpace(fromEnvironment))
        {
            return Path.GetFullPath(fromEnvironment);
        }

        return KSA.Constants.DocumentsFolderPath;
    }
}
