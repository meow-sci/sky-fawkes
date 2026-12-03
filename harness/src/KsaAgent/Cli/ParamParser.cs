using System.Text.Json.Nodes;
using KsaAgent.Commands;
using KsaAgent.Common;

namespace KsaAgent.Cli;

/// <summary>
/// Turns <c>key=value</c> words into a bridge call's parameters. A value is JSON when it parses as JSON (numbers,
/// true/false, null, "quoted strings", arrays, objects) and a plain string otherwise, so <c>name=Sol</c> and
/// <c>count=3</c> both mean what they look like. Dots in a key make nested objects: <c>a.b=1</c> is
/// <c>{"a":{"b":1}}</c>.
/// </summary>
internal static class ParamParser
{
    /// <summary>Applies the words over <paramref name="baseParams"/> (the <c>--params</c> JSON object, if any).</summary>
    public static JsonObject Parse(IEnumerable<string> words, string? baseParams = null)
    {
        JsonObject result;
        if (baseParams is null)
        {
            result = [];
        }
        else
        {
            try
            {
                result = JsonText.ParseObject(baseParams);
            }
            catch (FormatException error)
            {
                throw new AgentException(ErrorCodes.Usage, $"--params is not a JSON object: {error.Message}");
            }
        }

        foreach (string word in words)
        {
            int equals = word.IndexOf('=');
            if (equals <= 0)
            {
                throw new AgentException(ErrorCodes.Usage, $"\"{word}\" is not key=value.");
            }

            string key = word[..equals];
            string text = word[(equals + 1)..];
            JsonNode? value = JsonText.TryParseValue(text, out JsonNode? parsed) ? parsed : JsonValue.Create(text);
            Set(result, key, value);
        }

        return result;
    }

    private static void Set(JsonObject target, string key, JsonNode? value)
    {
        string[] parts = key.Split('.');
        if (parts.Any(p => p.Length == 0))
        {
            throw new AgentException(ErrorCodes.Usage, $"\"{key}\" is not a usable key: a dot must separate two names.");
        }

        JsonObject current = target;
        for (int i = 0; i < parts.Length - 1; i++)
        {
            JsonNode? next = current[parts[i]];
            if (next is null)
            {
                var created = new JsonObject();
                current[parts[i]] = created;
                current = created;
            }
            else if (next is JsonObject nested)
            {
                current = nested;
            }
            else
            {
                throw new AgentException(ErrorCodes.Usage,
                    $"\"{key}\" cannot be set: '{string.Join('.', parts[..(i + 1)])}' already has the value {JsonText.ToCompact(next)}.");
            }
        }

        current[parts[^1]] = value;
    }
}
