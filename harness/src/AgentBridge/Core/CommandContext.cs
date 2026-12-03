using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using KsaAgent.Protocol;

namespace AgentBridge.Core;

/// <summary>One command invocation: its parameters, how long it has run, and where it puts its result.</summary>
internal sealed class CommandContext
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    public CommandContext(string method, JsonObject parameters)
    {
        Method = method;
        Params = parameters;
    }

    public string Method { get; }

    public JsonObject Params { get; }

    /// <summary>Result of a command that spans frames; ignored for commands that return their value directly.</summary>
    public object? Result { get; set; }

    /// <summary>Wall-clock seconds since the command was received.</summary>
    public double Elapsed => _clock.Elapsed.TotalSeconds;

    public bool Has(string name) => Params.TryGetPropertyValue(name, out JsonNode? node) && node is not null;

    public JsonNode? Node(string name) => Params.TryGetPropertyValue(name, out JsonNode? node) ? node : null;

    public string? Str(string name, string? fallback = null)
    {
        JsonNode? node = Node(name);
        if (node is null)
        {
            return fallback;
        }

        if (node is JsonValue value)
        {
            if (value.TryGetValue(out string? text))
            {
                return text;
            }

            // Numbers and booleans are accepted where text is expected: "name": 3 means "3".
            return value.ToJsonString().Trim('"');
        }

        throw Invalid(name, "a string");
    }

    public string RequireStr(string name)
    {
        string? value = Str(name);
        if (string.IsNullOrEmpty(value))
        {
            throw new BridgeException(BridgeProtocol.Errors.InvalidParams, $"'{name}' is required.");
        }

        return value;
    }

    public double Num(string name, double fallback)
    {
        JsonNode? node = Node(name);
        return node is null ? fallback : ToNumber(node, name);
    }

    public double? NumOrNull(string name)
    {
        JsonNode? node = Node(name);
        return node is null ? null : ToNumber(node, name);
    }

    public double RequireNum(string name)
    {
        JsonNode node = Node(name) ?? throw new BridgeException(BridgeProtocol.Errors.InvalidParams, $"'{name}' is required.");
        return ToNumber(node, name);
    }

    public int Int(string name, int fallback)
    {
        double value = Num(name, fallback);
        if (value is < int.MinValue or > int.MaxValue || Math.Abs(value - Math.Round(value)) > 1e-9)
        {
            throw Invalid(name, "a whole number");
        }

        return (int)Math.Round(value);
    }

    public bool Flag(string name, bool fallback)
    {
        JsonNode? node = Node(name);
        if (node is null)
        {
            return fallback;
        }

        if (node is JsonValue value)
        {
            if (value.TryGetValue(out bool flag))
            {
                return flag;
            }

            if (value.TryGetValue(out string? text) && bool.TryParse(text, out flag))
            {
                return flag;
            }

            if (value.TryGetValue(out double number))
            {
                return number != 0.0;
            }
        }

        throw Invalid(name, "true or false");
    }

    /// <summary>A vector given as <c>[x, y, z]</c> or <c>{"x":..,"y":..,"z":..}</c>.</summary>
    public (double X, double Y, double Z)? Vec3(string name)
    {
        JsonNode? node = Node(name);
        switch (node)
        {
            case null:
                return null;
            case JsonArray { Count: 3 } array:
                return (ToNumber(array[0], name), ToNumber(array[1], name), ToNumber(array[2], name));
            case JsonObject map when map.ContainsKey("x") && map.ContainsKey("y") && map.ContainsKey("z"):
                return (ToNumber(map["x"], name), ToNumber(map["y"], name), ToNumber(map["z"], name));
            default:
                throw Invalid(name, "three numbers, [x, y, z]");
        }
    }

    public static BridgeException Invalid(string name, string expected) =>
        new(BridgeProtocol.Errors.InvalidParams, $"'{name}' must be {expected}.");

    private static double ToNumber(JsonNode? node, string name)
    {
        if (node is JsonValue value)
        {
            if (value.TryGetValue(out double number))
            {
                return number;
            }

            if (value.TryGetValue(out string? text) &&
                double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out number))
            {
                return number;
            }
        }

        throw Invalid(name, "a number");
    }
}
