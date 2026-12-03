using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using KsaAgent.Common;
using KsaAgent.Configuration;

namespace KsaAgent.Video;

/// <summary>A rectangle of a video frame, in pixels.</summary>
internal sealed record PixelRect(int X, int Y, int Width, int Height);

/// <summary>
/// ffmpeg and ffprobe: where they are, the arguments the harness runs them with, and reading what they print.
/// Everything here is a pure function so the checks can compare it exactly.
/// </summary>
internal static partial class FfmpegTools
{
    /// <summary>
    /// The program: in the configured folder (or the configured file itself), on PATH, then in the folders package
    /// managers put it in (a program started from a desktop app on macOS often has a PATH without them).
    /// </summary>
    public static string? Find(string name, string os, string configured, Func<string, string?> environment, Func<string, bool> fileExists)
    {
        string file = os == HostResolver.Windows ? name + ".exe" : name;
        if (configured.Length > 0)
        {
            string direct = Path.GetFileNameWithoutExtension(configured).Equals(name, StringComparison.OrdinalIgnoreCase) ? configured : Path.Combine(configured, file);
            if (fileExists(direct))
            {
                return direct;
            }

            // A configured ffmpeg names the folder its ffprobe is in too.
            string sibling = Path.Combine(Path.GetDirectoryName(configured) ?? configured, file);
            return fileExists(sibling) ? sibling : null;
        }

        if (HostResolver.FindOnPath(file, os, environment, fileExists) is { } onPath)
        {
            return onPath;
        }

        string[] usual = os switch
        {
            HostResolver.MacOs => ["/opt/homebrew/bin", "/usr/local/bin", "/opt/local/bin"],
            HostResolver.Windows => [
                Path.Combine(environment("LOCALAPPDATA") ?? string.Empty, "Microsoft", "WinGet", "Links"),
                Path.Combine(environment("ProgramFiles") ?? string.Empty, "ffmpeg", "bin"),
                Path.Combine(environment("USERPROFILE") ?? string.Empty, "scoop", "shims"),
                Path.Combine(environment("ProgramData") ?? string.Empty, "chocolatey", "bin")],
            _ => ["/usr/bin", "/usr/local/bin", "/snap/bin"],
        };
        return usual.Select(folder => Path.Combine(folder, file)).FirstOrDefault(path => Path.IsPathRooted(path) && fileExists(path));
    }

    /// <summary>
    /// ffmpeg's arguments for <c>video frames</c>: seek accurately to <paramref name="at"/> seconds keeping the
    /// file's own timestamps, take every <paramref name="every"/>-th frame from there, optionally crop, print each
    /// frame's timestamp (showinfo), and write <paramref name="count"/> PNGs with no frame dropped or repeated.
    /// </summary>
    /// <param name="pattern">The output file pattern, such as <c>dir/frame-%03d.png</c>.</param>
    public static List<string> FrameArguments(string input, double at, int count, int every, PixelRect? rect, string pattern)
    {
        var filters = new List<string>();
        if (every > 1)
        {
            filters.Add(string.Create(CultureInfo.InvariantCulture, $"select=not(mod(n\\,{every}))"));
        }

        if (rect is not null)
        {
            filters.Add(string.Create(CultureInfo.InvariantCulture, $"crop={rect.Width}:{rect.Height}:{rect.X}:{rect.Y}"));
        }

        filters.Add("showinfo");
        return
        [
            "-hide_banner", "-nostdin", "-loglevel", "info",
            "-ss", at.ToString("0.######", CultureInfo.InvariantCulture), "-copyts",
            "-i", input,
            "-map", "0:v:0", "-an", "-sn", "-dn",
            "-vf", string.Join(",", filters),
            "-fps_mode", "passthrough",
            "-frames:v", count.ToString(CultureInfo.InvariantCulture),
            "-start_number", "1",
            "-y", pattern,
        ];
    }

    /// <summary>The <c>pts_time</c> of every frame showinfo reported, in order.</summary>
    public static List<double> ParseShowInfoTimes(IEnumerable<string> lines)
    {
        var times = new List<double>();
        foreach (string line in lines)
        {
            if (!line.Contains("showinfo", StringComparison.Ordinal))
            {
                continue;
            }

            Match match = ShowInfoFrame().Match(line);
            if (match.Success && double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double time))
            {
                times.Add(time);
            }
        }

        return times;
    }

    /// <summary>ffprobe's arguments for one file: the first video stream's size and rates, the container's duration, and a packet count.</summary>
    public static List<string> ProbeArguments(string file) =>
    [
        "-v", "error",
        "-select_streams", "v:0",
        "-count_packets",
        "-show_entries", "stream=codec_name,width,height,avg_frame_rate,r_frame_rate,nb_read_packets:format=duration,format_name,size",
        "-of", "json",
        file,
    ];

    /// <summary>ffprobe's JSON as the harness reports it; null when it is not the expected shape.</summary>
    public static JsonObject? ParseProbe(string text)
    {
        JsonObject? json;
        try
        {
            json = JsonNode.Parse(text) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }

        JsonObject? stream = (json?["streams"] as JsonArray)?.FirstOrDefault() as JsonObject;
        JsonObject? format = json?["format"] as JsonObject;
        if (stream is null && format is null)
        {
            return null;
        }

        double? fps = Rate((string?)stream?["avg_frame_rate"]);
        return new JsonObject
        {
            ["codec"] = (string?)stream?["codec_name"],
            ["width"] = (int?)stream?["width"],
            ["height"] = (int?)stream?["height"],
            ["avgFrameRate"] = (string?)stream?["avg_frame_rate"],
            ["fps"] = fps is double value ? Math.Round(value, 3) : null,
            ["frames"] = int.TryParse((string?)stream?["nb_read_packets"], NumberStyles.None, CultureInfo.InvariantCulture, out int frames) ? frames : null,
            ["seconds"] = double.TryParse((string?)format?["duration"], NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds) ? Math.Round(seconds, 3) : null,
            ["container"] = (string?)format?["format_name"],
        };
    }

    /// <summary>"60/1" as 60, "30000/1001" as 29.97; null for "0/0" or anything unreadable.</summary>
    public static double? Rate(string? text)
    {
        string[] parts = (text ?? string.Empty).Split('/');
        if (parts.Length == 2 &&
            double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double numerator) &&
            double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double denominator) && denominator > 0 && numerator > 0)
        {
            return numerator / denominator;
        }

        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double plain) && plain > 0 ? plain : null;
    }

    /// <summary>A frame time as a sheet label: seconds with three decimals.</summary>
    public static string Label(double seconds) => seconds.ToString("0.000", CultureInfo.InvariantCulture) + "S";

    [GeneratedRegex(@"\bn:\s*\d+\s+pts:\s*-?\d+\s+pts_time:\s*(-?[0-9.]+(?:e[-+]?\d+)?)")]
    private static partial Regex ShowInfoFrame();
}
