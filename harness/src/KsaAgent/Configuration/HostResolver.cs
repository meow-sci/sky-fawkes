namespace KsaAgent.Configuration;

/// <summary>The program that runs StarMap, and the arguments that come before the game's own arguments.</summary>
/// <param name="Kind">"dotnet", "starmap.exe" or "mac-launcher".</param>
/// <param name="Executable">Absolute path of the program, or null when it cannot be found.</param>
/// <param name="LeadingArgs">Arguments before <c>-InstancePath</c>: the loader's dll for the dotnet-style hosts.</param>
/// <param name="Problem">Why the host cannot run, or null.</param>
internal sealed record HostInfo(string Kind, string? Executable, IReadOnlyList<string> LeadingArgs, string? Problem);

/// <summary>
/// Chooses how StarMap is started on each operating system. This is decided here, as a pure function, so every
/// branch can be checked on any machine.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Windows: StarMap's own apphost, <c>StarMap.exe</c>.</item>
/// <item>macOS with the community port: the port's native launcher <c>&lt;game&gt;/KSA</c> runs <c>StarMap.dll</c>,
/// because it brings the .NET runtime and environment the port needs; a plain <c>dotnet</c> would not work there.</item>
/// <item>Everything else: <c>dotnet StarMap.dll</c>, with dotnet found through DOTNET_ROOT, then PATH.</item>
/// </list>
/// </remarks>
internal static class HostResolver
{
    public const string Windows = "windows";
    public const string MacOs = "macos";
    public const string Linux = "linux";

    public const string DotnetHost = "dotnet";
    public const string StarMapExeHost = "starmap.exe";
    public const string MacLauncherHost = "mac-launcher";

    public static string CurrentOs => OperatingSystem.IsWindows() ? Windows : OperatingSystem.IsMacOS() ? MacOs : Linux;

    public static HostInfo Resolve(string os, string? gameDir, string starMapDir, Func<string, string?> environment, Func<string, bool> fileExists)
    {
        string starMapDll = Path.Combine(starMapDir, "StarMap.dll");
        if (os == Windows)
        {
            string exe = Path.Combine(starMapDir, "StarMap.exe");
            return new HostInfo(StarMapExeHost, exe, [], fileExists(exe) ? null : $"{exe} does not exist; run 'ksa-agent setup'.");
        }

        if (os == MacOs && gameDir is not null && fileExists(Path.Combine(gameDir, "KSA")))
        {
            return new HostInfo(MacLauncherHost, Path.Combine(gameDir, "KSA"), [starMapDll], null);
        }

        string? dotnet = FindDotnet(os, environment, fileExists);
        return new HostInfo(DotnetHost, dotnet, [starMapDll],
            dotnet is null ? "No dotnet found in DOTNET_ROOT or on PATH; install the .NET 10 runtime or set DOTNET_ROOT." : null);
    }

    /// <summary>The dotnet program: DOTNET_ROOT first (it names the install the user chose), then PATH.</summary>
    public static string? FindDotnet(string os, Func<string, string?> environment, Func<string, bool> fileExists)
    {
        string name = os == Windows ? "dotnet.exe" : "dotnet";
        string? root = environment("DOTNET_ROOT");
        if (!string.IsNullOrWhiteSpace(root) && fileExists(Path.Combine(root, name)))
        {
            return Path.Combine(root, name);
        }

        return FindOnPath(name, os, environment, fileExists);
    }

    public static string? FindOnPath(string name, string os, Func<string, string?> environment, Func<string, bool> fileExists)
    {
        string? path = environment("PATH");
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }

        char separator = os == Windows ? ';' : ':';
        foreach (string folder in path.Split(separator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string candidate = Path.Combine(folder.Trim('"'), name);
            if (fileExists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }
}
