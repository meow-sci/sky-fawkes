using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using KsaAgent.Commands;
using KsaAgent.Common;
using KsaAgent.Protocol;

namespace KsaAgent.Scenarios;

/// <summary>One step of a scenario. <see cref="Index"/> is its position in the file, used in every message about it.</summary>
internal abstract record ScenarioStep(int Index, bool Optional)
{
    public abstract string Type { get; }
}

/// <summary>A bridge call. Its result is kept under <see cref="Save"/> for later references and expectations.</summary>
internal sealed record CallStep(int Index, string Method, JsonObject Params, int? TimeoutMs, string? Save, bool Optional)
    : ScenarioStep(Index, Optional)
{
    public override string Type => "call";
}

/// <summary>A screenshot written into the scenario's output folder as <c>NN-&lt;Name&gt;.png</c>.</summary>
internal sealed record ShotStep(int Index, string Name, bool Ui, bool Hud, int? Scale, int MaxWidth, int? WarmFrames, string? Save, bool Optional)
    : ScenarioStep(Index, Optional)
{
    public override string Type => "shot";
}

internal sealed record SleepStep(int Index, double Seconds) : ScenarioStep(Index, false)
{
    public override string Type => "sleep";
}

/// <summary>A check of a saved result; every condition given must hold.</summary>
internal sealed record ExpectStep(int Index, string Path, bool HasEquals, JsonNode? EqualsValue, double? Min, double? Max, bool? Exists, bool Optional)
    : ScenarioStep(Index, Optional)
{
    public override string Type => "expect";

    /// <summary>The saved value <c>min</c> is read from when it was written as a reference instead of a number.</summary>
    public string? MinReference { get; init; }

    /// <summary>The saved value <c>max</c> is read from when it was written as a reference instead of a number.</summary>
    public string? MaxReference { get; init; }
}

internal sealed record LogStep(int Index, string Text) : ScenarioStep(Index, false)
{
    public override string Type => "log";
}

internal sealed record Scenario(string Name, string Description, string File, IReadOnlyList<ScenarioStep> Steps);

/// <summary>
/// Reads and validates scenario files. The whole file is checked before anything runs, and every problem is
/// reported with its step index, so one edit can fix them all.
/// </summary>
internal static partial class ScenarioParser
{
    private static readonly string[] StepKinds = ["call", "shot", "sleep", "expect", "log"];

    public static Scenario Load(string path)
    {
        string full = Path.GetFullPath(path);
        if (!File.Exists(full))
        {
            throw new AgentException(ErrorCodes.NotFound, $"The scenario file {full} does not exist.");
        }

        JsonObject root;
        try
        {
            root = JsonText.ParseObject(File.ReadAllText(full));
        }
        catch (FormatException error)
        {
            throw new AgentException(ErrorCodes.ScenarioInvalid, $"{full}: {error.Message}");
        }

        var problems = new List<string>();
        Scenario scenario = Parse(root, full, problems);
        if (problems.Count > 0)
        {
            throw new AgentException(
                ErrorCodes.ScenarioInvalid,
                $"{full} has {problems.Count} problem(s):\n  " + string.Join("\n  ", problems),
                new JsonObject { ["problems"] = JsonText.Strings(problems) });
        }

        return scenario;
    }

