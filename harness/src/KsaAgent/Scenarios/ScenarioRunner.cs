using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using KsaAgent.Commands;
using KsaAgent.Common;
using KsaAgent.Imaging;

namespace KsaAgent.Scenarios;

/// <summary>What a scenario needs from the outside world; the command layer supplies the real bridge.</summary>
internal interface IScenarioHost
{
    /// <summary>One bridge call; returns the bridge's reply, throws <see cref="AgentException"/> when there is no reply.</summary>
    JsonObject Call(string method, JsonObject parameters, int timeoutMs);

    /// <summary>A screenshot written to <paramref name="path"/>; returns the shot result.</summary>
    JsonObject Shot(ShotStep step, string path);
}

/// <summary>
/// Runs a validated scenario step by step and builds its report. A failed step stops the run unless it is optional
/// or the caller asked to continue; steps that did not run are listed as skipped, so the report always shows the
/// whole scenario.
/// </summary>
internal static class ScenarioRunner
{
    /// <summary>Extra time a <c>sleep</c> step allows the bridge beyond the sleep itself.</summary>
    public const int SleepMarginMs = 30_000;

    public static JsonObject Run(Scenario scenario, string outDir, bool continueOnError, IScenarioHost host, ProgressLog log)
    {
        Directory.CreateDirectory(outDir);
        var saved = new JsonObject();
        var steps = new JsonArray();
        var clock = Stopwatch.StartNew();
        DateTime started = DateTime.UtcNow;
        int passed = 0;
        int failed = 0;
        int skipped = 0;
        string? firstFailure = null;
        bool stopped = false;
        foreach (ScenarioStep step in scenario.Steps)
        {
            if (stopped)
            {
                steps.Add(new JsonObject { ["index"] = step.Index, ["type"] = step.Type, ["status"] = "skipped" });
                skipped++;
                continue;
            }

            log.Info($"step {step.Index} ({step.Type})");
            var stepClock = Stopwatch.StartNew();
            JsonObject entry = step switch
            {
                CallStep call => RunCall(call, saved, host),
                ShotStep shot => RunShot(shot, saved, outDir, host),
                SleepStep sleep => RunSleep(sleep, host),
                ExpectStep expect => RunExpect(expect, saved),
                LogStep text => RunLog(text, saved, log),
                _ => throw new InvalidOperationException($"unknown step type {step.GetType().Name}"),
            };
            bool ok = (bool?)entry["ok"] == true;
            entry.Remove("ok");
            var report = new JsonObject
            {
                ["index"] = step.Index,
                ["type"] = step.Type,
                ["status"] = ok ? "passed" : "failed",
                ["optional"] = step.Optional,
                ["seconds"] = Math.Round(stepClock.Elapsed.TotalSeconds, 3),
            };
            foreach (KeyValuePair<string, JsonNode?> pair in entry.ToList())
            {
                entry.Remove(pair.Key);
                report[pair.Key] = pair.Value;
            }

            steps.Add(report);
            if (ok)
            {
                passed++;
                continue;
            }

            failed++;
            log.Warn($"step {step.Index} ({step.Type}) failed{(step.Optional ? " (optional)" : string.Empty)}: {(string?)report["message"]}");
            if (step.Optional)
            {
                continue;
            }

            firstFailure ??= $"step {step.Index} ({Describe(step)}) failed: {(string?)report["message"]}";
            stopped = !continueOnError;
        }

        var result = new JsonObject
        {
            ["ok"] = firstFailure is null,
            ["name"] = scenario.Name,
            ["description"] = scenario.Description,
            ["file"] = scenario.File,
            ["out"] = outDir,
            ["startedUtc"] = JsonText.Timestamp(started),
            ["seconds"] = Math.Round(clock.Elapsed.TotalSeconds, 3),
            ["passed"] = passed,
            ["failed"] = failed,
            ["skipped"] = skipped,
            ["steps"] = steps,
            ["saved"] = saved,
        };
        if (firstFailure is not null)
        {
            result["error"] = new JsonObject { ["code"] = ErrorCodes.ScenarioFailed, ["message"] = firstFailure };
        }

        result["sheet"] = WriteSheet(steps, outDir, log);
        string reportFile = Path.Combine(outDir, "report.json");
        result["report"] = reportFile;
        File.WriteAllText(reportFile, JsonText.ToIndented(result));
        return result;
    }

