using System.Collections;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace AgentBridge.Core;

/// <summary>Turns whatever a command returns into JSON, without ever throwing at the caller.</summary>
internal static class JsonUtil
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        IncludeFields = true,
        MaxDepth = 24,
        ReferenceHandler = ReferenceHandler.IgnoreCycles,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        Converters = { new JsonStringEnumConverter() },
    };

    public static readonly JsonSerializerOptions Compact = new(Options) { WriteIndented = false };

    public static JsonNode? ToNode(object? value)
    {
        switch (value)
        {
            case null:
                return null;
            case JsonNode node:
                return node.Parent is null ? node : node.DeepClone();
            case JsonElement element:
                return JsonNode.Parse(element.GetRawText());
            case string text:
                return JsonValue.Create(text);
            case bool flag:
                return JsonValue.Create(flag);
            case float single:
                return Number(single);
            case double number:
                return Number(number);
            case Enum:
                return JsonValue.Create(value.ToString());
        }

        try
        {
            return JsonSerializer.SerializeToNode(value, value.GetType(), Options);
        }
        catch (Exception error) when (error is NotSupportedException or JsonException or InvalidOperationException)
        {
            if (value is IEnumerable sequence and not IDictionary)
            {
                var array = new JsonArray();
                foreach (object? item in sequence)
                {
                    array.Add(ToNode(item));
                }

                return array;
            }

            return JsonValue.Create(value.ToString());
        }
    }

    /// <summary>A finite number as a JSON number; NaN and infinities as their names, which JSON cannot hold as numbers.</summary>
    public static JsonNode Number(double value) =>
        double.IsFinite(value)
            ? JsonValue.Create(value)
            : JsonValue.Create(double.IsNaN(value) ? "NaN" : value > 0 ? "Infinity" : "-Infinity");

    public static JsonArray Vec(double x, double y, double z) => new(Number(x), Number(y), Number(z));

    public static JsonArray Vec(double x, double y, double z, double w) => new(Number(x), Number(y), Number(z), Number(w));
}
