using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace KsaAgent.Deployment;

internal enum TomlEntryKind
{
    Table,
    ArrayTable,
    KeyValue,
}

/// <summary>
/// One table header or key/value pair, with its exact position in the text so it can be edited in place.
/// </summary>
/// <param name="Table">For a header, its name; for a key, the table the key lands in (header plus any dotted prefix).</param>
/// <param name="KeyParts">For a key, the key as written (dotted parts); for a header, the parts of its name.</param>
/// <param name="InArrayTable">The key sits under a <c>[[header]]</c>.</param>
/// <param name="LineEnd">Just after the terminator of the entry's last line (an entry may span lines).</param>
internal sealed record TomlEntry(TomlEntryKind Kind, string Table, string[] KeyParts, bool InArrayTable, int LineStart, int LineEnd, int ValueStart, int ValueEnd)
{
    public string Key => KeyParts[^1];

    public string Raw(string text) => text[ValueStart..ValueEnd];
}

/// <summary>
/// A deliberately small TOML reader. It does not build a document model: it finds headers and key/value pairs
/// with their exact character ranges, so the controller can change one value, add a line or delete a line and
/// leave every other byte of a file the game wrote exactly as it was. Lines it does not understand are skipped.
/// </summary>
internal static partial class TomlScanner
{
    public static List<TomlEntry> Scan(string text)
    {
        var entries = new List<TomlEntry>();
        string header = string.Empty;
        bool inArray = false;
        int pos = 0;
        while (pos < text.Length)
        {
            int lineStart = pos;
            int i = SkipBlank(text, pos);
            if (i >= text.Length)
            {
                break;
            }

            char c = text[i];
            if (c is '\n' or '\r')
            {
                pos = i + 1;
                continue;
            }

            if (c == '#')
            {
                pos = EndOfLine(text, i);
                continue;
            }

            if (c == '[')
            {
                bool array = i + 1 < text.Length && text[i + 1] == '[';
                string closing = array ? "]]" : "]";
                if (TryParseKey(text, i + closing.Length, out string[] parts, out int after))
                {
                    int close = SkipBlank(text, after);
                    if (string.CompareOrdinal(text, close, closing, 0, closing.Length) == 0)
                    {
                        int end = EndOfLine(text, close + closing.Length);
                        header = string.Join('.', parts);
                        inArray = array;
                        entries.Add(new TomlEntry(array ? TomlEntryKind.ArrayTable : TomlEntryKind.Table, header, parts, array, lineStart, end, -1, -1));
                        pos = end;
                        continue;
                    }
                }

                // A header this reader cannot parse: keys below it belong to no table we would ever edit.
                header = "\0unreadable";
                inArray = false;
                pos = EndOfLine(text, i);
                continue;
            }

            if (TryParseKey(text, i, out string[] keyParts, out int afterKey))
            {
                int equals = SkipBlank(text, afterKey);
                if (equals < text.Length && text[equals] == '=')
                {
                    int valueStart = SkipBlank(text, equals + 1);
                    int valueEnd = ScanValue(text, valueStart);
                    int end = EndOfLine(text, valueEnd);
                    string table = keyParts.Length == 1
                        ? header
                        : string.Join('.', header.Length == 0 ? keyParts[..^1] : [header, .. keyParts[..^1]]);
                    entries.Add(new TomlEntry(TomlEntryKind.KeyValue, table, keyParts, inArray, lineStart, end, valueStart, valueEnd));
                    pos = end;
                    continue;
                }
            }

            pos = EndOfLine(text, i);
        }

        return entries;
    }

    /// <summary>"\r\n" when the text's first line break is one, otherwise "\n".</summary>
    public static string DetectNewline(string text)
    {
        int index = text.IndexOf('\n');
        return index > 0 && text[index - 1] == '\r' ? "\r\n" : "\n";
    }

