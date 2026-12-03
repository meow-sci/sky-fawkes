using System.Globalization;
using System.Text.Json.Nodes;
using KsaAgent.Common;
using KsaAgent.Imaging;
using KsaAgent.Logs;
using KsaAgent.Processes;

namespace KsaAgent.Commands;

internal sealed partial class Agent
{
    public static readonly string[] LogSources = ["game", "console", "stdout", "bridge"];

    public JsonObject ImageStats(string path)
    {
        string file = context.Resolve(path);
        JsonObject stats = ImageOps.Stats(Png.Load(file));
        stats.Insert(0, "ok", true);
        stats.Insert(1, "path", file);
        return stats;
    }

    /// <summary>Compares two same-size PNG files; with <paramref name="outPath"/>, also writes the picture of what changed.</summary>
    public JsonObject ImageDiff(string a, string b, string? outPath, int threshold = 12)
    {
        if (threshold is < 0 or > 255)
        {
            throw new AgentException(ErrorCodes.Usage, "--threshold must be between 0 and 255.");
        }

        string first = context.Resolve(a);
        string second = context.Resolve(b);
        (JsonObject stats, RgbaImage picture) = ImageOps.Diff(Png.Load(first), Png.Load(second), threshold);
        stats.Insert(0, "ok", true);
        stats.Insert(1, "a", first);
        stats.Insert(2, "b", second);
        string? written = null;
        if (outPath is not null)
        {
            written = PngOut(outPath);
            Png.Save(picture, written);
        }

        stats["out"] = written;
        return stats;
    }

    public JsonObject ImageCrop(string path, string rect, string outPath)
    {
        string[] parts = rect.Split(',', StringSplitOptions.TrimEntries);
        int[] values = new int[4];
        if (parts.Length != 4 || parts.Where((p, i) => !int.TryParse(p, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out values[i])).Any())
        {
            throw new AgentException(ErrorCodes.Usage, $"--rect must be x,y,width,height in pixels, not \"{rect}\".");
        }

        string file = context.Resolve(path);
        RgbaImage cropped = ImageOps.Crop(Png.Load(file), values[0], values[1], values[2], values[3]);
        string written = PngOut(outPath);
        Png.Save(cropped, written);
        return new JsonObject
        {
            ["ok"] = true,
            ["path"] = file,
            ["out"] = written,
            ["rect"] = new JsonObject { ["x"] = values[0], ["y"] = values[1], ["width"] = values[2], ["height"] = values[3] },
            ["width"] = cropped.Width,
            ["height"] = cropped.Height,
        };
    }

    /// <summary>
    /// Several PNG files as one labelled grid, so a set of pictures can be read and compared in one look. A label
    /// defaults to the file's name without its extension.
    /// </summary>
    public JsonObject ImageSheet(IReadOnlyList<string> paths, string outPath, int columns, int maxWidth, IReadOnlyList<string> labels)
    {
        if (labels.Count > 0 && labels.Count != paths.Count)
        {
            throw new AgentException(ErrorCodes.Usage, $"--labels names {labels.Count} picture(s), but {paths.Count} were given.");
        }

        if (maxWidth <= 0)
        {
            throw new AgentException(ErrorCodes.Usage, "--max-width must be a positive number of pixels.");
        }

        var cells = new List<SheetCell>();
        var pictures = new JsonArray();
        for (int i = 0; i < paths.Count; i++)
        {
            string file = context.Resolve(paths[i]);
            string label = labels.Count > 0 ? labels[i] : Path.GetFileNameWithoutExtension(file);
            cells.Add(new SheetCell(label, Png.Load(file)));
            pictures.Add(new JsonObject { ["path"] = file, ["label"] = label });
        }

        RgbaImage sheet = ContactSheet.Build(cells, columns, maxWidth);
        string written = PngOut(outPath);
        Png.Save(sheet, written);
        return new JsonObject
        {
            ["ok"] = true,
            ["out"] = written,
            ["width"] = sheet.Width,
            ["height"] = sheet.Height,
            ["columns"] = columns == 0 ? Math.Min(ContactSheet.DefaultColumns(cells.Count), cells.Count) : columns,
            ["pictures"] = pictures,
        };
    }

