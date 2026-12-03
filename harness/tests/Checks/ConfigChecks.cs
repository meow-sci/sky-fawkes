using System.Text.Json.Nodes;
using KsaAgent.Commands;
using KsaAgent.Configuration;

namespace KsaAgent.Checks;

/// <summary>ksa-agent.json: loading, merging, environment overrides, validation; the game search; the host choice.</summary>
public static class ConfigChecks
{
    public static void Run(CheckRunner checks)
    {
        Loading(checks);
        Validation(checks);
        GameSearch(checks);
        Hosts(checks);
    }

    /// <summary>The failure of <paramref name="action"/>, or null when it did not fail.</summary>
    internal static AgentException? Failure(Action action)
    {
        try
        {
            action();
            return null;
        }
        catch (AgentException error)
        {
            return error;
        }
    }

    private static void Loading(CheckRunner checks)
    {
        checks.Group("configuration: loading");
        using var project = new TestProject();
        AgentConfig config = ConfigLoader.Load(null, project.Root, project.Read);
        checks.Check(config.Instance == "test" && config.InstanceSource == "config" && config.Home == project.PathOf(".h"),
            "the file is read (comments and trailing commas allowed) and home is made absolute");
        checks.Check(config.GamePath == project.GameDir && config.GamePathSource == "game.path", "game.path is relative to the project root, spaces and all");
        checks.Check(config.Mods.Count == 2 && config.Mods[0].Stage == project.PathOf("stage/mod-a") && !config.Mods[1].Enabled && config.Mods[0].Enabled,
            "mods keep their order; enabled defaults to true");
        checks.Check(config.Content.Count == 2 && config.Content[0].From == project.PathOf("content/saves") && config.Content[0].To == "saves",
            "content folders: absolute source, relative target");
        checks.Check(config.Vehicles.SequenceEqual([project.PathOf("designs"), project.PathOf("missing designs")]), "vehicle folders are absolute");
        checks.Check(config.Profile == "low" && config.ProfileSource == "config" && config.Profiles.Count == 2 && config.FindProfile("low")!.Settings.Any(s => s.Name == "display.width" && (int?)s.Value == 960),
            "profiles and the default profile are read");
        checks.Check(config.LaunchStartup.Count == 1 && config.LaunchStartup[0].Method == "test.mark" && config.FindProfile("low")!.Startup.Count == 1 && config.FindProfile("high")!.Startup.Count == 0,
            "startup calls are read for launch and for each profile");
        checks.Check(config.FindProfile("low")!.Env["KSA_AGENT_FPS"] == "30" && config.ReadyTimeoutSeconds == 60, "profile environment and the ready time limit are read");

        project.WriteFile("subfolder/deeper/x.txt", "x");
        checks.Check(ConfigLoader.Find(null, project.PathOf("subfolder/deeper")) == project.PathOf("ksa-agent.json"), "the file is found by walking up from a subfolder");
        checks.Check(Failure(() => ConfigLoader.Find("nope.json", project.Root))?.Code == ErrorCodes.Config, "a --config file that does not exist is a config error");
        checks.Check(Failure(() => ConfigLoader.Find(null, Path.GetPathRoot(project.Root)!))?.Message.Contains("ksa-agent.json") == true,
            "no file anywhere above says what is missing");

        checks.Group("configuration: local file and environment");
        project.WriteFile("ksa-agent.local.json", """{ "instance": "local-one", "game": { "version": "v9" }, "mods": [], "profiles": { "high": { "description": "bigger" } } }""");
        config = ConfigLoader.Load(null, project.Root, project.Read);
        checks.Check(config.Instance == "local-one" && config.LocalConfigFile == project.PathOf("ksa-agent.local.json"), "the local file wins for a string");
        checks.Check(config.GameVersion == "v9" && config.GamePath == project.GameDir, "objects merge key by key (game.path kept, game.version replaced)");
        checks.Check(config.Mods.Count == 0, "arrays are replaced, not merged");
        checks.Check(config.FindProfile("high")!.Description == "bigger" && config.FindProfile("high")!.Settings.Count == 1, "a profile is merged key by key too");
        File.Delete(project.PathOf("ksa-agent.local.json"));

        project.Environment[ConfigLoader.InstanceEnv] = "from-env";
        project.Environment[ConfigLoader.ProfileEnv] = "high";
        project.Environment[ConfigLoader.GameDirEnv] = "other game";
        Directory.CreateDirectory(project.PathOf("subfolder/other game"));
        config = ConfigLoader.Load(null, project.PathOf("subfolder"), project.Read);
        checks.Check(config.Instance == "from-env" && config.InstanceSource == ConfigLoader.InstanceEnv, "KSA_AGENT_INSTANCE wins over the file");
        checks.Check(config.Profile == "high" && config.ProfileSource == ConfigLoader.ProfileEnv, "KSA_AGENT_PROFILE wins over the file");
        checks.Check(config.GamePath == project.PathOf("subfolder/other game") && config.GamePathSource == ConfigLoader.GameDirEnv,
            "KSA_GAME_DIR wins, relative to the current folder");
        project.Environment[ConfigLoader.ProfileEnv] = "medium";
        AgentException? unknownProfile = Failure(() => ConfigLoader.Load(null, project.Root, project.Read));
        checks.Check(unknownProfile?.Message.Contains("KSA_AGENT_PROFILE=\"medium\"") == true && unknownProfile.Message.Contains("low (small)") && unknownProfile.Message.Contains("high (big)"),
            "an unknown profile is an error that lists the profiles", unknownProfile?.Message);
        project.Environment.Clear();

        var context = AgentContext.Load(null, "inst-2", project.Root, ProgressLog.Silent, project.Read);
        checks.Check(context.Config.Instance == "inst-2" && context.Config.InstanceSource == "--instance" && context.Layout.InstanceDir == project.PathOf(".h/instances/inst-2"),
            "--instance wins over everything and moves the instance folder");
        checks.Check(Failure(() => AgentContext.Load(null, "../escape", project.Root, ProgressLog.Silent, project.Read))?.Code == ErrorCodes.Usage, "--instance must be a plain folder name");
        var agent = new Agent(project.Context());
        checks.Check(agent.SelectProfile(null)?.Name == "low" && agent.SelectProfile("high")?.Name == "high", "--profile wins over the configured profile");
        checks.Check(Failure(() => agent.SelectProfile("nope"))?.Message.Contains("low (small)") == true, "--profile with an unknown name lists the profiles");
    }

