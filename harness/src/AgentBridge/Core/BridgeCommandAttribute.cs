namespace AgentBridge.Core;

/// <summary>
/// Marks a static method of the bridge as a command. The method takes one <see cref="CommandContext"/> and returns
/// either a value (the command finishes in the frame it starts in) or an <c>IEnumerator&lt;object?&gt;</c> (the command
/// spans frames: each <c>yield return null</c> waits for the next frame, and the result is whatever it stored in
/// <see cref="CommandContext.Result"/>).
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class BridgeCommandAttribute : Attribute
{
    public BridgeCommandAttribute(string name, string summary)
    {
        Name = name;
        Summary = summary;
    }

    /// <summary>Dotted name, group first: <c>vehicle.list</c>.</summary>
    public string Name { get; }

    public string Summary { get; }

    /// <summary>
    /// One entry per parameter: <c>name:type</c> (append <c>!</c> to the type when required) then <c> - </c> and a
    /// description. Types are JSON types (<c>string</c>, <c>number</c>, <c>integer</c>, <c>boolean</c>,
    /// <c>array</c>, <c>object</c>, <c>any</c>).
    /// </summary>
    public string[] Params { get; set; } = [];

    /// <summary>
    /// False for the few commands that only read thread-safe state: they answer from the connection's own thread, so
    /// they work while the game's main thread is busy loading or stuck.
    /// </summary>
    public bool MainThread { get; set; } = true;
}
