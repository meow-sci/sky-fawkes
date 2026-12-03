using System.Text;
using System.Text.RegularExpressions;

namespace KsaAgent.Logs;

/// <summary>
/// Reads the logs of a run: the game's own log, the macOS port's console log, the launched process's standard
/// output and the bridge's log. Files are opened with full sharing, because the game is usually still writing them.
/// </summary>
internal static partial class LogFiles
{
    /// <summary>How much of the end of a file is read at most; older lines of a huge log are not needed.</summary>
    public const long MaxBytes = 32L * 1024 * 1024;

    public const string GameLogPattern = "KittenSpaceAgency*.log";

    /// <summary>Lines that always mean the run is broken.</summary>
    public static readonly string[] BadLines =
    [
        // settings.toml did not parse: the game fell back to fullscreen defaults with blocking windows.
        "error failed to load settings file",
        // StarMap could not start a mod.
        "Failed to initialize mod",
        // A mod folder that manifest.toml does not list: the game stops at a "MOD FOUND" window.
        "Found local orphaned mod",
    ];

    public static string StripAnsi(string line) => AnsiPattern().Replace(line, string.Empty);

    /// <summary>The file's lines without colour escapes (the last <see cref="MaxBytes"/> of it at most); empty when it is missing.</summary>
    public static List<string> ReadLines(string path)
    {
        if (!File.Exists(path))
        {
            return [];
        }

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            bool cut = stream.Length > MaxBytes;
            if (cut)
            {
                stream.Seek(-MaxBytes, SeekOrigin.End);
            }

            using var reader = new StreamReader(stream, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true);
            List<string> lines = Split(reader.ReadToEnd());
            if (cut && lines.Count > 0)
            {
                // The first line starts in the middle.
                lines.RemoveAt(0);
            }

            return lines;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>
    /// The game log of a run: the one whose name ends in the game's process id when that is known (the game names
    /// its logs <c>KittenSpaceAgency.&lt;time&gt;.&lt;pid&gt;.log</c>), else the newest by last write time; optionally
    /// only one written at or after <paramref name="since"/>.
    /// </summary>
    public static string? NewestGameLog(string logsDir, DateTime? since = null, int? pid = null)
    {
        if (!Directory.Exists(logsDir))
        {
            return null;
        }

        FileInfo[] logs = [.. new DirectoryInfo(logsDir).GetFiles(GameLogPattern)
            .Where(f => since is not DateTime start || f.LastWriteTimeUtc >= start)
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .ThenByDescending(f => f.Name, StringComparer.Ordinal)];
        FileInfo? own = pid is int id ? logs.FirstOrDefault(f => f.Name.EndsWith($".{id}.log", StringComparison.Ordinal)) : null;
        return (own ?? logs.FirstOrDefault())?.FullName;
    }

    public static List<string> Tail(IReadOnlyList<string> lines, int count) =>
        count <= 0 || lines.Count <= count ? [.. lines] : [.. lines.Skip(lines.Count - count)];

    /// <summary>StarMap's "Loaded mod: &lt;id&gt; ..." lines, in order, each id once.</summary>
    public static List<string> LoadedMods(IEnumerable<string> lines)
    {
        var mods = new List<string>();
        foreach (string line in lines)
        {
            Match match = LoadedModPattern().Match(line);
            if (match.Success && !mods.Contains(match.Groups["id"].Value))
            {
                mods.Add(match.Groups["id"].Value);
            }
        }

        return mods;
    }

    public static string? FindBadLine(IEnumerable<string> lines) =>
        lines.FirstOrDefault(line => BadLines.Any(bad => line.Contains(bad, StringComparison.Ordinal)));

    internal static List<string> Split(string text)
    {
        var lines = new List<string>(text.Split('\n').Select(line => StripAnsi(line.TrimEnd('\r'))));
        if (lines.Count > 0 && lines[^1].Length == 0)
        {
            lines.RemoveAt(lines.Count - 1);
        }

        return lines;
    }

    // CSI sequences (colours, cursor moves) and OSC sequences (titles, links) as terminals use them.
    [GeneratedRegex(@"\x1B\[[0-?]*[ -/]*[@-~]|\x1B\][^\x07\x1B]*(\x07|\x1B\\)|\x1B[@-Z\\-_]")]
    private static partial Regex AnsiPattern();

    [GeneratedRegex(@"Loaded mod: (?<id>[^\s']+)")]
    private static partial Regex LoadedModPattern();
}

/// <summary>
/// Follows a log file as it grows, returning only complete new lines. A file that shrinks was replaced or
/// truncated by a new run and is read again from its start.
/// </summary>
internal sealed class LogFollower(string path, long startOffset = 0)
{
    private readonly MemoryStream _partial = new();
    private long _offset = startOffset;

    public string Path { get; } = path;

    /// <summary>The current length of <paramref name="path"/>, so following can start after what is already there.</summary>
    public static long LengthOf(string path)
    {
        try
        {
            return File.Exists(path) ? new FileInfo(path).Length : 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    public List<string> ReadNew()
    {
        if (!File.Exists(Path))
        {
            return [];
        }

        try
        {
            using var stream = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long length = stream.Length;
            if (length < _offset)
            {
                _offset = 0;
                _partial.SetLength(0);
            }

            // Bytes, not text, are counted, so a character split across two reads is decoded whole later.
            _offset = Math.Max(_offset, length - LogFiles.MaxBytes);
            byte[] fresh = new byte[length - _offset];
            stream.Seek(_offset, SeekOrigin.Begin);
            int read = stream.ReadAtLeast(fresh, fresh.Length, throwOnEndOfStream: false);
            _offset += read;
            _partial.Write(fresh, 0, read);
            if (_partial.Length == 0)
            {
                return [];
            }

            byte[] all = _partial.GetBuffer();
            int last = Array.LastIndexOf(all, (byte)'\n', (int)_partial.Length - 1, (int)_partial.Length);
            if (last < 0)
            {
                return [];
            }

            string complete = Encoding.UTF8.GetString(all, 0, last + 1);
            byte[] rest = all[(last + 1)..(int)_partial.Length];
            _partial.SetLength(0);
            _partial.Write(rest);
            return LogFiles.Split(complete);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}