    private static void Validation(CheckRunner checks)
    {
        checks.Group("configuration: validation");
        AgentException? Load(string json)
        {
            using var project = new TestProject(json);
            return Failure(() => ConfigLoader.Load(null, project.Root, project.Read));
        }

        string Base(string extra) => """{ "bridge": { "id": "agent-bridge", "stage": "s" }, """ + extra + " }";

        AgentException? typo = Load(Base("\"hme\": \"x\", \"game\": { \"pth\": \"\" }"));
        checks.Check(typo?.Code == ErrorCodes.Config && typo.Message.Contains("unknown key 'hme'") && typo.Message.Contains("did you mean 'home'") && typo.Message.Contains("ksa-agent.json"),
            "an unknown key is named, with the file and a suggestion", typo?.Message);
        checks.Check(typo?.Message.Contains("unknown key 'game.pth'") == true && typo.Message.Contains("2 problems"), "every problem is reported at once, nested keys by path");
        checks.Check(((JsonArray?)typo?.Details?["problems"])?.Count == 2, "the problems are also listed one by one");
        checks.Check(Load(Base("\"instance\": 3"))?.Message.Contains("'instance' must be") == true, "a wrong type is an error naming the key");
        checks.Check(Load(Base("\"mods\": [ { \"id\": \"Core\", \"stage\": \"x\" } ]"))?.Message.Contains("Core") == true, "a mod may not be called Core");
        checks.Check(Load(Base("\"mods\": [ { \"id\": \"a\", \"stage\": \"x\" }, { \"id\": \"A\", \"stage\": \"y\" } ]"))?.Message.Contains("used twice") == true,
            "mod ids must differ even ignoring case");
        checks.Check(Load(Base("\"starmap\": { \"sha256\": \"abc\" }"))?.Message.Contains("starmap.sha256") == true, "a malformed sha256 is rejected");
        checks.Check(Load(Base("\"content\": [ { \"from\": \"a\", \"to\": \"../outside\" } ]"))?.Message.Contains("content[0].to") == true, "content may not leave the instance");
        checks.Check(Load(Base("\"settings\": { \"width\": 3 }"))?.Message.Contains("section.key") == true, "settings keys must be section.key");
        checks.Check(Load(Base("\"settings\": { \"display.width\": [1] }")) is not null, "a settings value must be a string, number, boolean or null");
        checks.Check(Load(Base("\"vehicles\": [ \"\" ]"))?.Message.Contains("vehicles[0]") == true, "an empty vehicle folder is rejected");
        checks.Check(Load(Base("\"profile\": \"x\", \"profiles\": { \"y\": {} }"))?.Message.Contains("y") == true, "the default profile must exist");
        checks.Check(Load(Base("\"profiles\": { \"bad name\": {} }")) is not null, "a profile name is checked");
        AgentException? startup = Load(Base("\"launch\": { \"startup\": [ { \"call\": \"x.y\", \"bogus\": 1 }, { \"params\": {} } ] }"));
        checks.Check(startup?.Message.Contains("launch.startup[0]") == true && startup.Message.Contains("launch.startup[1]"), "startup calls are validated like scenario call steps, with indexes", startup?.Message);
        checks.Check(Load(Base("\"launch\": { \"startup\": [ { \"call\": \"x.y\", \"save\": \"s\" } ] }")) is not null, "a startup call cannot save a result");
        checks.Check(Load(Base("\"launch\": { \"readyTimeoutSeconds\": 0 }")) is not null, "the ready time limit must be positive");
        AgentException? twice = Load("""{ "bridge": { "id": "agent-bridge", "stage": "s" }, "home": "a", "home": "b" }""");
        checks.Check(twice?.Message.Contains("twice") == true, "a key written twice is an error, not silently the last one", twice?.Message);
        checks.Check(Load("{ not json")?.Message.Contains("line 1") == true, "JSON syntax errors give the line");
        checks.Check(Load("""{ "home": "x" }""")?.Message.Contains("bridge") == true, "the bridge is required");
        checks.Check(Load(Base("\"profiles\": { \"p\": { \"env\": { \"A=B\": \"1\" } } }")) is not null, "an environment variable name is checked");
    }