    public static Scenario Parse(JsonObject root, string file, List<string> problems)
    {
        foreach (string key in root.Select(p => p.Key))
        {
            if (key is not ("name" or "description" or "steps"))
            {
                problems.Add($"unknown top-level key '{key}' (expected name, description, steps)");
            }
        }

        string name = OptionalString(root, "name", "name", problems) ?? Path.GetFileNameWithoutExtension(file);
        string description = OptionalString(root, "description", "description", problems) ?? string.Empty;
        var steps = new List<ScenarioStep>();
        var saved = new HashSet<string>(StringComparer.Ordinal);
        if (root["steps"] is not JsonArray list)
        {
            problems.Add(root.ContainsKey("steps") ? "'steps' must be an array" : "'steps' is required");
            return new Scenario(name, description, file, steps);
        }

        for (int i = 0; i < list.Count; i++)
        {
            string where = $"steps[{i}]";
            if (list[i] is not JsonObject step)
            {
                problems.Add($"{where}: a step must be an object");
                continue;
            }

            string[] kinds = [.. StepKinds.Where(step.ContainsKey)];
            if (kinds.Length != 1)
            {
                problems.Add(kinds.Length == 0
                    ? $"{where}: a step needs one of {string.Join(", ", StepKinds)}"
                    : $"{where}: a step has exactly one of {string.Join(", ", StepKinds)}, not {string.Join(" and ", kinds)}");
                continue;
            }

            void Report(string key, string problem) => problems.Add($"{where}: '{key}' {problem}");
            ScenarioStep? parsed = kinds[0] switch
            {
                "call" => ParseCall(step, i, allowSave: true, saved, Report),
                "shot" => ParseShot(step, i, saved, Report),
                "sleep" => ParseSleep(step, i, Report),
                "expect" => ParseExpect(step, i, saved, Report),
                _ => ParseLog(step, i, saved, Report),
            };
            if (parsed is not null)
            {
                steps.Add(parsed);
            }
        }

        return new Scenario(name, description, file, steps);
    }

    /// <summary>
    /// A <c>call</c> entry, shared with the configuration's startup calls (which pass <paramref name="allowSave"/>
    /// false and an empty <paramref name="saved"/> set, so they cannot reference anything).
    /// </summary>
    /// <param name="report">Receives the offending key and what is wrong with it.</param>
    /// <returns>The step, or null when any of its fields is wrong.</returns>
    public static CallStep? ParseCall(JsonObject step, int index, bool allowSave, HashSet<string> saved, Action<string, string> report)
    {
        var problems = new StepProblems(report);
        string[] allowed = allowSave ? ["call", "params", "timeoutMs", "save", "optional"] : ["call", "params", "timeoutMs", "optional"];
        UnknownKeys(step, allowed, problems.Add);
        string? method = RequiredString(step, "call", problems.Add);
        JsonObject parameters = [];
        if (step["params"] is JsonObject given)
        {
            parameters = (JsonObject)given.DeepClone();
            if (Template.Problem(parameters) is { } syntax)
            {
                problems.Add("params", syntax);
            }
            else
            {
                foreach (string reference in Template.References(parameters))
                {
                    string root = Template.SplitPath(reference)[0];
                    if (!saved.Contains(root))
                    {
                        problems.Add("params", $"refers to '${{{reference}}}', but no earlier step saves '{root}'");
                    }
                }
            }
        }
        else if (step["params"] is not null)
        {
            problems.Add("params", "must be an object");
        }

        int? timeout = OptionalInt(step, "timeoutMs", 1, BridgeProtocol.MaxTimeoutMs, problems.Add);
        string? save = allowSave ? OptionalName(step, "save", problems.Add) : null;
        bool optional = OptionalBool(step, "optional", problems.Add) ?? false;
        if (save is not null)
        {
            saved.Add(save);
        }

        return problems.Count == 0 && method is not null ? new CallStep(index, method, parameters, timeout, save, optional) : null;
    }

    private static ShotStep? ParseShot(JsonObject step, int index, HashSet<string> saved, Action<string, string> report)
    {
        var problems = new StepProblems(report);
        UnknownKeys(step, ["shot", "ui", "hud", "scale", "maxWidth", "warmFrames", "save", "optional"], problems.Add);
        string? name = RequiredString(step, "shot", problems.Add);
        if (name is not null && !FileNamePattern().IsMatch(name))
        {
            problems.Add("shot", "must be a file name made of letters, digits, '.', '-' and '_'");
        }

        bool ui = OptionalBool(step, "ui", problems.Add) ?? false;
        bool hud = OptionalBool(step, "hud", problems.Add) ?? false;
        int? scale = OptionalInt(step, "scale", 1, 16, problems.Add);
        int maxWidth = OptionalInt(step, "maxWidth", 0, 1 << 16, problems.Add) ?? 1280;
        int? warm = OptionalInt(step, "warmFrames", 0, 10_000, problems.Add);
        string? save = OptionalName(step, "save", problems.Add);
        bool optional = OptionalBool(step, "optional", problems.Add) ?? false;
        if (save is not null)
        {
            saved.Add(save);
        }

        return problems.Count == 0 && name is not null ? new ShotStep(index, name, ui, hud, scale, maxWidth, warm, save, optional) : null;
    }

