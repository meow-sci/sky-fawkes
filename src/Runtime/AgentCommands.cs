namespace FallingStar.Runtime;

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
        "fallingstar.state",
        Summary = "What the re-entry effect is doing: whether the mod is running, the entry it computed for the controlled vehicle (air, shock, wall temperature, whether it drew), every vehicle that has effect state, the renderer and the mesh bakes.")]
    internal static string State() => Runtime().AgentState();

    [AgentCommand(
        "fallingstar.settings",
        Summary = "Reads the mod's settings, after applying any that are given. Changes are saved like changes made in the settings window, except 'previewEnabled', which lasts for the session.",
        Params =
        [
            "enabled:bool - the whole effect",
            "intensity:number - shock layer and wake brightness, 0 to 3",
            "trailLength:number - wake length, 0 to 3",
            "hullGlow:number - hull incandescence, 0 to 2",
            "quality:string - Low, Medium or High",
            "castLight:bool - one point light per glowing vehicle",
            "debugTimings:bool - measure the frame hook (reported by fallingstar.state)",
            "previewEnabled:bool - force an entry on the controlled vehicle wherever it is",
            "previewSpeedKms:number - preview air speed, 0.5 to 50 km/s",
            "previewDensity:number - preview air density, 1e-7 to 1 kg/m3",
            "previewFlow:string - Velocity, TailFirst, NoseFirst or BellyFirst",
            "reset:bool - restore every setting to its default first",
        ])]
    internal static string Settings(string parameters) => Runtime().AgentSettings(parameters);

    private static ReentryRuntime Runtime() =>
        GameHooks.Runtime ?? throw new InvalidOperationException(
            "falling-star is not running: its initialization failed or it has been unloaded. The game log has the reason: " +
            (RuntimeLog.LastError ?? "none recorded"));
}
