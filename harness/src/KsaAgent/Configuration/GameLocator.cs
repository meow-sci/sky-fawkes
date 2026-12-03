using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace KsaAgent.Configuration;

/// <summary>Where the game was found, or everything that was tried when it was not.</summary>
/// <param name="Directory">The folder that holds KSA.dll, or null.</param>
/// <param name="FoundBy">How it was found: "KSA_GAME_DIR", "game.path", "search" or "conventional".</param>
/// <param name="Problem">Why an explicitly configured path was rejected; the search does not fall back in that case.</param>
internal sealed record GameSearch(string? Directory, string FoundBy, IReadOnlyList<string> Tried, string? Problem);

/// <summary>
/// Finds the game folder (the one that holds KSA.dll). An explicit path (KSA_GAME_DIR, then game.path) is used as
/// given and never silently replaced by a search result. Otherwise the search walks up from the project root
/// looking for a <c>ksa/</c> folder, then looks in the conventional install folders of the operating system.
/// </summary>
/// <remarks>
/// Each candidate folder is accepted in three shapes: it holds KSA.dll itself; it is a macOS app bundle whose
/// <c>Contents/Resources</c> holds KSA.dll; or it contains such an app bundle (any name ending in <c>.app</c>).
/// </remarks>
internal static partial class GameLocator
{
    public const string GameDll = "KSA.dll";

    /// <summary>
    /// Conventional install folders per operating system. The macOS port is an app bundle, and app bundles are
    /// installed in /Applications or ~/Applications. The game has no fixed install folder on Windows or Linux
    /// (it is unpacked wherever the player chooses), so nothing is guessed there.
    /// </summary>
    public static IReadOnlyList<string> ConventionalFolders(string os, Func<string, string?> environment)
    {
        if (os != HostResolver.MacOs)
        {
            return [];
        }

        string? home = environment("HOME");
        return string.IsNullOrEmpty(home) ? ["/Applications"] : ["/Applications", Path.Combine(home, "Applications")];
    }

    public static GameSearch Locate(AgentConfig config, IReadOnlyList<string> conventional)
    {
        var tried = new List<string>();
        if (config.GamePath.Length > 0)
        {
            string? found = Probe(config.GamePath, tried);
            return found is not null
                ? new GameSearch(found, config.GamePathSource, tried, null)
                : new GameSearch(null, config.GamePathSource, tried,
                    $"{config.GamePathSource} is set to {config.GamePath}, which has no {GameDll} (directly, in Contents/Resources, or in an app bundle inside it).");
        }

        for (DirectoryInfo? folder = new(config.ProjectRoot); folder is not null; folder = folder.Parent)
        {
            if (Probe(Path.Combine(folder.FullName, "ksa"), tried) is { } found)
            {
                return new GameSearch(found, "search", tried, null);
            }
        }

        foreach (string folder in conventional)
        {
            if (Probe(folder, tried) is { } found)
            {
                return new GameSearch(found, "conventional", tried, null);
            }
        }

        return new GameSearch(null, string.Empty, tried, null);
    }

    /// <summary>The game folder inside <paramref name="folder"/>, recording what was looked at in <paramref name="tried"/>.</summary>
    public static string? Probe(string folder, List<string> tried)
    {
        if (!Directory.Exists(folder))
        {
            tried.Add($"{folder}: no such folder");
            return null;
        }

        if (File.Exists(Path.Combine(folder, GameDll)))
        {
            return Path.GetFullPath(folder);
        }

        string resources = Path.Combine(folder, "Contents", "Resources");
        if (File.Exists(Path.Combine(resources, GameDll)))
        {
            return Path.GetFullPath(resources);
        }

        string[] bundles;
        try
        {
            bundles = Directory.GetDirectories(folder, "*.app");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            tried.Add($"{folder}: cannot be listed ({error.Message})");
            return null;
        }

        Array.Sort(bundles, StringComparer.Ordinal);
        foreach (string bundle in bundles)
        {
            string inside = Path.Combine(bundle, "Contents", "Resources");
            if (File.Exists(Path.Combine(inside, GameDll)))
            {
                return Path.GetFullPath(inside);
            }
        }

        tried.Add($"{folder}: no {GameDll} directly, in Contents/Resources, or in a *.app bundle inside it");
        return null;
    }

    /// <summary>
    /// The version the game reports (<c>v2026.11.25.5949</c>), read from KSA.dll's informational version the same
    /// way the game builds its own version text. Null when it cannot be read.
    /// </summary>
    public static string? ReadVersion(string gameDir)
    {
        try
        {
            string? text = FileVersionInfo.GetVersionInfo(Path.Combine(gameDir, GameDll)).ProductVersion;
            return text is null ? null : FormatVersion(text);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or BadImageFormatException)
        {
            return null;
        }
    }

    /// <summary>"2026.11.25.5949+abc" to "v2026.11.25.5949"; a suffix after '-' is kept, build metadata after '+' is not.</summary>
    public static string? FormatVersion(string text)
    {
        Match match = VersionPattern().Match(text.Trim());
        if (!match.Success)
        {
            return null;
        }

        string Part(string name) => int.Parse(match.Groups[name].Value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
        string suffix = match.Groups["suffix"].Success ? "-" + match.Groups["suffix"].Value : string.Empty;
        return $"v{Part("a")}.{Part("b")}.{Part("c")}.{Part("d")}{suffix}";
    }

    [GeneratedRegex(@"^v?(?<a>\d+)\.(?<b>\d+)\.(?<c>\d+)\.(?<d>\d+)(?:-(?<suffix>[^+]+))?(?:\+.*)?$")]
    private static partial Regex VersionPattern();
}