    /// <summary>A TOML literal for a JSON value: strings as basic strings, numbers as written, true/false.</summary>
    public static string Format(JsonNode value) => value.GetValueKind() switch
    {
        JsonValueKind.String => Quote(value.GetValue<string>()),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        JsonValueKind.Number => value.ToJsonString(),
        _ => throw new ArgumentException($"{value.ToJsonString()} cannot be written as a TOML value"),
    };

    /// <summary>A TOML basic string, escaping what must be escaped and control characters.</summary>
    public static string Quote(string text)
    {
        var builder = new StringBuilder(text.Length + 2);
        builder.Append('"');
        foreach (char c in text)
        {
            switch (c)
            {
                case '"':
                    builder.Append("\\\"");
                    break;
                case '\\':
                    builder.Append("\\\\");
                    break;
                case '\b':
                    builder.Append("\\b");
                    break;
                case '\t':
                    builder.Append("\\t");
                    break;
                case '\n':
                    builder.Append("\\n");
                    break;
                case '\f':
                    builder.Append("\\f");
                    break;
                case '\r':
                    builder.Append("\\r");
                    break;
                default:
                    if (c < 0x20 || c == 0x7F)
                    {
                        builder.Append(CultureInfo.InvariantCulture, $"\\u{(int)c:X4}");
                    }
                    else
                    {
                        builder.Append(c);
                    }

                    break;
            }
        }

        builder.Append('"');
        return builder.ToString();
    }

    /// <summary>A key part as written in a file: bare when it can be, quoted otherwise.</summary>
    public static string FormatKey(string part) => part.Length > 0 && part.All(IsBareKeyChar) ? part : Quote(part);

    /// <summary>
    /// The value of a scalar literal: a string, a long, a double or a bool. False for arrays, tables, dates and
    /// anything malformed.
    /// </summary>
    public static bool TryParseScalar(string raw, out object? value)
    {
        value = null;
        raw = raw.Trim();
        if (raw.Length == 0)
        {
            return false;
        }

        if (raw.StartsWith("\"\"\"", StringComparison.Ordinal) && raw.Length >= 6 && raw.EndsWith("\"\"\"", StringComparison.Ordinal))
        {
            string body = TrimLeadingNewline(raw[3..^3]);
            body = LineContinuation().Replace(body, string.Empty);
            return TryUnescape(body, out value);
        }

        if (raw.StartsWith("'''", StringComparison.Ordinal) && raw.Length >= 6 && raw.EndsWith("'''", StringComparison.Ordinal))
        {
            value = TrimLeadingNewline(raw[3..^3]);
            return true;
        }

        if (raw.Length >= 2 && raw[0] == '"' && raw[^1] == '"')
        {
            return TryUnescape(raw[1..^1], out value);
        }

        if (raw.Length >= 2 && raw[0] == '\'' && raw[^1] == '\'')
        {
            value = raw[1..^1];
            return true;
        }

        if (raw is "true" or "false")
        {
            value = raw == "true";
            return true;
        }

        string digits = raw.Replace("_", string.Empty, StringComparison.Ordinal);
        bool negative = digits.StartsWith('-');
        string unsigned = digits.TrimStart('+', '-');
        foreach ((string prefix, int radix) in new[] { ("0x", 16), ("0o", 8), ("0b", 2) })
        {
            if (unsigned.StartsWith(prefix, StringComparison.Ordinal) && unsigned.Length > 2)
            {
                try
                {
                    long number = Convert.ToInt64(unsigned[2..], radix);
                    value = negative ? -number : number;
                    return true;
                }
                catch (Exception error) when (error is FormatException or OverflowException or ArgumentException)
                {
                    return false;
                }
            }
        }

        if (IntegerPattern().IsMatch(digits) && long.TryParse(digits, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long integer))
        {
            value = integer;
            return true;
        }

        switch (unsigned)
        {
            case "inf":
                value = negative ? double.NegativeInfinity : double.PositiveInfinity;
                return true;
            case "nan":
                value = double.NaN;
                return true;
        }

        if (FloatPattern().IsMatch(digits) && double.TryParse(digits, NumberStyles.Float, CultureInfo.InvariantCulture, out double real))
        {
            value = real;
            return true;
        }

        return false;
    }

