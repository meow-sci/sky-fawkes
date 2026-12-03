using System.Text.Json.Nodes;
using KsaAgent.Common;

namespace KsaAgent.Deployment;

/// <summary>What a copy changed. Paths are relative, with forward slashes.</summary>
internal sealed record SyncResult(List<string> Added, List<string> Updated, List<string> Removed, int Unchanged)
{
    public bool Changed => Added.Count + Updated.Count + Removed.Count > 0;

    public JsonObject ToJson() => new()
    {
        ["added"] = JsonText.Strings(Added),
        ["updated"] = JsonText.Strings(Updated),
        ["removed"] = JsonText.Strings(Removed),
        ["unchanged"] = Unchanged,
    };
}

/// <summary>
/// Copies folders into the instance. A file is copied only when its content differs, so an unchanged deploy writes
/// nothing. Folder metadata that desktop file managers leave behind (.DS_Store, Thumbs.db, desktop.ini) is never
/// copied, and is only deleted together with a folder that is being removed.
/// </summary>
internal static class FolderSync
{
    private static readonly EnumerationOptions AllFiles = new()
    {
        RecurseSubdirectories = true,
        // The default skips hidden files, and on Unix every name starting with '.' counts as hidden.
        AttributesToSkip = 0,
        IgnoreInaccessible = false,
        ReturnSpecialDirectories = false,
    };

    /// <summary>
    /// Makes <paramref name="destination"/> an exact copy of <paramref name="source"/>: adds and updates files and
    /// removes files and folders that are not in the source, except the relative paths in <paramref name="keep"/>.
    /// </summary>
    /// <remarks>
    /// Removals happen before copies, and names are compared exactly (ordinal). On a case-insensitive file system a
    /// file renamed only in case is therefore removed under its old name and then copied under its new one, instead
    /// of being kept with the old spelling or, worse, deleted after the copy.
    /// </remarks>
    public static SyncResult Mirror(string source, string destination, IReadOnlySet<string>? keep = null)
    {
        Dictionary<string, string> wanted = Files(source);
        var removed = new List<string>();
        if (Directory.Exists(destination))
        {
            foreach ((string relative, string path) in Files(destination))
            {
                if (!wanted.ContainsKey(relative) && keep?.Contains(relative) != true)
                {
                    File.SetAttributes(path, FileAttributes.Normal);
                    File.Delete(path);
                    removed.Add(relative);
                }
            }

            var wantedFolders = new HashSet<string>(wanted.Keys.Concat(keep ?? new HashSet<string>()).SelectMany(Parents), StringComparer.Ordinal);
            // Deepest first, so a folder is empty by the time it is checked.
            foreach (string folder in Directory.GetDirectories(destination, "*", AllFiles).OrderByDescending(f => f.Length))
            {
                string relative = Relative(destination, folder);
                if (!wantedFolders.Contains(relative) && !Directory.EnumerateFileSystemEntries(folder).Any(IsPresentFile))
                {
                    DeleteFolder(folder);
                }
            }
        }

        SyncResult copied = Copy(wanted, destination);
        removed.Sort(StringComparer.Ordinal);
        return copied with { Removed = removed };
    }

    /// <summary>
    /// Copies every file of <paramref name="source"/> into <paramref name="destination"/> and leaves files that are
    /// only in the destination alone (the game keeps its own files there).
    /// </summary>
    public static SyncResult CopyOver(string source, string destination) => Copy(Files(source), destination);

