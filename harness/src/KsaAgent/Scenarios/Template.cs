using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace KsaAgent.Scenarios;

/// <summary>
/// References to saved results inside scenario parameters: <c>${name.member.path}</c>. A string that is exactly one
/// reference becomes the referenced value with its JSON type; references inside longer text are replaced by the
/// value's text. <c>$${</c> writes a literal <c>${</c>.
/// </summary>
internal static partial class Template
{
    /// <summary>Every reference in the string values of <paramref name="node"/> (keys are never templates).</summary>
    public static IEnumerable<string> References(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject map:
                foreach (KeyValuePair<string, JsonNode?> pair in map)
                {
                    foreach (string reference in References(pair.Value))
                    {
                        yield return reference;
                    }
                }

                break;
            case JsonArray array:
                foreach (JsonNode? item in array)
                {
                    foreach (string reference in References(item))
                    {
                        yield return reference;
                    }
                }

                break;
            case JsonValue value when value.GetValueKind() == JsonValueKind.String:
                foreach (Token token in Tokenize(value.GetValue<string>()))
                {
                    if (token.Reference is not null)
                    {
                        yield return token.Reference;
                    }
                }

                break;
        }
    }

    /// <summary>Checks the syntax of every reference; returns a problem description, or null when all are well formed.</summary>
    public static string? Problem(JsonNode? node)
    {
        try
        {
            foreach (string reference in References(node))
            {
                _ = SplitPath(reference);
            }

            return null;
        }
        catch (FormatException error)
        {
            return error.Message;
        }
    }

    /// <summary>A copy of <paramref name="node"/> with every reference replaced from <paramref name="saved"/>.</summary>
    /// <exception cref="KeyNotFoundException">A reference names something that was not saved.</exception>
    public static JsonNode? Substitute(JsonNode? node, JsonObject saved)
    {
        switch (node)
        {
            case JsonObject map:
            {
                var copy = new JsonObject();
                foreach (KeyValuePair<string, JsonNode?> pair in map)
                {
                    copy[pair.Key] = Substitute(pair.Value, saved);
                }

                return copy;
            }

            case JsonArray array:
                return new JsonArray([.. array.Select(item => Substitute(item, saved))]);
            case JsonValue value when value.GetValueKind() == JsonValueKind.String:
                return SubstituteText(value.GetValue<string>(), saved);
            default:
                return node?.DeepClone();
        }
    }

    /// <summary>Splits <c>name.member[2].other</c> or <c>name.member.2.other</c> into its segments.</summary>
    public static string[] SplitPath(string path)
    {
        var segments = new List<string>();
        foreach (string part in path.Split('.'))
        {
            Match match = SegmentPattern().Match(part);
            if (!match.Success || (match.Groups["name"].Length == 0 && match.Groups["index"].Captures.Count == 0))
            {
                throw new FormatException($"'{path}' is not a path like name.member or name.items[0]");
            }

            if (match.Groups["name"].Length > 0)
            {
                segments.Add(match.Groups["name"].Value);
            }

            foreach (Capture index in match.Groups["index"].Captures)
            {
                segments.Add(index.Value);
            }
        }

        if (segments.Count == 0 || !NamePattern().IsMatch(segments[0]))
        {
            throw new FormatException($"'{path}' must start with the name of a saved result");
        }

        return [.. segments];
    }

    /// <summary>Follows <paramref name="path"/> from the saved results. False when any segment is missing.</summary>
    public static bool TryResolve(JsonObject saved, string path, out JsonNode? value, out string problem)
    {
        string[] segments = SplitPath(path);
        value = null;
        problem = string.Empty;
        if (!saved.TryGetPropertyValue(segments[0], out JsonNode? current))
        {
            problem = $"nothing was saved as '{segments[0]}'";
            return false;
        }

        for (int i = 1; i < segments.Length; i++)
        {
            string segment = segments[i];
            switch (current)
            {
                case JsonObject map when map.TryGetPropertyValue(segment, out JsonNode? member):
                    current = member;
                    break;
                case JsonArray array when int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out int index) && index < array.Count:
                    current = array[index];
                    break;
                default:
                    problem = $"'{string.Join('.', segments[..i])}' has no member '{segment}'";
                    return false;
            }
        }

        value = current;
        return true;
    }

    private static JsonNode? SubstituteText(string text, JsonObject saved)
    {
        List<Token> tokens = Tokenize(text);
        if (tokens is [{ Reference: { } whole }])
        {
            // The whole string is one reference: keep the value's own JSON type.
            return Resolve(saved, whole)?.DeepClone();
        }

        var builder = new StringBuilder();
        foreach (Token token in tokens)
        {
            if (token.Reference is null)
            {
                builder.Append(token.Text);
                continue;
            }

            JsonNode? value = Resolve(saved, token.Reference);
            builder.Append(value is JsonValue scalar && scalar.GetValueKind() == JsonValueKind.String
                ? scalar.GetValue<string>()
                : value?.ToJsonString() ?? "null");
        }

        return JsonValue.Create(builder.ToString());
    }

    private static JsonNode? Resolve(JsonObject saved, string path) =>
        TryResolve(saved, path, out JsonNode? value, out string problem) ? value : throw new KeyNotFoundException($"'${{{path}}}': {problem}");

    private static List<Token> Tokenize(string text)
    {
        var tokens = new List<Token>();
        var literal = new StringBuilder();
        int i = 0;
        while (i < text.Length)
        {
            if (text[i] == '$' && i + 2 < text.Length && text[i + 1] == '$' && text[i + 2] == '{')
            {
                literal.Append("${");
                i += 3;
                continue;
            }

            if (text[i] == '$' && i + 1 < text.Length && text[i + 1] == '{')
            {
                int close = text.IndexOf('}', i + 2);
                if (close < 0)
                {
                    throw new FormatException($"'{text}' has a '${{' without a closing '}}'");
                }

                if (literal.Length > 0)
                {
                    tokens.Add(new Token(literal.ToString(), null));
                    literal.Clear();
                }

                tokens.Add(new Token(string.Empty, text[(i + 2)..close].Trim()));
                i = close + 1;
                continue;
            }

            literal.Append(text[i]);
            i++;
        }

        if (literal.Length > 0 || tokens.Count == 0)
        {
            tokens.Add(new Token(literal.ToString(), null));
        }

        return tokens;
    }

    private readonly record struct Token(string Text, string? Reference);

    [GeneratedRegex(@"^(?<name>[A-Za-z_][A-Za-z0-9_\-]*|[0-9]+)?(\[(?<index>[0-9]+)\])*$")]
    private static partial Regex SegmentPattern();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_\-]*$")]
    private static partial Regex NamePattern();
}
