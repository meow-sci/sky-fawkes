using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using KsaAgent.Commands;
using KsaAgent.Common;
using KsaAgent.Configuration;

namespace KsaAgent.Video;

/// <summary>Where OBS Studio is installed on this system and where it keeps its configuration.</summary>
/// <param name="App">The macOS app bundle; null elsewhere.</param>
/// <param name="Executable">The OBS program, or null when OBS was not found.</param>
/// <param name="ConfigDir">OBS's configuration folder (<c>obs-studio</c>), whether or not it exists yet.</param>
/// <param name="ProcessName">The name a running OBS has in the process list.</param>
/// <param name="Tried">Every place looked at, for the message when OBS is missing.</param>
internal sealed record ObsInstallation(
    string Os,
    string? App,
    string? Executable,
    string? Version,
    string? BundleId,
    string ConfigDir,
    string ProcessName,
    string FoundBy,
    IReadOnlyList<string> Tried)
{
    public bool Installed => Executable is not null;

    /// <summary>obs-websocket's settings: <c>server_enabled</c>, <c>server_port</c>, <c>auth_required</c>, <c>server_password</c>.</summary>
    public string WebSocketConfigFile => Path.Combine(ConfigDir, "plugin_config", "obs-websocket", "config.json");

    /// <summary>OBS leaves a file here while it runs; one left behind means it did not shut down cleanly.</summary>
    public string SentinelDir => Path.Combine(ConfigDir, ".sentinel");

    /// <summary>Where OBS 31 and later keep the current profile and scene collection (<c>[Basic]</c>); older versions use <see cref="GlobalConfigFile"/>.</summary>
    public string UserConfigFile => Path.Combine(ConfigDir, "user.ini");

    public string GlobalConfigFile => Path.Combine(ConfigDir, "global.ini");

    public JsonObject ToJson() => new()
    {
        ["installed"] = Installed,
        ["app"] = App,
        ["executable"] = Executable,
        ["version"] = Version,
        ["foundBy"] = Installed ? FoundBy : null,
        ["configDir"] = ConfigDir,
        ["tried"] = Installed ? null : JsonText.Strings(Tried),
    };
}

/// <summary>
/// Finds OBS Studio and its configuration folder. Decided here, as a pure function of the system's name, the
/// environment and the file system, so every branch can be checked on any machine.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>macOS: <c>OBS.app</c> in /Applications or ~/Applications; configuration in ~/Library/Application Support/obs-studio.</item>
/// <item>Windows: <c>obs-studio\bin\64bit\obs64.exe</c> under Program Files; configuration in %APPDATA%\obs-studio,
/// or beside the program in portable mode.</item>
/// <item>Linux: <c>obs</c> on PATH or the Flatpak <c>com.obsproject.Studio</c>; configuration in
/// $XDG_CONFIG_HOME/obs-studio (~/.config), or the Flatpak's own folder.</item>
/// </list>
/// <c>video.obs</c> in the project file names the program, the app bundle or the folder holding it.
/// </remarks>
internal static class ObsLocator
{
    public const string FlatpakId = "com.obsproject.Studio";