    /// <summary>True when both files exist and hold the same bytes.</summary>
    public static bool SameContent(string a, string b)
    {
        var first = new FileInfo(a);
        var second = new FileInfo(b);
        if (!first.Exists || !second.Exists || first.Length != second.Length)
        {
            return false;
        }

        using FileStream left = new(a, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using FileStream right = new(b, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        byte[] x = new byte[81920];
        byte[] y = new byte[81920];
        while (true)
        {
            int read = left.ReadAtLeast(x, x.Length, throwOnEndOfStream: false);
            int other = right.ReadAtLeast(y, y.Length, throwOnEndOfStream: false);
            if (read != other || !x.AsSpan(0, read).SequenceEqual(y.AsSpan(0, other)))
            {
                return false;
            }

            if (read == 0)
            {
                return true;
            }
        }
    }

    /// <summary>The differences that a <see cref="Mirror"/> would make, without changing anything.</summary>
    public static SyncResult Compare(string source, string destination)
    {
        Dictionary<string, string> wanted = Files(source);
        Dictionary<string, string> present = Directory.Exists(destination) ? Files(destination) : [];
        var added = new List<string>();
        var updated = new List<string>();
        int unchanged = 0;
        foreach ((string relative, string path) in wanted.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (!present.TryGetValue(relative, out string? other))
            {
                added.Add(relative);
            }
            else if (!SameContent(path, other))
            {
                updated.Add(relative);
            }
            else
            {
                unchanged++;
            }
        }

        List<string> removed = [.. present.Keys.Where(k => !wanted.ContainsKey(k)).Order(StringComparer.Ordinal)];
        return new SyncResult(added, updated, removed, unchanged);
    }

    public static bool IsIgnored(string name) =>
        name.Equals(".DS_Store", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase);

    /// <summary>Deletes a folder tree, clearing read-only flags first (Windows refuses to delete read-only files).</summary>
    public static void DeleteFolder(string folder)
    {
        foreach (string file in Directory.EnumerateFiles(folder, "*", AllFiles))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        Directory.Delete(folder, recursive: true);
    }

    private static SyncResult Copy(Dictionary<string, string> files, string destination)
    {
        var added = new List<string>();
        var updated = new List<string>();
        int unchanged = 0;
        foreach ((string relative, string path) in files.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            string target = Path.Combine(destination, relative.Replace('/', Path.DirectorySeparatorChar));
            bool exists = File.Exists(target);
            if (exists && SameContent(path, target))
            {
                unchanged++;
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            if (exists)
            {
                File.SetAttributes(target, FileAttributes.Normal);
            }

            Replace(path, target, relative);
            (exists ? updated : added).Add(relative);
        }

        return new SyncResult(added, updated, [], unchanged);
    }

    /// <summary>
    /// Copies to a temporary file beside the target, then renames it over the target. A rename replaces the file
    /// as a whole: a running game that has the old file mapped (a mod's DLL, with <c>deploy --force</c>) keeps the
    /// old one, and it is never left half-written. Windows refuses to replace a DLL that is loaded; that failure
    /// names the file and the reason.
    /// </summary>
    private static void Replace(string source, string target, string relative)
    {
        string temporary = Path.Combine(Path.GetDirectoryName(target)!, $".{Path.GetFileName(target)}.{Guid.NewGuid():N}.partial");
        try
        {
            File.Copy(source, temporary, overwrite: true);
            File.Move(temporary, target, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            try
            {
                File.Delete(temporary);
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
                // The original failure is the one worth reporting.
            }

            throw new Commands.AgentException(Commands.ErrorCodes.Io,
                $"Could not replace {target} ({relative}): {error.Message}. If the game is running it may have the file loaded; stop it first ('ksa-agent stop').");
        }
    }

    private static Dictionary<string, string> Files(string root)
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!Directory.Exists(root))
        {
            return files;
        }

        foreach (string path in Directory.EnumerateFiles(root, "*", AllFiles))
        {
            if (!IsIgnored(Path.GetFileName(path)))
            {
                files[Relative(root, path)] = path;
            }
        }

        return files;
    }

    private static bool IsPresentFile(string path) => !IsIgnored(Path.GetFileName(path));

    private static IEnumerable<string> Parents(string relative)
    {
        for (int slash = relative.LastIndexOf('/'); slash > 0; slash = relative.LastIndexOf('/', slash - 1))
        {
            yield return relative[..slash];
        }
    }

    private static string Relative(string root, string path) => Path.GetRelativePath(root, path).Replace('\\', '/');
}