    private static void GameSearch(CheckRunner checks)
    {
        checks.Group("game folder search");
        string root = Path.Combine(Path.GetTempPath(), "ksa agent search " + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            string project = Path.Combine(root, "work space", "repo");
            Directory.CreateDirectory(project);
            File.WriteAllText(Path.Combine(project, AgentConfig.FileName), """{ "bridge": { "id": "agent-bridge", "stage": "s" } }""");
            AgentConfig config = ConfigLoader.Load(null, project, _ => null);

            Configuration.GameSearch none = GameLocator.Locate(config, [Path.Combine(root, "conventional")]);
            checks.Check(none.Directory is null && none.Tried.Any(t => t.StartsWith(Path.Combine(project, "ksa"), StringComparison.Ordinal))
                && none.Tried.Any(t => t.StartsWith(Path.Combine(root, "ksa"), StringComparison.Ordinal)) && none.Tried.Any(t => t.Contains("conventional")),
                "nothing found: every folder tried is listed", string.Join(" | ", none.Tried));

            string bundle = Path.Combine(root, "ksa", "Kitten Space Agency.app", "Contents", "Resources");
            Directory.CreateDirectory(bundle);
            File.WriteAllText(Path.Combine(bundle, "KSA.dll"), "x");
            Configuration.GameSearch found = GameLocator.Locate(config, []);
            checks.Check(found.Directory == bundle && found.FoundBy == "search", "a ksa folder two levels up holding an app bundle is found (spaces in every name)", found.Directory);

            string plain = Path.Combine(project, "ksa");
            Directory.CreateDirectory(plain);
            File.WriteAllText(Path.Combine(plain, "KSA.dll"), "x");
            checks.Check(GameLocator.Locate(config, []).Directory == plain, "the nearest ksa folder wins, KSA.dll directly inside");

            config = config with { GamePath = Path.Combine(root, "ksa", "Kitten Space Agency.app"), GamePathSource = "game.path" };
            checks.Check(GameLocator.Locate(config, []).Directory == bundle, "game.path may name the app bundle itself");
            config = config with { GamePath = Path.Combine(root, "empty"), GamePathSource = ConfigLoader.GameDirEnv };
            Directory.CreateDirectory(config.GamePath);
            Configuration.GameSearch wrong = GameLocator.Locate(config, []);
            checks.Check(wrong.Directory is null && wrong.Problem?.Contains(ConfigLoader.GameDirEnv) == true, "a configured folder without KSA.dll is an error, with no fallback to the search");

            string conventional = Path.Combine(root, "Applications");
            string conventionalBundle = Path.Combine(conventional, "Other.app", "Contents", "Resources");
            Directory.CreateDirectory(conventionalBundle);
            File.WriteAllText(Path.Combine(conventionalBundle, "KSA.dll"), "x");
            // A project root with no "ksa" folder above it, so only the usual install folders can find the game.
            config = config with { GamePath = string.Empty, ProjectRoot = Path.Combine(Path.GetTempPath(), "ksa agent nowhere " + Guid.NewGuid().ToString("N")[..8]) };
            Configuration.GameSearch usual = GameLocator.Locate(config, [conventional]);
            checks.Check(usual.Directory == conventionalBundle && usual.FoundBy == "conventional", "an app bundle in a usual install folder is found last");
            checks.Check(GameLocator.ConventionalFolders(HostResolver.MacOs, n => n == "HOME" ? "/Users/x" : null).SequenceEqual(["/Applications", Path.Combine("/Users/x", "Applications")]),
                "macOS looks in /Applications and ~/Applications");
            checks.Check(GameLocator.ConventionalFolders(HostResolver.Linux, _ => null).Count == 0 && GameLocator.ConventionalFolders(HostResolver.Windows, _ => null).Count == 0,
                "Linux and Windows rely on the walk-up search and the settings");
            checks.Check(GameLocator.FormatVersion("2026.11.25.5949+64c3726abc") == "v2026.11.25.5949" && GameLocator.FormatVersion("1.2.3.4-beta+x") == "v1.2.3.4-beta",
                "the game's version is written as the game writes it");
            checks.Check(GameLocator.ReadVersion(bundle) is null, "a KSA.dll without version information gives no version, not an error");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static void Hosts(CheckRunner checks)
    {
        checks.Group("host program per system");
        string game = Path.Combine("g");
        string starMap = Path.Combine("s");
        var files = new HashSet<string>();
        Func<string, string?> env = name => name switch { "PATH" => "/usr/bin:/opt/dotnet", _ => null };

        HostInfo windows = HostResolver.Resolve(HostResolver.Windows, game, starMap, env, files.Contains);
        checks.Check(windows.Kind == HostResolver.StarMapExeHost && windows.Executable == Path.Combine(starMap, "StarMap.exe") && windows.LeadingArgs.Count == 0 && windows.Problem is not null,
            "Windows: StarMap.exe itself, and a problem until it is installed");
        files.Add(Path.Combine(starMap, "StarMap.exe"));
        checks.Check(HostResolver.Resolve(HostResolver.Windows, game, starMap, env, files.Contains).Problem is null, "Windows: no problem once StarMap.exe exists");

        files.Add(Path.Combine("/opt/dotnet", "dotnet"));
        HostInfo mac = HostResolver.Resolve(HostResolver.MacOs, game, starMap, env, files.Contains);
        checks.Check(mac.Kind == HostResolver.DotnetHost && mac.Executable == Path.Combine("/opt/dotnet", "dotnet"), "macOS without the port's launcher: dotnet from PATH");
        files.Add(Path.Combine(game, "KSA"));
        mac = HostResolver.Resolve(HostResolver.MacOs, game, starMap, env, files.Contains);
        checks.Check(mac.Kind == HostResolver.MacLauncherHost && mac.Executable == Path.Combine(game, "KSA") && mac.LeadingArgs.SequenceEqual([Path.Combine(starMap, "StarMap.dll")]),
            "macOS with the port: <game>/KSA runs StarMap.dll");
        HostInfo linux = HostResolver.Resolve(HostResolver.Linux, game, starMap, env, files.Contains);
        checks.Check(linux.Kind == HostResolver.DotnetHost && linux.LeadingArgs.SequenceEqual([Path.Combine(starMap, "StarMap.dll")]), "Linux: dotnet StarMap.dll, even when a KSA file exists");
        files.Add(Path.Combine("/root/dn", "dotnet"));
        checks.Check(HostResolver.FindDotnet(HostResolver.Linux, n => n == "DOTNET_ROOT" ? "/root/dn" : env(n), files.Contains) == Path.Combine("/root/dn", "dotnet"), "DOTNET_ROOT wins over PATH");
        checks.Check(HostResolver.Resolve(HostResolver.Linux, game, starMap, _ => null, files.Contains).Problem is not null, "no dotnet anywhere is a problem that says so");
        files.Add(Path.Combine(@"C:\dn", "dotnet.exe"));
        checks.Check(HostResolver.FindOnPath("dotnet.exe", HostResolver.Windows, _ => @"C:\x;""C:\dn""", files.Contains) == Path.Combine(@"C:\dn", "dotnet.exe"),
            "Windows PATH: semicolons, quoted entries");
    }
}
