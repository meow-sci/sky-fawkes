using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace KsaAgent.Common;

/// <summary>JSON reading and writing shared by the configuration, scenarios, the CLI and the MCP server.</summary>
internal static class JsonText
{
    /// <summary>
    /// One line, no raw newlines, non-ASCII kept readable. Used for machine output and for MCP messages, which must
    /// be a single line each.
    /// </summary>
    public static readonly JsonSerializerOptions Compact = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static readonly JsonSerializerOptions Indented = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>The configuration and scenario files are written by people: comments and trailing commas are allowed.</summary>
    private static readonly JsonDocumentOptions Lenient = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>
    /// Parses a JSON-with-comments document whose root must be an object. A duplicated key is an error rather than
    /// "last one wins", because in a hand-edited file it is almost always a mistake.
    /// </summary>
    /// <exception cref="FormatException">The text is not valid, with the line and the reason.</exception>
    public static JsonObject ParseObject(string text)
    {
        CheckDuplicateKeys(text);
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(text, nodeOptions: null, documentOptions: Lenient);
        }
        catch (JsonException error)
        {
            throw new FormatException(Describe(error));
        }

        return node as JsonObject ?? throw new FormatException("the top level must be a JSON object { ... }");
    }

    /// <summary>Parses one JSON value written on a command line or in a tool argument; null when it is not JSON.</summary>
    public static bool TryParseValue(string text, out JsonNode? value)
    {
        value = null;
        try
        {
            value = JsonNode.Parse(text, nodeOptions: null, documentOptions: default);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static string ToCompact(JsonNode? node) => node is null ? "null" : node.ToJsonString(Compact);

    public static string ToIndented(JsonNode? node) => node is null ? "null" : node.ToJsonString(Indented);

    public static JsonArray Strings(IEnumerable<string> values) => new([.. values.Select(v => (JsonNode?)JsonValue.Create(v))]);

    public static string Timestamp(DateTime utc) => utc.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    public static DateTime? ParseTimestamp(string? text) =>
        DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out DateTime value)
            ? value
            : null;

    /// <summary>
    /// Compares two JSON values by meaning: numbers by value (1 equals 1.0), objects regardless of member order,
    /// arrays item by item.
    /// </summary>
    public static bool SameValue(JsonNode? a, JsonNode? b)
    {
        switch (a, b)
        {
            case (null, null):
                return true;
            case (null, _):
            case (_, null):
                return false;
            case (JsonObject x, JsonObject y):
                return x.Count == y.Count && x.All(pair => y.TryGetPropertyValue(pair.Key, out JsonNode? other) && SameValue(pair.Value, other));
            case (JsonArray x, JsonArray y):
                return x.Count == y.Count && x.Zip(y).All(pair => SameValue(pair.First, pair.Second));
            case (JsonValue x, JsonValue y):
                if (TryNumber(x, out double left) && TryNumber(y, out double right))
                {
                    return left.Equals(right);
                }

                return x.GetValueKind() == y.GetValueKind() && x.ToJsonString() == y.ToJsonString();
            default:
                return false;
        }
    }

    /// <summary>
    /// The value of a JSON number, whatever it holds: a value built in code holds an int, long or double and only
    /// converts to its own type, so the number is read from its JSON text.
    /// </summary>
    public static bool TryNumber(JsonNode? node, out double number)
    {
        number = 0;
        return node is JsonValue value && value.GetValueKind() == JsonValueKind.Number &&
               double.TryParse(value.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out number);
    }

    /// <summary>Text for a value inside a message: strings without quotes, everything else as compact JSON.</summary>
    public static string Display(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : ToCompact(node);

    private static void CheckDuplicateKeys(string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var scopes = new Stack<HashSet<string>?>();
        try
        {
            while (reader.Read())
            {
                switch (reader.TokenType)
                {
                    case JsonTokenType.StartObject:
                        scopes.Push(new HashSet<string>(StringComparer.Ordinal));
                        break;
                    case JsonTokenType.StartArray:
                        scopes.Push(null);
                        break;
                    case JsonTokenType.EndObject:
                    case JsonTokenType.EndArray:
                        scopes.Pop();
                        break;
                    case JsonTokenType.PropertyName:
                        string name = reader.GetString()!;
                        if (scopes.Peek() is { } keys && !keys.Add(name))
                        {
                            int line = 1 + bytes.AsSpan(0, (int)reader.TokenStartIndex).Count((byte)'\n');
                            throw new FormatException($"line {line}: the key '{name}' appears twice in the same object");
                        }

                        break;
                }
            }
        }
        catch (JsonException error)
        {
            throw new FormatException(Describe(error));
        }
    }

    private static string Describe(JsonException error)
    {
        // The parser's own message ends with its position in a form meant for developers; the line number is enough.
        string message = error.Message;
        int cut = message.IndexOf(" LineNumber:", StringComparison.Ordinal);
        if (cut > 0)
        {
            message = message[..cut].TrimEnd('.', ' ');
        }

        return error.LineNumber is long line ? $"line {line + 1}: {message}" : message;
    }
}
