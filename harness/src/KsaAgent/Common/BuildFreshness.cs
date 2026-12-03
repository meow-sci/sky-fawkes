namespace KsaAgent.Common;

/// <summary>
/// Whether a built controller is older than the sources beside it. The shell wrapper rebuilds a stale controller
/// before running it, but the Windows wrapper, a direct <c>dotnet ksa-agent.dll</c> and a long-running MCP server
/// do not, so <c>doctor</c> says when what is running is not what the sources say.
/// </summary>
internal static class BuildFreshness
{
    /// <summary>
    /// The folder holding the controller's source folders when the build sits where the project puts it
    /// (<c>&lt;harness&gt;/artifacts/bin</c>, sources in <c>&lt;harness&gt;/src</c>); null for a copy elsewhere.
    /// </summary>
    public static string? SourceRoot(string buildFile)
    {
        string? bin = Path.GetDirectoryName(Path.GetFullPath(buildFile));
        string? harness = bin is null ? null : Path.GetDirectoryName(Path.GetDirectoryName(bin));
        if (harness is null)
        {
            return null;
        }

        string root = Path.Combine(harness, "src");
        return File.Exists(Path.Combine(root, "KsaAgent", "KsaAgent.csproj")) ? root : null;
    }

    /// <summary>The newest source file written after the build, or null when the build is current.</summary>
    public static string? NewerSource(string buildFile, IEnumerable<string> sourceFolders)
    {
        DateTime built = File.GetLastWriteTimeUtc(buildFile);
        string? newest = null;
        DateTime newestTime = built;
        foreach (string folder in sourceFolders.Where(Directory.Exists))
        {
            foreach (string file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            {
                if (!IsSource(file, folder))
                {
                    continue;
                }

                DateTime written = File.GetLastWriteTimeUtc(file);
                if (written > newestTime)
                {
                    (newest, newestTime) = (file, written);
                }
            }
        }

        return newest;
    }

    private static bool IsSource(string file, string folder)
    {
        string extension = Path.GetExtension(file);
        if (!extension.Equals(".cs", StringComparison.OrdinalIgnoreCase) && !extension.Equals(".csproj", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string[] parts = Path.GetRelativePath(folder, file).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return !parts.Any(p => p is "obj" or "bin");
    }
}