    /// <summary>True when the literal <paramref name="raw"/> means the same as <paramref name="wanted"/>.</summary>
    public static bool SameValue(string raw, JsonNode wanted)
    {
        if (!TryParseScalar(raw, out object? actual))
        {
            return false;
        }

        switch (wanted.GetValueKind())
        {
            case JsonValueKind.String:
                return actual is string text && text == wanted.GetValue<string>();
            case JsonValueKind.True:
            case JsonValueKind.False:
                return actual is bool flag && flag == wanted.GetValue<bool>();
            case JsonValueKind.Number:
                // Read from the JSON text: a value built in code holds an int or a double, one parsed from a file
                // holds a JsonElement, and only the text reads the same for both.
                string literal = wanted.ToJsonString();
                if (IsIntegerLiteral(wanted))
                {
                    return actual is long whole && long.TryParse(literal, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long expected) && whole == expected;
                }

                return actual is double real && double.TryParse(literal, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) && real.Equals(number);
            default:
                return false;
        }
    }

    /// <summary>
    /// Integers and floats are different TOML types and the game's loader does not convert between them, so
    /// <c>1280</c> and <c>1280.0</c> are not the same value here.
    /// </summary>
    private static bool IsIntegerLiteral(JsonNode number) => IntegerPattern().IsMatch(number.ToJsonString());

    private static string TrimLeadingNewline(string text) =>
        text.StartsWith("\r\n", StringComparison.Ordinal) ? text[2..] : text.StartsWith('\n') ? text[1..] : text;

    private static bool TryUnescape(string body, out object? value)
    {
        value = null;
        var builder = new StringBuilder(body.Length);
        for (int i = 0; i < body.Length; i++)
        {
            char c = body[i];
            if (c != '\\')
            {
                builder.Append(c);
                continue;
            }

            if (++i >= body.Length)
            {
                return false;
            }

            switch (body[i])
            {
                case 'b':
                    builder.Append('\b');
                    break;
                case 't':
                    builder.Append('\t');
                    break;
                case 'n':
                    builder.Append('\n');
                    break;
                case 'f':
                    builder.Append('\f');
                    break;
                case 'r':
                    builder.Append('\r');
                    break;
                case 'e':
                    builder.Append('\u001B');
                    break;
                case '"':
                    builder.Append('"');
                    break;
                case '\\':
                    builder.Append('\\');
                    break;
                case 'x' or 'u' or 'U':
                    int length = body[i] switch { 'x' => 2, 'u' => 4, _ => 8 };
                    if (i + length >= body.Length ||
                        !int.TryParse(body.AsSpan(i + 1, length), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int code) ||
                        code is < 0 or > 0x10FFFF or (>= 0xD800 and <= 0xDFFF))
                    {
                        return false;
                    }

                    builder.Append(char.ConvertFromUtf32(code));
                    i += length;
                    break;
                default:
                    return false;
            }
        }

        value = builder.ToString();
        return true;
    }

    private static int SkipBlank(string text, int i)
    {
        while (i < text.Length && text[i] is ' ' or '\t')
        {
            i++;
        }

        return i;
    }

    private static int EndOfLine(string text, int i)
    {
        int newline = text.IndexOf('\n', Math.Min(i, text.Length));
        return newline < 0 ? text.Length : newline + 1;
    }

    private static bool IsBareKeyChar(char c) => c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '-';

