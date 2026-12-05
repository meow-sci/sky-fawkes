namespace SkyFawkes.Runtime;

/// <summary>
/// Marks a static method as a command for an automated test harness. The mod references no harness: a harness that
/// is present finds these by the attribute's name and calls them on the main thread, passing the call's parameters
/// as JSON text and taking JSON text back. Without a harness they are never called.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class AgentCommandAttribute(string name) : Attribute
{
    public string Name { get; } = name;

    public string Summary { get; init; } = string.Empty;

    /// <summary>One line per parameter: <c>name:type - meaning</c>.</summary>
    public string[] Params { get; init; } = [];
}

/// <summary>What a test run can ask this mod: what it is drawing and why, and its settings.</summary>
internal static class AgentCommands
{
    [AgentCommand(
        "skyfawkes.state",
        Summary = "What the re-entry effect is doing: whether the mod is running, the entry it computed for the controlled vehicle (air, shock, wall temperature, whether it drew, the wake column's size and slant, debris streak rate and sparks submitted), every vehicle that has effect state (with its spark emitters), the renderer and the mesh bakes.")]
    internal static string State() => Runtime().AgentState();

    [AgentCommand(
        "skyfawkes.settings",
        Summary = "Reads the mod's settings, after applying any that are given. Changes are saved like changes made in the settings window, except 'previewEnabled', which lasts for the session.",
        Params =
        [
            "enabled:bool - the whole effect",
            "intensity:number - shock layer and wake brightness, 0 to 3",
            "trailLength:number - wake length, 0 to 3",
            "hullGlow:number - hull incandescence, 0 to 2",
            "debris:number - debris streaks breaking off the hot hull, 0 to 2",
            "quality:string - Low, Medium or High",
            "castLight:bool - one point light per glowing vehicle",
            "debugTimings:bool - measure the frame hook (reported by skyfawkes.state)",
            "previewEnabled:bool - force an entry on the controlled vehicle wherever it is",
            "previewSpeedKms:number - preview air speed, 0.5 to 50 km/s",
            "previewDensity:number - preview air density, 1e-7 to 1 kg/m3",
            "previewFlow:string - Velocity, TailFirst, NoseFirst or BellyFirst",
            "reset:bool - restore every setting to its default first",
            "window:bool - show or hide the settings window (not a setting, so not saved; skyfawkes.state reports it)",
        ])]
    internal static string Settings(string parameters) => Runtime().AgentSettings(parameters);

    [AgentCommand(
        "skyfawkes.animate",
        Summary = "Advances the effect's animation by a number of seconds on the next frame, also while the simulation is paused. Paused, a picture after each step gives frames a known time apart with nothing else changing, which is how the speed of the motion is looked at.",
        Params = ["seconds:number - how far to advance, 0 to 60 (e.g. 0.0333 for one frame at 30 fps)"])]
    internal static string Animate(string parameters) => Runtime().AgentAnimate(parameters);

    private static ReentryRuntime Runtime() =>
        GameHooks.Runtime ?? throw new InvalidOperationException(
            "sky-fawkes is not running: its initialization failed or it has been unloaded. The game log has the reason: " +
            (RuntimeLog.LastError ?? "none recorded"));
}