    private static SleepStep? ParseSleep(JsonObject step, int index, Action<string, string> report)
    {
        var problems = new StepProblems(report);
        UnknownKeys(step, ["sleep"], problems.Add);
        if (!JsonText.TryNumber(step["sleep"], out double seconds) || seconds is < 0 or > 3600)
        {
            problems.Add("sleep", "must be a number of seconds from 0 to 3600");
        }

        return problems.Count == 0 ? new SleepStep(index, seconds) : null;
    }

    private static ExpectStep? ParseExpect(JsonObject step, int index, HashSet<string> saved, Action<string, string> report)
    {
        var problems = new StepProblems(report);
        UnknownKeys(step, ["expect", "optional"], problems.Add);
        bool optional = OptionalBool(step, "optional", problems.Add) ?? false;
        if (step["expect"] is not JsonObject expect)
        {
            problems.Add("expect", "must be an object with path and one or more of equals, min, max, exists");
            return null;
        }

        void Inner(string key, string problem) => problems.Add("expect." + key, problem);
        UnknownKeys(expect, ["path", "equals", "min", "max", "exists"], Inner);
        string? path = RequiredString(expect, "path", Inner);
        if (path is not null)
        {
            try
            {
                string root = Template.SplitPath(path)[0];
                if (!saved.Contains(root))
                {
                    Inner("path", $"starts with '{root}', but no earlier step saves '{root}'");
                }
            }
            catch (FormatException error)
            {
                Inner("path", error.Message);
            }
        }

        double? min = Bound(expect, "min", saved, Inner, out string? minReference);
        double? max = Bound(expect, "max", saved, Inner, out string? maxReference);
        bool? exists = OptionalBool(expect, "exists", Inner);
        bool hasEquals = expect.ContainsKey("equals");
        if (hasEquals)
        {
            CheckReferences(expect["equals"], saved, problem => Inner("equals", problem));
        }

        if (!hasEquals && !expect.ContainsKey("min") && !expect.ContainsKey("max") && exists is null)
        {
            Inner("path", "needs at least one of equals, min, max, exists beside it");
        }

        return problems.Count == 0 && path is not null
            ? new ExpectStep(index, path, hasEquals, expect["equals"]?.DeepClone(), min, max, exists, optional) { MinReference = minReference, MaxReference = maxReference }
            : null;
    }

    /// <summary>A limit: a number, or one reference to a saved number (<c>"${name.path}"</c>).</summary>
    private static double? Bound(JsonObject expect, string key, HashSet<string> saved, Action<string, string> report, out string? reference)
    {
        reference = null;
        if (expect[key] is JsonValue value && value.GetValueKind() == JsonValueKind.String)
        {
            string text = value.GetValue<string>();
            if (Template.Problem(value) is { } syntax)
            {
                report(key, syntax);
                return null;
            }

            string[] references = [.. Template.References(value)];
            if (references.Length != 1 || text != "${" + references[0] + "}")
            {
                report(key, "must be a number or one reference to a saved number, like \"${name.path}\"");
                return null;
            }

            CheckReferences(value, saved, problem => report(key, problem));
            reference = references[0];
            return null;
        }

        return OptionalNumber(expect, key, report);
    }

