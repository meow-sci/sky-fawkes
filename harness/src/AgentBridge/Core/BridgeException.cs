namespace AgentBridge.Core;

/// <summary>A failure a command reports to its caller: a protocol error code plus a message for a person.</summary>
internal sealed class BridgeException : Exception
{
    public BridgeException(string code, string message)
        : base(message)
    {
        Code = code;
    }

    public string Code { get; }
}