    /// <summary>A line for the report and the progress output, with its references to saved results filled in.</summary>
    private static JsonObject RunLog(LogStep step, JsonObject saved, ProgressLog log)
    {
        var entry = new JsonObject { ["template"] = step.Text };
        try
        {
            JsonNode? value = Template.Substitute(JsonValue.Create(step.Text), saved);
            string text = value is JsonValue single && single.TryGetValue(out string? plain) ? plain : value?.ToJsonString() ?? "null";
            entry["text"] = text;
            entry["ok"] = true;
            log.Info($"  {text}");
            return entry;
        }
        catch (KeyNotFoundException error)
        {
            return Failed(entry, error.Message);
        }
    }

    /// <summary>
    /// All of the run's pictures as one labelled grid, <c>sheet.png</c>, in step order: the one file to look at
    /// first. Null when the run took no picture. A sheet that cannot be made is a warning, never a failed run.
    /// </summary>
    private static string? WriteSheet(JsonArray steps, string outDir, ProgressLog log)
    {
        var cells = new List<SheetCell>();
        try
        {
            foreach (JsonNode? step in steps)
            {
                if ((string?)step?["type"] != "shot" || (string?)step["status"] != "passed")
                {
                    continue;
                }

                string? file = (string?)step["files"]?["small"] ?? (string?)step["files"]?["path"];
                if (file is null || !File.Exists(file) || cells.Count >= ContactSheet.MaxCells)
                {
                    continue;
                }

                cells.Add(new SheetCell($"{(int?)step["index"]:00} {(string?)step["name"]}", Png.Load(file)));
            }

            if (cells.Count == 0)
            {
                return null;
            }

            string path = Path.Combine(outDir, "sheet.png");
            Png.Save(ContactSheet.Build(cells, 0, ContactSheet.DefaultMaxWidth), path);
            return path;
        }
        catch (Exception error) when (error is AgentException or IOException or UnauthorizedAccessException)
        {
            log.Warn($"the contact sheet of the run's pictures could not be written: {error.Message}");
            return null;
        }
    }

    /// <summary>
    /// One bridge call with its parameters' references filled in. Used by scenario steps and by the launch's
    /// startup calls. The entry has <c>ok</c>, the method, the parameters as sent, and the reply or the error.
    /// </summary>
    public static JsonObject RunCall(CallStep step, JsonObject saved, IScenarioHost host)
    {
        var entry = new JsonObject { ["call"] = step.Method };
        JsonObject parameters;
        try
        {
            parameters = (JsonObject)Template.Substitute(step.Params, saved)!;
        }
        catch (KeyNotFoundException error)
        {
            return Failed(entry, error.Message);
        }

        entry["params"] = parameters.DeepClone();
        int timeout = step.TimeoutMs ?? Protocol.BridgeProtocol.DefaultTimeoutMs;
        entry["timeoutMs"] = timeout;
        JsonObject reply;
        try
        {
            reply = host.Call(step.Method, parameters, timeout);
        }
        catch (AgentException error)
        {
            entry["error"] = new JsonObject { ["code"] = error.Code, ["message"] = error.Message };
            return Failed(entry, error.Message);
        }

        entry["reply"] = reply.DeepClone();
        if ((bool?)reply["ok"] != true)
        {
            return Failed(entry, $"{(string?)reply["error"]?["code"]}: {(string?)reply["error"]?["message"]}");
        }

        if (step.Save is not null)
        {
            saved[step.Save] = reply["result"]?.DeepClone();
            entry["saved"] = step.Save;
        }

        entry["ok"] = true;
        return entry;
    }

    /// <summary>Checks an expectation against the saved results; every condition given must hold.</summary>
    public static (bool Ok, string Message, JsonNode? Actual) Evaluate(ExpectStep step, JsonObject saved)
    {
        bool found = Template.TryResolve(saved, step.Path, out JsonNode? actual, out string problem);
        if (step.Exists is bool exists)
        {
            if (exists && !found)
            {
                return (false, $"'{step.Path}' does not exist: {problem}", null);
            }

            if (!exists && found)
            {
                return (false, $"'{step.Path}' exists (it is {JsonText.ToCompact(actual)}) but should not", actual);
            }
        }

        if (!found)
        {
            return step.HasEquals || step.Min is not null || step.Max is not null
                ? (false, $"'{step.Path}' does not exist: {problem}", null)
                : (true, $"'{step.Path}' does not exist, as expected", null);
        }

        if (step.HasEquals && !JsonText.SameValue(actual, step.EqualsValue))
        {
            return (false, $"'{step.Path}' is {JsonText.ToCompact(actual)}, expected {JsonText.ToCompact(step.EqualsValue)}", actual);
        }

        if (step.Min is not null || step.Max is not null)
        {
            if (!JsonText.TryNumber(actual, out double number))
            {
                return (false, $"'{step.Path}' is {JsonText.ToCompact(actual)}, not a number", actual);
            }

            if (step.Min is double min && number < min)
            {
                return (false, $"'{step.Path}' is {Number(number)}, below the minimum {Number(min)}", actual);
            }

            if (step.Max is double max && number > max)
            {
                return (false, $"'{step.Path}' is {Number(number)}, above the maximum {Number(max)}", actual);
            }
        }

        return (true, $"'{step.Path}' is {JsonText.ToCompact(actual)}", actual);
    }