    public static ObsInstallation Locate(string os, string configured, Func<string, string?> environment, Func<string, bool> fileExists, Func<string, bool> dirExists, Func<string, string?> readText)
    {
        var tried = new List<string>();
        string home = environment(os == HostResolver.Windows ? "USERPROFILE" : "HOME") ?? string.Empty;
        if (os == HostResolver.MacOs)
        {
            string config = Path.Combine(home, "Library", "Application Support", "obs-studio");
            var apps = new List<(string App, string By)>();
            if (configured.Length > 0)
            {
                string app = configured.EndsWith(".app", StringComparison.OrdinalIgnoreCase) || configured.EndsWith(".app/", StringComparison.OrdinalIgnoreCase)
                    ? configured.TrimEnd('/')
                    : configured.Contains(".app/", StringComparison.OrdinalIgnoreCase)
                        ? configured[..(configured.IndexOf(".app/", StringComparison.OrdinalIgnoreCase) + 4)]
                        : Path.Combine(configured, "OBS.app");
                apps.Add((app, "video.obs"));
            }
            else
            {
                apps.Add(("/Applications/OBS.app", "/Applications"));
                if (home.Length > 0)
                {
                    apps.Add((Path.Combine(home, "Applications", "OBS.app"), "~/Applications"));
                }
            }

            foreach ((string app, string by) in apps)
            {
                string executable = Path.Combine(app, "Contents", "MacOS", "OBS");
                tried.Add(executable);
                if (fileExists(executable))
                {
                    string? plist = readText(Path.Combine(app, "Contents", "Info.plist"));
                    return new ObsInstallation(os, app, executable, PlistString(plist, "CFBundleShortVersionString"), PlistString(plist, "CFBundleIdentifier"),
                        config, "OBS", by, tried);
                }
            }

            return new ObsInstallation(os, null, null, null, null, config, "OBS", string.Empty, tried);
        }

        if (os == HostResolver.Windows)
        {
            string appData = environment("APPDATA") ?? Path.Combine(home, "AppData", "Roaming");
            var candidates = new List<(string Exe, string By)>();
            if (configured.Length > 0)
            {
                candidates.Add(configured.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                    ? (configured, "video.obs")
                    : (Path.Combine(configured, "bin", "64bit", "obs64.exe"), "video.obs"));
                candidates.Add((Path.Combine(configured, "obs64.exe"), "video.obs"));
            }
            else
            {
                foreach (string variable in new[] { "ProgramFiles", "ProgramW6432", "ProgramFiles(x86)" })
                {
                    if (environment(variable) is { Length: > 0 } folder)
                    {
                        candidates.Add((Path.Combine(folder, "obs-studio", "bin", "64bit", "obs64.exe"), variable));
                    }
                }
            }

            foreach ((string exe, string by) in candidates.DistinctBy(c => c.Exe, StringComparer.OrdinalIgnoreCase))
            {
                tried.Add(exe);
                if (fileExists(exe))
                {
                    // Portable mode keeps the configuration beside the program: <root>/config/obs-studio.
                    string root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(exe)!, "..", ".."));
                    bool portable = fileExists(Path.Combine(root, "portable_mode.txt")) || fileExists(Path.Combine(root, "obs_portable_mode.txt"));
                    return new ObsInstallation(os, null, exe, null, null,
                        portable ? Path.Combine(root, "config", "obs-studio") : Path.Combine(appData, "obs-studio"), "obs64", by, tried);
                }
            }

            return new ObsInstallation(os, null, null, null, null, Path.Combine(appData, "obs-studio"), "obs64", string.Empty, tried);
        }

        string xdg = environment("XDG_CONFIG_HOME") is { Length: > 0 } x ? x : Path.Combine(home, ".config");
        var programs = new List<(string Path, string By, bool Flatpak)>();
        if (configured.Length > 0)
        {
            programs.Add((dirExists(configured) ? Path.Combine(configured, "obs") : configured, "video.obs", configured.Contains(FlatpakId, StringComparison.Ordinal)));
        }
        else
        {
            if (HostResolver.FindOnPath("obs", os, environment, fileExists) is { } onPath)
            {
                programs.Add((onPath, "PATH", false));
            }

            programs.Add(("/usr/bin/obs", "/usr/bin", false));
            programs.Add(("/usr/local/bin/obs", "/usr/local/bin", false));
            programs.Add(($"/var/lib/flatpak/exports/bin/{FlatpakId}", "flatpak", true));
            if (home.Length > 0)
            {
                programs.Add((Path.Combine(home, ".local", "share", "flatpak", "exports", "bin", FlatpakId), "flatpak (user)", true));
            }
        }

        foreach ((string program, string by, bool flatpak) in programs.DistinctBy(p => p.Path, StringComparer.Ordinal))
        {
            tried.Add(program);
            if (fileExists(program))
            {
                string config = flatpak ? Path.Combine(home, ".var", "app", FlatpakId, "config", "obs-studio") : Path.Combine(xdg, "obs-studio");
                return new ObsInstallation(os, null, program, null, null, config, "obs", by, tried);
            }
        }

        return new ObsInstallation(os, null, null, null, null, Path.Combine(xdg, "obs-studio"), "obs", string.Empty, tried);
    }

    /// <summary>
    /// The profile and scene collection OBS opens with, from the <c>[Basic]</c> section of its <c>user.ini</c>
    /// (OBS 31 and later) or <c>global.ini</c> (before): what the user had last. Read only; never written.
    /// </summary>
    public static (string? Profile, string? Collection) CurrentSelection(string? userIni, string? globalIni)
    {
        (string? profile, string? collection) = IniBasic(userIni);
        if (profile is null && collection is null)
        {
            (profile, collection) = IniBasic(globalIni);
        }

        return (profile, collection);
    }

    private static (string? Profile, string? Collection) IniBasic(string? text)
    {
        string? profile = null;
        string? collection = null;
        bool basic = false;
        foreach (string raw in (text ?? string.Empty).Split('\n'))
        {
            string line = raw.Trim().TrimStart('\uFEFF');
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                basic = line.Equals("[Basic]", StringComparison.OrdinalIgnoreCase);
                continue;
            }

            int equals = line.IndexOf('=', StringComparison.Ordinal);
            if (!basic || equals <= 0)
            {
                continue;
            }

            string key = line[..equals].Trim();
            string value = line[(equals + 1)..].Trim();
            if (key == "Profile" && value.Length > 0)
            {
                profile = value;
            }
            else if (key == "SceneCollection" && value.Length > 0)
            {
                collection = value;
            }
        }

        return (profile, collection);
    }

    /// <summary>A string value of an XML property list, or null (a binary plist, or no such key).</summary>
    public static string? PlistString(string? plist, string key)
    {
        if (plist is null)
        {
            return null;
        }

        Match match = Regex.Match(plist, $@"<key>{Regex.Escape(key)}</key>\s*<string>([^<]*)</string>");
        return match.Success ? match.Groups[1].Value.Trim() : null;
    }
}

