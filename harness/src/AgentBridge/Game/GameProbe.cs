using System.Text.Json.Nodes;
using AgentBridge.Core;
using KSA;

namespace AgentBridge.Game;

/// <summary>
/// The game half of <c>bridge.status</c>. The main thread publishes a fresh, immutable snapshot after every frame;
/// connection threads only ever read the latest one, so status never touches live game objects off-thread.
/// </summary>
internal static class GameProbe
{
    private static volatile JsonObject? _snapshot;
    private static volatile bool _modsLoaded;
    private static long _frames;
    private static string? _gameVersion;

    internal static void MarkModsLoaded() => _modsLoaded = true;

    /// <summary>Called from any thread. Before the first frame the snapshot says how far the boot has come.</summary>
    internal static JsonObject Status()
    {
        JsonObject? snapshot = _snapshot;
        if (snapshot is not null)
        {
            return (JsonObject)snapshot.DeepClone();
        }

        return new JsonObject
        {
            ["phase"] = _modsLoaded ? "loading" : "booting",
            ["loaded"] = false,
        };
    }

    /// <summary>Main thread, after each frame.</summary>
    internal static void Update(double playerTime, double dtPlayer)
    {
        _frames++;
        bool loaded = Program.IsLoaded;
        Vehicle? vehicle = loaded ? Program.ControlledVehicle : null;
        var snapshot = new JsonObject
        {
            ["phase"] = loaded ? "running" : "loading",
            ["loaded"] = loaded,
            ["gameVersion"] = GameVersion(),
            ["frames"] = _frames,
            ["playerTime"] = Math.Round(playerTime, 3),
            ["frameMs"] = Math.Round(dtPlayer * 1000.0, 2),
            ["system"] = loaded ? Universe.CurrentSystem?.Id : null,
            ["controlledVehicle"] = vehicle?.Id,
            ["simulationSpeed"] = loaded ? JsonUtil.Number(Universe.SimulationSpeed) : null,
        };
        _snapshot = snapshot;
    }

    /// <summary>The game's version text, or "unknown" until the game has set it (it is not there before <c>Main</c>).</summary>
    internal static string GameVersion()
    {
        if (_gameVersion is not null)
        {
            return _gameVersion;
        }

        try
        {
            // By path, so a change in how the game holds its version cannot stop the bridge from loading.
            if (Reflector.Evaluate("KSA.VersionInfo.Current.VersionString") is string version && version.Length > 0)
            {
                _gameVersion = version;
                return version;
            }
        }
        catch (Exception)
        {
            // Not available yet, or renamed.
        }

        return "unknown";
    }
}