    private static JsonObject RunShot(ShotStep step, JsonObject saved, string outDir, IScenarioHost host)
    {
        string path = Path.Combine(outDir, $"{step.Index:00}-{step.Name}.png");
        var entry = new JsonObject
        {
            ["name"] = step.Name,
            ["params"] = new JsonObject { ["ui"] = step.Ui, ["hud"] = step.Hud, ["scale"] = step.Scale, ["maxWidth"] = step.MaxWidth, ["warmFrames"] = step.WarmFrames },
        };
        try
        {
            JsonObject shot = host.Shot(step, path);
            entry["files"] = new JsonObject { ["path"] = shot["path"]?.DeepClone(), ["small"] = shot["small"]?["path"]?.DeepClone() };
            entry["result"] = shot;
            if (step.Save is not null)
            {
                saved[step.Save] = shot.DeepClone();
                entry["saved"] = step.Save;
            }

            entry["ok"] = true;
            return entry;
        }
        catch (AgentException error)
        {
            entry["error"] = new JsonObject { ["code"] = error.Code, ["message"] = error.Message };
            return Failed(entry, error.Message);
        }
    }

    /// <summary>
    /// A sleep is a <c>bridge.wait</c> on the game's main thread, not a pause in the controller: the bridge lowers
    /// the frame rate soon after the last main-thread command, and the simulation runs slower than real time at a
    /// low frame rate, so the game must stay busy for the whole wait.
    /// </summary>
    private static JsonObject RunSleep(SleepStep step, IScenarioHost host)
    {
        var call = new CallStep(step.Index, "bridge.wait", new JsonObject { ["seconds"] = step.Seconds }, (int)(step.Seconds * 1000) + SleepMarginMs, null, false);
        JsonObject entry = RunCall(call, [], host);
        entry["sleep"] = step.Seconds;
        return entry;
    }

    /// <summary>The expectation with its references to saved results replaced by their values.</summary>
    /// <exception cref="KeyNotFoundException">A reference names something that was not saved, or a limit is not a number.</exception>
    private static ExpectStep Resolved(ExpectStep step, JsonObject saved)
    {
        double? Limit(string key, double? written, string? reference)
        {
            if (reference is null)
            {
                return written;
            }

            JsonNode? value = Template.Substitute(JsonValue.Create("${" + reference + "}"), saved);
            return JsonText.TryNumber(value, out double number)
                ? number
                : throw new KeyNotFoundException($"'{key}' refers to '${{{reference}}}', which is {JsonText.ToCompact(value)}, not a number");
        }

        return step with
        {
            EqualsValue = step.HasEquals ? Template.Substitute(step.EqualsValue, saved) : null,
            Min = Limit("min", step.Min, step.MinReference),
            Max = Limit("max", step.Max, step.MaxReference),
        };
    }

    private static JsonObject RunExpect(ExpectStep written, JsonObject saved)
    {
        ExpectStep step;
        try
        {
            step = Resolved(written, saved);
        }
        catch (KeyNotFoundException error)
        {
            return Failed(new JsonObject { ["path"] = written.Path }, error.Message);
        }

        (bool ok, string message, JsonNode? actual) = Evaluate(step, saved);
        var entry = new JsonObject
        {
            ["path"] = step.Path,
            ["actual"] = actual?.DeepClone(),
            ["message"] = message,
            ["ok"] = ok,
        };
        if (step.HasEquals)
        {
            entry["equals"] = step.EqualsValue?.DeepClone();
        }

        if (step.Min is not null)
        {
            entry["min"] = step.Min;
        }

        if (step.Max is not null)
        {
            entry["max"] = step.Max;
        }

        if (step.Exists is not null)
        {
            entry["exists"] = step.Exists;
        }

        return entry;
    }

    private static JsonObject Failed(JsonObject entry, string message)
    {
        entry["ok"] = false;
        entry["message"] = message;
        return entry;
    }

    private static string Describe(ScenarioStep step) => step switch
    {
        CallStep call => $"call {call.Method}",
        ShotStep shot => $"shot {shot.Name}",
        ExpectStep expect => $"expect {expect.Path}",
        _ => step.Type,
    };

    private static string Number(double value) => value.ToString("R", CultureInfo.InvariantCulture);
}