    /// <summary>Reports references that are malformed or that name something no earlier step saves.</summary>
    private static void CheckReferences(JsonNode? node, HashSet<string> saved, Action<string> report)
    {
        if (Template.Problem(node) is { } syntax)
        {
            report(syntax);
            return;
        }

        foreach (string reference in Template.References(node))
        {
            string root = Template.SplitPath(reference)[0];
            if (!saved.Contains(root))
            {
                report($"refers to '${{{reference}}}', but no earlier step saves '{root}'");
            }
        }
    }

    private static LogStep? ParseLog(JsonObject step, int index, HashSet<string> saved, Action<string, string> report)
    {
        var problems = new StepProblems(report);
        UnknownKeys(step, ["log"], problems.Add);
        string? text = step["log"] is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;
        if (text is null)
        {
            problems.Add("log", "must be a string");
        }
        else
        {
            CheckReferences(step["log"], saved, problem => problems.Add("log", problem));
        }

        return problems.Count == 0 ? new LogStep(index, text!) : null;
    }

    private static void UnknownKeys(JsonObject map, string[] allowed, Action<string, string> report)
    {
        foreach (string key in map.Select(p => p.Key))
        {
            if (!allowed.Contains(key, StringComparer.Ordinal))
            {
                report(key, $"is not a known key here (expected {string.Join(", ", allowed)})");
            }
        }
    }

    private static string? RequiredString(JsonObject map, string key, Action<string, string> report)
    {
        if (map[key] is JsonValue value && value.GetValueKind() == JsonValueKind.String && value.GetValue<string>().Trim().Length > 0)
        {
            return value.GetValue<string>().Trim();
        }

        report(key, "must be a non-empty string");
        return null;
    }

    private static string? OptionalString(JsonObject map, string key, string label, List<string> problems)
    {
        if (!map.TryGetPropertyValue(key, out JsonNode? node) || node is null)
        {
            return null;
        }

        if (node is JsonValue value && value.GetValueKind() == JsonValueKind.String)
        {
            return value.GetValue<string>();
        }

        problems.Add($"'{label}' must be a string");
        return null;
    }

    private static string? OptionalName(JsonObject map, string key, Action<string, string> report)
    {
        if (!map.TryGetPropertyValue(key, out JsonNode? node) || node is null)
        {
            return null;
        }

        if (node is JsonValue value && value.GetValueKind() == JsonValueKind.String && SaveNamePattern().IsMatch(value.GetValue<string>()))
        {
            return value.GetValue<string>();
        }

        report(key, "must be a name made of letters, digits, '_' and '-', starting with a letter or '_'");
        return null;
    }

    private static bool? OptionalBool(JsonObject map, string key, Action<string, string> report)
    {
        if (!map.TryGetPropertyValue(key, out JsonNode? node) || node is null)
        {
            return null;
        }

        if (node is JsonValue value && value.GetValueKind() is JsonValueKind.True or JsonValueKind.False)
        {
            return value.GetValue<bool>();
        }

        report(key, "must be true or false");
        return null;
    }

    private static double? OptionalNumber(JsonObject map, string key, Action<string, string> report)
    {
        if (!map.TryGetPropertyValue(key, out JsonNode? node) || node is null)
        {
            return null;
        }

        if (JsonText.TryNumber(node, out double number))
        {
            return number;
        }

        report(key, "must be a number");
        return null;
    }

    private static int? OptionalInt(JsonObject map, string key, int min, int max, Action<string, string> report)
    {
        if (!map.TryGetPropertyValue(key, out JsonNode? node) || node is null)
        {
            return null;
        }

        if (JsonText.TryNumber(node, out double number) && number == Math.Floor(number) && number >= min && number <= max)
        {
            return (int)number;
        }

        report(key, $"must be a whole number from {min} to {max}");
        return null;
    }

    /// <summary>Counts what is wrong with one step while passing each problem on to the caller.</summary>
    private sealed class StepProblems(Action<string, string> report)
    {
        public int Count { get; private set; }

        public void Add(string key, string problem)
        {
            Count++;
            report(key, problem);
        }
    }

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._\-]*$")]
    private static partial Regex FileNamePattern();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_\-]*$")]
    private static partial Regex SaveNamePattern();
}
