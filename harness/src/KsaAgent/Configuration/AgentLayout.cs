using KsaAgent.Protocol;

namespace KsaAgent.Configuration;

/// <summary>
/// Every path the harness reads or writes, derived from the configuration in one place:
/// <code>
/// &lt;home&gt;/downloads/StarMap-&lt;ver&gt;.zip
/// &lt;home&gt;/starmap/&lt;ver&gt;/...                 the unpacked loader; StarMapConfig.json is written at each launch
/// &lt;home&gt;/instances/&lt;name&gt;/...              the game's user-data folder for this instance
/// &lt;home&gt;/runs/&lt;instance&gt;.json             the current or last run of the instance
/// &lt;home&gt;/runs/&lt;instance&gt;.stdout.log       standard output and error of the launched process
/// &lt;home&gt;/out/                             screenshots and scenario output
/// &lt;home&gt;/out/video/                       recordings
/// &lt;home&gt;/video/session.json               the OBS process and settings the video commands left for the next one
/// </code>
/// </summary>
internal sealed class AgentLayout
{
    public AgentLayout(AgentConfig config)
    {
        Home = config.Home;
        Instance = config.Instance;
        Downloads = Path.Combine(Home, "downloads");
        StarMapRoot = Path.Combine(Home, "starmap");
        InstanceDir = Path.Combine(Home, "instances", config.Instance);
        RunsDir = Path.Combine(Home, "runs");
        OutDir = Path.Combine(Home, "out");
    }

    public string Home { get; }

    public string Instance { get; }

    public string Downloads { get; }

    public string StarMapRoot { get; }

    public string InstanceDir { get; }

    public string RunsDir { get; }

    public string OutDir { get; }

    public string RunFile => Path.Combine(RunsDir, Instance + ".json");

    public string StdoutLog => Path.Combine(RunsDir, Instance + ".stdout.log");

    /// <summary>Held while a command changes the instance, so two commands never launch or deploy it at once.</summary>
    public string LockFile => Path.Combine(RunsDir, Instance + ".lock");

    public string ModsDir => Path.Combine(InstanceDir, "mods");

    public string SettingsFile => Path.Combine(InstanceDir, "settings.toml");

    public string ManifestFile => Path.Combine(InstanceDir, "manifest.toml");

    public string BridgeStateDir => Path.Combine(InstanceDir, BridgeProtocol.StateFolder);

    public string EndpointFile => Path.Combine(BridgeStateDir, BridgeProtocol.EndpointFile);

    public string BridgeLog => Path.Combine(BridgeStateDir, "bridge.log");

    public string GameLogsDir => Path.Combine(InstanceDir, "logs");

    /// <summary>The macOS port's launcher writes the process's own output here when it is not attached to a terminal.</summary>
    public string ConsoleLog => Path.Combine(GameLogsDir, "console.log");

    /// <summary>The video commands' state: <c>session.json</c>, a lock, and OBS's output when the harness starts it.</summary>
    public string VideoStateDir => Path.Combine(Home, "video");

    public string VideoSessionFile => Path.Combine(VideoStateDir, "session.json");

    public string VideoLockFile => Path.Combine(VideoStateDir, "video.lock");

    public string VideoObsLog => Path.Combine(VideoStateDir, "obs.stdout.log");

    /// <summary>Where OBS writes recordings.</summary>
    public string VideoOutDir => Path.Combine(OutDir, "video");

    public string StarMapDir(string version) => Path.Combine(StarMapRoot, version);

    public string StarMapZip(string version) => Path.Combine(Downloads, $"StarMap-{version}.zip");

    /// <summary>Installed loader versions, newest first.</summary>
    public IReadOnlyList<string> InstalledStarMapVersions()
    {
        if (!Directory.Exists(StarMapRoot))
        {
            return [];
        }

        List<string> versions = [.. Directory.GetDirectories(StarMapRoot)
            .Where(dir => File.Exists(Path.Combine(dir, "StarMap.dll")))
            .Select(dir => Path.GetFileName(dir))
            .Where(name => !name.StartsWith('.'))];
        versions.Sort(CompareVersions);
        versions.Reverse();
        return versions;
    }

    /// <summary>
    /// The loader version to run: the configured one, or for "latest" the newest installed one (null when none is),
    /// so only <c>setup</c> ever needs the network.
    /// </summary>
    public string? StarMapVersionToUse(AgentConfig config) =>
        config.StarMapVersion == "latest" ? InstalledStarMapVersions().FirstOrDefault() : config.StarMapVersion;

    /// <summary>Orders "0.10.1" after "0.9.3": dotted parts compare as numbers when both are numbers.</summary>
    public static int CompareVersions(string a, string b)
    {
        string[] left = a.Split('.', '-');
        string[] right = b.Split('.', '-');
        for (int i = 0; i < Math.Min(left.Length, right.Length); i++)
        {
            int order = long.TryParse(left[i], out long x) && long.TryParse(right[i], out long y)
                ? x.CompareTo(y)
                : string.CompareOrdinal(left[i], right[i]);
            if (order != 0)
            {
                return order;
            }
        }

        return left.Length.CompareTo(right.Length);
    }
}
