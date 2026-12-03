using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using AgentBridge.Core;
using Brutal.ImGuiApi;
using Brutal.ImGuiApi.Abstractions;
using HarmonyLib;
using KSA;

namespace AgentBridge.Game;

/// <summary>
/// The few patches the bridge puts into the game. Each one is installed on its own, so a game update that renames
/// one target costs that one feature and nothing else; <see cref="Status"/> says which are in place.
/// </summary>
internal static class GameHooks
{
    private const string HarmonyId = "agent-bridge";

    /// <summary>Set to 1 to let the game ask its server for a newer version at launch (see <see cref="SkipUpdateCheck"/>).</summary>
    private const string UpdateCheckEnv = "KSA_AGENT_ALLOW_UPDATE_CHECK";

    private static readonly Dictionary<string, string> Installed = new(StringComparer.Ordinal);
    private static Harmony? _harmony;

    /// <summary>True when commands run at the simulation point (see <see cref="AfterInputEvents"/>).</summary>
    internal static bool SimPoint { get; private set; }

    /// <summary>True when the in-game console's text is being captured.</summary>
    internal static bool Console { get; private set; }

    /// <summary>True when <see cref="Protection"/> can stop vehicles from being destroyed.</summary>
    internal static bool Protect { get; private set; }

    internal static void Install()
    {
        _harmony = new Harmony(HarmonyId);

        SimPoint = Try("simPoint", () => Patch(
            AccessTools.Method(typeof(InputEvents), nameof(InputEvents.ApplyInputEvents)),
            postfix: nameof(AfterInputEvents)));

        Console = Try("console", () =>
        {
            Patch(
                AccessTools.Method(typeof(ConsoleWindow), "AddPendingMessage", [typeof(ReadOnlySpan<byte>), typeof(ImColor8), typeof(int)]),
                prefix: nameof(ConsoleBytes));
            Patch(
                AccessTools.Method(typeof(ConsoleWindow), "AddPendingMessage", [typeof(ReadOnlySpan<char>), typeof(ImColor8), typeof(int)]),
                prefix: nameof(ConsoleChars));
        });

        Protect = Try("protect", () =>
        {
            Patch(AccessTools.Method(typeof(VehicleDestructionEvent), nameof(VehicleDestructionEvent.Apply)), prefix: nameof(BeforeDestruction));
            Patch(AccessTools.Method(typeof(PartFailureEvent), nameof(PartFailureEvent.Apply)), prefix: nameof(BeforePartFailure));
        });

        if (Environment.GetEnvironmentVariable(UpdateCheckEnv) == "1")
        {
            Installed["updateCheck"] = "left alone (" + UpdateCheckEnv + "=1)";
        }
        else
        {
            Try("updateCheck", () => Patch(
                AccessTools.Method(typeof(VersionInfo), nameof(VersionInfo.CheckOnLaunch)),
                prefix: nameof(SkipUpdateCheck)));
        }
    }

    internal static void Remove()
    {
        try
        {
            _harmony?.UnpatchAll(HarmonyId);
        }
        catch (Exception error)
        {
            BridgeLog.Error("removing the game patches", error);
        }

        SimPoint = false;
        Console = false;
        Protect = false;
    }

    internal static JsonObject Status()
    {
        var status = new JsonObject();
        foreach ((string name, string state) in Installed)
        {
            status[name] = state;
        }

        return status;
    }

    private static bool Try(string name, Action install)
    {
        try
        {
            install();
            Installed[name] = "installed";
            return true;
        }
        catch (Exception error)
        {
            Installed[name] = "failed: " + error.Message;
            BridgeLog.Warn($"game patch '{name}' could not be installed ({error.Message}); the features that need it are off");
            return false;
        }
    }

    private static void Patch(MethodBase? target, string? prefix = null, string? postfix = null)
    {
        if (target is null)
        {
            throw new MissingMethodException("the game method to patch was not found");
        }

        HarmonyMethod? Own(string? name) =>
            name is null ? null : new HarmonyMethod(AccessTools.Method(typeof(GameHooks), name));

        _harmony!.Patch(target, prefix: Own(prefix), postfix: Own(postfix));
    }

    /// <summary>
    /// Runs right after the game has applied its own queued input events, once per frame on the main thread. At this
    /// point last frame's solver jobs have finished and been applied and the next ones have not started, so it is
    /// the one place in a frame where simulation state can be read and changed without racing a worker. All
    /// main-thread commands run here.
    /// </summary>
    private static void AfterInputEvents() => Bridge.AtSimPoint();

    // The bodies below run inside the game's own calls, some on worker threads. None may let an exception out.
    private static void ConsoleBytes(ReadOnlySpan<byte> text)
    {
        try
        {
            ConsoleCapture.Append(Encoding.UTF8.GetString(text));
        }
        catch (Exception)
        {
            // A line the capture cannot take is only missing from console.tail.
        }
    }

    private static void ConsoleChars(ReadOnlySpan<char> text)
    {
        try
        {
            ConsoleCapture.Append(text.ToString());
        }
        catch (Exception)
        {
            // As above.
        }
    }

    private static bool BeforeDestruction(Vehicle vehicle, VehicleDestructionEvent __instance)
    {
        try
        {
            return Protection.Allow(vehicle, "destroyed: " + __instance.Cause);
        }
        catch (Exception)
        {
            return true;
        }
    }

    private static bool BeforePartFailure(Vehicle vehicle)
    {
        try
        {
            return Protection.Allow(vehicle, "part failure");
        }
        catch (Exception)
        {
            return true;
        }
    }

    /// <summary>
    /// The launch-time version check opens a popup that stops the simulation when a newer game version exists, and
    /// its button quits the game. An unattended run must not depend on what the game's server says that day.
    /// </summary>
    private static bool SkipUpdateCheck() => false;
}
