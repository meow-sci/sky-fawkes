namespace FallingStar.Runtime;

/// <summary>
/// Console logging with the mod prefix. Per-frame code reports through <see cref="ReportOnce(string, Exception)"/>
/// so a failure that repeats every frame prints once per site, never once per frame.
/// </summary>
internal static class RuntimeLog
{
    private const string Prefix = "[falling-star] ";
    private static readonly HashSet<string> Sites = new(StringComparer.Ordinal);
    private static readonly object Gate = new();

    /// <summary>The newest reported problem, for the settings window.</summary>
    internal static string? LastError { get; private set; }

    internal static void Info(string message) => Console.WriteLine(Prefix + message);

    /// <summary>Always prints (rare events such as initialization failures).</summary>
    internal static void Report(string context, Exception error)
    {
        LastError = $"{context}: {error.Message}";
        Console.WriteLine($"{Prefix}{context}: {error}");
    }

    /// <summary>Prints the first failure of <paramref name="site"/> only; returns true when it printed.</summary>
    internal static bool ReportOnce(string site, Exception error)
    {
        LastError = $"{site}: {error.Message}";
        lock (Gate)
        {
            if (!Sites.Add(site)) return false;
        }

        Console.WriteLine($"{Prefix}{site} failed (further failures here are not logged): {error}");
        return true;
    }

    /// <summary>Prints <paramref name="message"/> the first time <paramref name="site"/> warns only.</summary>
    internal static bool WarnOnce(string site, string message)
    {
        lock (Gate)
        {
            if (!Sites.Add(site)) return false;
        }

        Console.WriteLine(Prefix + message);
        return true;
    }

    /// <summary>Forgets which sites have reported, so a new session logs its first failures again.</summary>
    internal static void Reset()
    {
        lock (Gate)
        {
            Sites.Clear();
        }

        LastError = null;
    }
}
