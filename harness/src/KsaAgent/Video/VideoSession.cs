using System.Text.Json.Nodes;
using KsaAgent.Common;

namespace KsaAgent.Video;

/// <summary>
/// What one <c>video</c> command leaves for the next, in <c>&lt;home&gt;/video/session.json</c>: the OBS process the
/// harness started (so only that one is ever quit), the profile and scene collection that were current before the
/// harness switched (so they are restored even when the command that switched failed or was killed half-way), and
/// the recording that runs (so <c>video stop</c>, a separate command, knows where its file goes).
/// </summary>
internal sealed class VideoSession
{
    public int? ObsPid { get; set; }

    public DateTime? ObsStartUtc { get; set; }

    public string? PreviousProfile { get; set; }

    public string? PreviousSceneCollection { get; set; }

    public bool Recording { get; set; }

    public DateTime? RecordingStartedUtc { get; set; }

    /// <summary>Where <c>video stop</c> moves the file; null keeps it where OBS wrote it.</summary>
    public string? Out { get; set; }

    public string? Directory { get; set; }

    public string? Source { get; set; }

    public int? Fps { get; set; }

    public int? Width { get; set; }

    public int? Height { get; set; }

    public ObsProcess? StartedObs => ObsPid is int pid && ObsStartUtc is DateTime start ? new ObsProcess(pid, start) : null;

    public bool IsEmpty => ObsPid is null && PreviousProfile is null && PreviousSceneCollection is null && !Recording;

    public static VideoSession Load(string file)
    {
        if (!File.Exists(file))
        {
            return new VideoSession();
        }

        JsonObject? json;
        try
        {
            json = JsonNode.Parse(File.ReadAllText(file)) as JsonObject;
        }
        catch (Exception error) when (error is IOException or System.Text.Json.JsonException)
        {
            json = null;
        }

        if (json is null)
        {
            return new VideoSession();
        }

        return new VideoSession
        {
            ObsPid = (int?)json["obs"]?["pid"],
            ObsStartUtc = JsonText.ParseTimestamp((string?)json["obs"]?["startUtc"]),
            PreviousProfile = (string?)json["previous"]?["profile"],
            PreviousSceneCollection = (string?)json["previous"]?["sceneCollection"],
            Recording = (bool?)json["recording"]?["active"] == true,
            RecordingStartedUtc = JsonText.ParseTimestamp((string?)json["recording"]?["startedUtc"]),
            Out = (string?)json["recording"]?["out"],
            Directory = (string?)json["recording"]?["directory"],
            Source = (string?)json["recording"]?["source"],
            Fps = (int?)json["recording"]?["fps"],
            Width = (int?)json["recording"]?["width"],
            Height = (int?)json["recording"]?["height"],
        };
    }

    /// <summary>Writes the file, or deletes it when nothing is left to remember.</summary>
    public void Save(string file)
    {
        if (IsEmpty)
        {
            if (File.Exists(file))
            {
                File.Delete(file);
            }

            return;
        }

        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        string temporary = file + ".tmp";
        File.WriteAllText(temporary, JsonText.ToIndented(ToJson()) + "\n");
        File.Move(temporary, file, overwrite: true);
    }

    public void ForgetRecording()
    {
        Recording = false;
        RecordingStartedUtc = null;
        Out = null;
        Directory = null;
        Source = null;
        Fps = null;
        Width = null;
        Height = null;
    }

    public JsonObject ToJson() => new()
    {
        ["obs"] = ObsPid is null ? null : new JsonObject
        {
            ["startedByHarness"] = true,
            ["pid"] = ObsPid,
            ["startUtc"] = ObsStartUtc is DateTime start ? JsonText.Timestamp(start) : null,
        },
        ["previous"] = PreviousProfile is null && PreviousSceneCollection is null ? null : new JsonObject
        {
            ["profile"] = PreviousProfile,
            ["sceneCollection"] = PreviousSceneCollection,
        },
        ["recording"] = !Recording ? null : new JsonObject
        {
            ["active"] = true,
            ["startedUtc"] = RecordingStartedUtc is DateTime begun ? JsonText.Timestamp(begun) : null,
            ["out"] = Out,
            ["directory"] = Directory,
            ["source"] = Source,
            ["fps"] = Fps,
            ["width"] = Width,
            ["height"] = Height,
        },
    };
}