    /// <summary>Writes a copy no wider than <paramref name="maxWidth"/> (an image that is not wider is copied unchanged).</summary>
    public JsonObject ImageScale(string path, int maxWidth, string outPath)
    {
        if (maxWidth <= 0)
        {
            throw new AgentException(ErrorCodes.Usage, "--max-width must be a positive number of pixels.");
        }

        string file = context.Resolve(path);
        RgbaImage image = Png.Load(file);
        RgbaImage scaled = ImageOps.FitToWidth(image, maxWidth);
        string written = PngOut(outPath);
        Png.Save(scaled, written);
        return new JsonObject
        {
            ["ok"] = true,
            ["path"] = file,
            ["out"] = written,
            ["from"] = new JsonObject { ["width"] = image.Width, ["height"] = image.Height },
            ["width"] = scaled.Width,
            ["height"] = scaled.Height,
        };
    }

    /// <summary>
    /// The last lines of the game's newest log, the macOS console log, the run's standard output and the bridge's
    /// log, with colour escapes removed. <c>grep</c> keeps lines containing the text (any case) before the tail is
    /// taken; <c>sinceLaunch</c> drops what earlier runs wrote.
    /// </summary>
    public JsonObject Logs(LogsOptions options)
    {
        string[] sources = options.Source == "all" ? LogSources : [options.Source];
        if (!sources.All(LogSources.Contains))
        {
            throw new AgentException(ErrorCodes.Usage, $"--source must be one of {string.Join(", ", LogSources)} or all, not \"{options.Source}\".");
        }

        if (options.Tail < 0)
        {
            throw new AgentException(ErrorCodes.Usage, "--tail must not be negative (0 means every line).");
        }

        RunRecord? run = RunRecord.Load(Layout.RunFile);
        DateTime? since = options.SinceLaunch ? run?.StartedUtc.AddSeconds(-2) : null;
        var files = new JsonObject();
        var result = new JsonObject { ["ok"] = true, ["files"] = files };
        foreach (string source in sources)
        {
            (string? file, List<string> lines) = source switch
            {
                "game" => Read(LogFiles.NewestGameLog(Layout.GameLogsDir, since, options.SinceLaunch ? run?.GamePid : null)),
                "console" => ReadConsole(options.SinceLaunch ? run : null),
                "stdout" => Read(run?.StdoutLog is { Length: > 0 } stdout ? stdout : Layout.StdoutLog),
                _ => Read(Layout.BridgeLog, since),
            };
            if (options.Grep is { Length: > 0 } text)
            {
                lines = [.. lines.Where(l => l.Contains(text, StringComparison.OrdinalIgnoreCase))];
            }

            files[source] = file;
            result[source] = JsonText.Strings(LogFiles.Tail(lines, options.Tail));
        }

        return result;
    }

    private static (string? File, List<string> Lines) Read(string? file, DateTime? since = null)
    {
        if (file is null || !File.Exists(file) || (since is DateTime start && File.GetLastWriteTimeUtc(file) < start))
        {
            return (file is not null && File.Exists(file) ? file : null, []);
        }

        return (file, LogFiles.ReadLines(file));
    }

    /// <summary>console.log keeps growing across runs; with a run given, only what was written since its launch.</summary>
    private (string? File, List<string> Lines) ReadConsole(RunRecord? run)
    {
        if (!File.Exists(Layout.ConsoleLog))
        {
            return (null, []);
        }

        if (run is null)
        {
            return (Layout.ConsoleLog, LogFiles.ReadLines(Layout.ConsoleLog));
        }

        var follower = new LogFollower(Layout.ConsoleLog, run.ConsoleOffset);
        return (Layout.ConsoleLog, follower.ReadNew());
    }

    /// <summary>A new file name in the output folder: <c>&lt;home&gt;/out/&lt;prefix&gt;-&lt;UTC time&gt;.png</c>.</summary>
    public string DefaultOutFile(string prefix) =>
        Path.Combine(Layout.OutDir, $"{prefix}-{DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture)}.png");

    /// <summary>The PNG itself when it is at most 1280 pixels wide, else a scaled copy beside it (<c>&lt;name&gt;.small.png</c>).</summary>
    public string ScaledForModel(string path)
    {
        RgbaImage image = Png.Load(path);
        if (image.Width <= 1280)
        {
            return path;
        }

        string small = Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path) + ".small.png");
        Png.Save(ImageOps.FitToWidth(image, 1280), small);
        return small;
    }

    private string PngOut(string path)
    {
        string file = context.Resolve(path);
        if (!string.Equals(Path.GetExtension(file), ".png", StringComparison.OrdinalIgnoreCase))
        {
            throw new AgentException(ErrorCodes.Usage, $"The output file must end in .png: {file}");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        return file;
    }
}
