using System.Text.Json;
using System.Text.Json.Nodes;
using KsaAgent.Common;

namespace KsaAgent.Processes;

/// <summary>
/// The current or last run of an instance, kept in <c>&lt;home&gt;/runs/&lt;instance&gt;.json</c>. It is the only
/// thing that ever names a process for <c>stop</c> to end: the controller never looks processes up by name.
/// </summary>
internal sealed class RunRecord
{
    public const string Running = "running";
    public const string Stopped = "stopped";

    public required string Instance { get; init; }

    /// <summary><see cref="Running"/> from launch until a <c>stop</c>; <see cref="Stopped"/> after it.</summary>
    public required string State { get; set; }

    /// <summary>The process the controller started (the game on Unix, cmd.exe on Windows).</summary>
    public required int LauncherPid { get; init; }

    public required DateTime LauncherStartUtc { get; init; }

    /// <summary>The game's process once known: at launch on Unix, from the bridge's endpoint file on Windows.</summary>
    public int? GamePid { get; set; }

    public DateTime? GameStartUtc { get; set; }

    public required DateTime StartedUtc { get; init; }

    public required IReadOnlyList<string> CommandLine { get; init; }

    public required string WorkingDirectory { get; init; }

    public required string StdoutLog { get; init; }

    public required string HostKind { get; init; }

    public required string Strategy { get; init; }

    /// <summary>The launch profile the settings and environment came from; empty for none.</summary>
    public required string Profile { get; init; }

    /// <summary>The length of the macOS port's console.log at launch: what came before belongs to earlier runs.</summary>
    public long ConsoleOffset { get; init; }

    public DateTime? StoppedUtc { get; set; }

    /// <summary>How the run ended when <c>stop</c> ended it: "quit", "killed" or "already-exited".</summary>
    public string? StopReason { get; set; }

    public JsonObject ToJson() => new()
    {
        ["instance"] = Instance,
        ["state"] = State,
        ["profile"] = Profile,
        ["launcherPid"] = LauncherPid,
        ["launcherStartUtc"] = JsonText.Timestamp(LauncherStartUtc),
        ["gamePid"] = GamePid,
        ["gameStartUtc"] = GameStartUtc is { } game ? JsonText.Timestamp(game) : null,
        ["startedUtc"] = JsonText.Timestamp(StartedUtc),
        ["commandLine"] = JsonText.Strings(CommandLine),
        ["cwd"] = WorkingDirectory,
        ["stdoutLog"] = StdoutLog,
        ["host"] = HostKind,
        ["strategy"] = Strategy,
        ["consoleOffset"] = ConsoleOffset,
        ["stoppedUtc"] = StoppedUtc is { } stopped ? JsonText.Timestamp(stopped) : null,
        ["stopReason"] = StopReason,
    };

    /// <summary>The record, or null when there is none or it cannot be read (a damaged record is treated as no run).</summary>
    public static RunRecord? Load(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject json)
            {
                return null;
            }

            return new RunRecord
            {
                Instance = (string?)json["instance"] ?? string.Empty,
                State = (string?)json["state"] ?? Stopped,
                Profile = (string?)json["profile"] ?? string.Empty,
                LauncherPid = (int?)json["launcherPid"] ?? 0,
                LauncherStartUtc = JsonText.ParseTimestamp((string?)json["launcherStartUtc"]) ?? DateTime.MinValue,
                GamePid = (int?)json["gamePid"],
                GameStartUtc = JsonText.ParseTimestamp((string?)json["gameStartUtc"]),
                StartedUtc = JsonText.ParseTimestamp((string?)json["startedUtc"]) ?? DateTime.MinValue,
                CommandLine = [.. (json["commandLine"] as JsonArray ?? []).Select(n => (string?)n ?? string.Empty)],
                WorkingDirectory = (string?)json["cwd"] ?? string.Empty,
                StdoutLog = (string?)json["stdoutLog"] ?? string.Empty,
                HostKind = (string?)json["host"] ?? string.Empty,
                Strategy = (string?)json["strategy"] ?? string.Empty,
                ConsoleOffset = (long?)json["consoleOffset"] ?? 0,
                StoppedUtc = JsonText.ParseTimestamp((string?)json["stoppedUtc"]),
                StopReason = (string?)json["stopReason"],
            };
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException or IOException)
        {
            return null;
        }
    }

    /// <summary>Written under a temporary name and renamed, so a reader never sees half a record.</summary>
    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonText.ToIndented(ToJson()));
        File.Move(temporary, path, overwrite: true);
    }
}