    private static bool TryParseKey(string text, int i, out string[] parts, out int after)
    {
        var list = new List<string>();
        parts = [];
        after = i;
        int j = i;
        while (true)
        {
            j = SkipBlank(text, j);
            if (j >= text.Length)
            {
                return false;
            }

            char c = text[j];
            if (c is '"' or '\'')
            {
                int end = ScanValue(text, j);
                if (end - j < 2 || text[end - 1] != c || !TryParseScalar(text[j..end], out object? quoted) || quoted is not string name)
                {
                    return false;
                }

                list.Add(name);
                j = end;
            }
            else
            {
                int start = j;
                while (j < text.Length && IsBareKeyChar(text[j]))
                {
                    j++;
                }

                if (j == start)
                {
                    return false;
                }

                list.Add(text[start..j]);
            }

            int next = SkipBlank(text, j);
            if (next < text.Length && text[next] == '.')
            {
                j = next + 1;
                continue;
            }

            parts = [.. list];
            after = j;
            return true;
        }
    }

    /// <summary>The index just after the value that starts at <paramref name="start"/>, which may span lines.</summary>
    private static int ScanValue(string text, int start)
    {
        if (start >= text.Length)
        {
            return start;
        }

        char c = text[start];
        if (c is '"' or '\'')
        {
            string triple = new(c, 3);
            if (string.CompareOrdinal(text, start, triple, 0, 3) == 0)
            {
                int j = start + 3;
                while (j < text.Length)
                {
                    if (c == '"' && text[j] == '\\')
                    {
                        j += 2;
                        continue;
                    }

                    if (string.CompareOrdinal(text, j, triple, 0, 3) == 0)
                    {
                        // Up to two more quotes may end the content itself: """a""""" is the string a"".
                        int end = j + 3;
                        for (int extra = 0; extra < 2 && end < text.Length && text[end] == c; extra++)
                        {
                            end++;
                        }

                        return end;
                    }

                    j++;
                }

                return text.Length;
            }

            int k = start + 1;
            while (k < text.Length && text[k] != c && text[k] != '\n')
            {
                k += c == '"' && text[k] == '\\' && k + 1 < text.Length && text[k + 1] != '\n' ? 2 : 1;
            }

            return k < text.Length && text[k] == c ? k + 1 : k;
        }

        if (c is '[' or '{')
        {
            int depth = 0;
            int j = start;
            while (j < text.Length)
            {
                char ch = text[j];
                if (ch is '"' or '\'')
                {
                    j = ScanValue(text, j);
                    continue;
                }

                if (ch == '#')
                {
                    int newline = text.IndexOf('\n', j);
                    j = newline < 0 ? text.Length : newline;
                    continue;
                }

                if (ch is '[' or '{')
                {
                    depth++;
                }
                else if (ch is ']' or '}' && --depth == 0)
                {
                    return j + 1;
                }

                j++;
            }

            return text.Length;
        }

        int e = start;
        while (e < text.Length && !IsValueEnd(text[e]))
        {
            e++;
        }

        // A local date and time may be written with a space between them: 1979-05-27 07:32:00.
        if (e - start == 10 && DatePattern().IsMatch(text.AsSpan(start, 10)) && e + 1 < text.Length && text[e] == ' ' && char.IsAsciiDigit(text[e + 1]))
        {
            e++;
            while (e < text.Length && !IsValueEnd(text[e]))
            {
                e++;
            }
        }

        return e;
    }

    private static bool IsValueEnd(char c) => c is ' ' or '\t' or '\r' or '\n' or '#' or ',' or ']' or '}';

    [GeneratedRegex(@"^[+-]?(0|[1-9][0-9]*)$")]
    private static partial Regex IntegerPattern();

    [GeneratedRegex(@"^[+-]?(0|[1-9][0-9]*)(\.[0-9]+)?([eE][+-]?[0-9]+)?$")]
    private static partial Regex FloatPattern();

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}$")]
    private static partial Regex DatePattern();

    [GeneratedRegex(@"\\[ \t]*\r?\n[ \t\r\n]*")]
    private static partial Regex LineContinuation();
}