/// <summary>
/// obs-websocket's settings file. The password is read only so the client can answer OBS's challenge: it is never
/// part of any result, log line or message, and is written back only into this same file, unchanged.
/// </summary>
internal sealed class ObsWebSocketConfig
{
    public const int DefaultPort = 4455;

    private ObsWebSocketConfig(string file) => File = file;

    public string File { get; }

    /// <summary>False until OBS has run once with the plugin, which writes the file.</summary>
    public bool Exists { get; private init; }

    public bool Enabled { get; private init; }

    public int Port { get; private init; } = DefaultPort;

    public bool AuthRequired { get; private init; } = true;

    public bool PasswordSet => !string.IsNullOrEmpty(Password);

    /// <summary>The password, for the authentication string only.</summary>
    internal string? Password { get; private init; }

    /// <summary>A problem reading the file, or null.</summary>
    public string? Problem { get; private init; }

    public static ObsWebSocketConfig Read(string file)
    {
        if (!System.IO.File.Exists(file))
        {
            return new ObsWebSocketConfig(file) { Exists = false };
        }

        JsonObject json;
        try
        {
            json = JsonNode.Parse(System.IO.File.ReadAllText(file)) as JsonObject ?? throw new FormatException("not a JSON object");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or FormatException or System.Text.Json.JsonException)
        {
            return new ObsWebSocketConfig(file) { Exists = true, Problem = $"{file} cannot be read: {error.Message}" };
        }

        return new ObsWebSocketConfig(file)
        {
            Exists = true,
            Enabled = Flag(json["server_enabled"], false),
            Port = JsonText.TryNumber(json["server_port"], out double port) && port is > 0 and < 65536 ? (int)port : DefaultPort,
            AuthRequired = Flag(json["auth_required"], true),
            Password = json["server_password"] is JsonValue value && value.TryGetValue(out string? text) ? text : null,
        };
    }

    /// <summary>What a result may show: everything but the password.</summary>
    public JsonObject ToJson() => new()
    {
        ["configFile"] = File,
        ["exists"] = Exists,
        ["enabled"] = Exists && Enabled,
        ["port"] = Port,
        ["authRequired"] = AuthRequired,
        ["passwordSet"] = PasswordSet,
        ["problem"] = Problem,
    };

    /// <summary>
    /// Sets <c>server_enabled</c> to true and leaves every other key as it is. The file is rewritten in place, so
    /// no second file ever holds the password.
    /// </summary>
    /// <returns>True when the file changed; false when the server was already enabled.</returns>
    public static bool Enable(string file)
    {
        if (!System.IO.File.Exists(file))
        {
            throw new AgentException(ErrorCodes.ObsWebSocketDisabled,
                $"{file} does not exist: OBS writes it the first time it starts. Start OBS once and quit it, then run this again.");
        }

        JsonObject json;
        try
        {
            json = JsonNode.Parse(System.IO.File.ReadAllText(file)) as JsonObject ?? throw new FormatException("not a JSON object");
        }
        catch (Exception error) when (error is FormatException or System.Text.Json.JsonException)
        {
            throw new AgentException(ErrorCodes.Config, $"{file} is not valid JSON ({error.Message}); it was left as it is.");
        }

        if (Flag(json["server_enabled"], false) && json["server_enabled"] is JsonValue current && current.TryGetValue(out bool _))
        {
            return false;
        }

        json["server_enabled"] = true;
        using (var stream = new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.None))
        {
            byte[] bytes = new System.Text.UTF8Encoding(false).GetBytes(JsonText.ToIndented(json) + "\n");
            stream.SetLength(0);
            stream.Write(bytes);
        }

        return true;
    }

    private static bool Flag(JsonNode? node, bool fallback) =>
        node is JsonValue value && value.TryGetValue(out bool flag) ? flag : fallback;
}
