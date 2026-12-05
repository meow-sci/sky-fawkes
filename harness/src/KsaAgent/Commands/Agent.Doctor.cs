using System.Globalization;
using System.Text.Json.Nodes;
using KsaAgent.Common;
using KsaAgent.Configuration;
using KsaAgent.Deployment;
using KsaAgent.Processes;

namespace KsaAgent.Commands;

internal sealed partial class Agent
{
    /// <summary>
    /// Checks everything a launch needs, without changing anything. Each check has a name, ok, a detail and, when
    /// it fails, a fix naming the command (or setting) that fixes it. A warning never fails the doctor.
    /// </summary>
    public JsonObject Doctor()
    {
        var checks = new JsonArray();
        void Add(string name, bool ok, string detail, string? fix = null, string? warning = null, JsonNode? extra = null)
        {
            var check = new JsonObject { ["name"] = name, ["ok"] = ok, ["detail"] = detail };
            if (!ok && fix is not null)
            {
                check["fix"] = fix;
            }

            if (warning is not null)
            {
                check["warning"] = warning;
            }

            if (extra is not null)
            {
                check["data"] = extra;
            }

            checks.Add(check);
        }

        CheckDotnet(Add);
        CheckController(Add);
        GameSearch game = FindGame();
        if (game.Directory is not null)
        {
            Add("game", true, $"{game.Directory} (found by {game.FoundBy})");
        }
        else
        {
            Add("game", false,
                (game.Problem ?? "KSA.dll was not found.") + (game.Tried.Count > 0 ? " Tried: " + string.Join("; ", game.Tried) : string.Empty),
                $"Set game.path in {AgentConfig.LocalFileName} (or {ConfigLoader.GameDirEnv}) to the folder that holds KSA.dll.",
                extra: JsonText.Strings(game.Tried));
        }

        CheckGameVersion(game, Add);
        string? starMapVersion = Layout.StarMapVersionToUse(Config);
        string? starMapDir = starMapVersion is null ? null : Layout.StarMapDir(starMapVersion);
        bool starMapInstalled = starMapDir is not null && File.Exists(Path.Combine(starMapDir, "StarMap.dll"));
        Add("starmap", starMapInstalled,
            starMapInstalled ? $"StarMap {starMapVersion} in {starMapDir}" : $"StarMap {Config.StarMapVersion} is not installed under {Layout.StarMapRoot}",
            "ksa-agent setup");

        HostInfo host = Host(game.Directory, starMapDir ?? Layout.StarMapDir(Config.StarMapVersion));
        bool hostOk = host.Problem is null && host.Executable is not null && (host.Kind == HostResolver.StarMapExeHost || File.Exists(host.Executable));
        Add("host", hostOk || (host.Kind == HostResolver.StarMapExeHost && !starMapInstalled),
            hostOk ? $"{host.Kind}: {host.Executable}" : host.Problem ?? $"{host.Kind}: {host.Executable} does not exist",
            host.Kind == HostResolver.StarMapExeHost ? "ksa-agent setup" : "Install the .NET 10 runtime, or set DOTNET_ROOT.");

        bool instance = Directory.Exists(Layout.InstanceDir);
        Add("instance", instance, instance ? Layout.InstanceDir : $"{Layout.InstanceDir} does not exist", "ksa-agent setup");
        CheckSettings(Add);
        CheckManifest(Add);
        foreach (ModSpec mod in Config.AllMods)
        {
            CheckMod(mod, Add);
        }

        foreach (ContentSpec content in Config.Content)
        {
            bool exists = Directory.Exists(content.From);
            Add($"content:{content.To}", true,
                exists ? $"{content.From} is copied into {content.To}" : $"{content.From} does not exist yet; nothing is copied into {content.To}");
        }

        CheckVehicles(Add);
        JsonObject profile = ProfileSummary(null);
        Add("profiles", true,
            Config.Profiles.Count == 0
                ? "no profiles are defined"
                : $"selected: {(string?)profile["selected"] ?? "none"}; {ConfigLoader.DescribeProfiles(Config.Profiles)}",
            extra: profile);
        CheckVideo(Add);
        JsonObject status = Status();
        Add("running", true, $"instance '{Config.Instance}' is {(string?)status["state"]}" +
            ((string?)status["profile"] is { Length: > 0 } running ? $" (profile {running})" : string.Empty));

        string[] failed = [.. checks.Where(c => (bool?)c!["ok"] != true).Select(c => (string)c!["name"]!)];
        var result = new JsonObject
        {
            ["ok"] = failed.Length == 0,
            ["instance"] = Config.Instance,
            ["profile"] = profile.DeepClone(),
            ["checks"] = checks,
        };
        if (failed.Length > 0)
        {
            result["error"] = new JsonObject
            {
                ["code"] = ErrorCodes.Doctor,
                ["message"] = $"{failed.Length} of {checks.Count} checks failed: {string.Join(", ", failed)}.",
            };
        }

        return result;
    }

    /// <summary>Says when the controller that is running was built before its sources last changed.</summary>
    private static void CheckController(Action<string, bool, string, string?, string?, JsonNode?> add)
    {
        string build = typeof(Agent).Assembly.Location;
        string? sources = build.Length == 0 ? null : BuildFreshness.SourceRoot(build);
        if (sources is null)
        {
            add("controller", true, "this build has no sources beside it to compare with", null, null, null);
            return;
        }

        string? newer = BuildFreshness.NewerSource(build, [Path.Combine(sources, "KsaAgent"), Path.Combine(sources, "Shared")]);
        string project = Path.Combine(sources, "KsaAgent", "KsaAgent.csproj");
        add("controller", newer is null,
            newer is null ? $"{build} is as new as its sources" : $"{build} is older than {newer}: what runs is not what the sources say",
            $"dotnet build \"{project}\" -c Release, then start 'ksa-agent mcp' again if it is running", null, null);
    }

    private void CheckDotnet(Action<string, bool, string, string?, string?, JsonNode?> add)
    {
        string? dotnet = HostResolver.FindDotnet(context.Os, context.Environment, File.Exists);
        if (dotnet is null)
        {
            add("dotnet", false, "No dotnet in DOTNET_ROOT or on PATH.", "Install the .NET 10 SDK (https://dot.net).", null, null);
            return;
        }

        ChildResult result = ChildProcess.Run([dotnet, "--version"], Config.ProjectRoot, Log, TimeSpan.FromSeconds(60), echo: false);
        string version = result.Tail.LastOrDefault(l => l.Trim().Length > 0)?.Trim() ?? string.Empty;
        bool recent = int.TryParse(version.Split('.')[0], NumberStyles.None, CultureInfo.InvariantCulture, out int major) && major >= 10;
        add("dotnet", result.ExitCode == 0 && recent,
            result.ExitCode == 0 ? $"SDK {version} ({dotnet})" : $"'{dotnet} --version' failed: {string.Join(" ", result.Tail)}",
            "Install the .NET 10 SDK (https://dot.net).", null, null);
    }

    private void CheckGameVersion(GameSearch game, Action<string, bool, string, string?, string?, JsonNode?> add)
    {
        string? actual = game.Directory is null ? null : GameLocator.ReadVersion(game.Directory);
        if (Config.GameVersion.Length == 0)
        {
            add("gameVersion", actual is not null,
                actual is null ? "game.version is empty and the game's version cannot be read, so settings.toml's lastVersion is not written" : $"{actual} (read from KSA.dll)",
                "Set game.version in ksa-agent.json to the version the game shows, such as \"v2026.11.25.5949\".", null, null);
            return;
        }

        if (actual is null)
        {
            add("gameVersion", true, $"{Config.GameVersion} (configured; the installed game's version cannot be read)", null, null, null);
            return;
        }

        add("gameVersion", actual == Config.GameVersion,
            actual == Config.GameVersion
                ? $"{actual}"
                : $"game.version is {Config.GameVersion} but KSA.dll is {actual}: the game will open its changelog window at start",
            $"Set game.version to \"{actual}\".", null, null);
    }

    private void CheckSettings(Action<string, bool, string, string?, string?, JsonNode?> add)
    {
        if (!File.Exists(Layout.SettingsFile))
        {
            add("settings", false, $"{Layout.SettingsFile} does not exist", "ksa-agent deploy", null, null);
            return;
        }

        string text = ReadText(Layout.SettingsFile);
        ProfileSpec? profile = Config.Profile.Length > 0 ? Config.FindProfile(Config.Profile) : null;
        SettingsPlan plan = SettingsToml.Plan(Config, profile, GameVersion());
        var profileKeys = new HashSet<string>(Config.Profiles.SelectMany(p => p.Settings).Select(s => s.Name), StringComparer.Ordinal);
        List<SettingDifference> differences = SettingsToml.Compare(text, plan.Managed);
        // Profile keys are applied by every launch, so a difference there is only worth a warning.
        List<SettingDifference> base_ = [.. differences.Where(d => !profileKeys.Contains(d.Name))];
        List<SettingDifference> profiled = [.. differences.Where(d => profileKeys.Contains(d.Name))];
        List<string> present = SettingsToml.Present(text, plan.Removed);
        var warnings = new List<string>();
        if (profiled.Count > 0)
        {
            warnings.Add($"profile keys differ (the next launch applies them): {Describe(profiled)}");
        }

        if (present.Count > 0)
        {
            warnings.Add($"keys the next launch removes for profile '{profile?.Name ?? "none"}': {string.Join(", ", present)}");
        }

        add("settings", base_.Count == 0,
            base_.Count == 0 ? $"{Layout.SettingsFile}: the unattended keys are set" : $"{Layout.SettingsFile}: {Describe(base_)}",
            "ksa-agent deploy", warnings.Count == 0 ? null : string.Join("; ", warnings), null);

        static string Describe(List<SettingDifference> list) =>
            string.Join(", ", list.Select(d => $"{d.Name} is {d.Actual ?? "missing"}, should be {d.Expected}"));
    }

    private void CheckManifest(Action<string, bool, string, string?, string?, JsonNode?> add)
    {
        if (!File.Exists(Layout.ManifestFile))
        {
            add("manifest", false, $"{Layout.ManifestFile} does not exist", "ksa-agent deploy", null, null);
            return;
        }

        List<ManifestEntry> actual = ModFiles.ReadManifest(ReadText(Layout.ManifestFile));
        // The game drops entries of mods whose folder is missing, so a disabled mod that was never deployed may be absent.
        List<ManifestEntry> expected = [new("Core", true), .. ExpectedManifest().Where(e =>
            e.Enabled || Directory.Exists(Path.Combine(Layout.ModsDir, e.Id)) || actual.Any(a => a.Id == e.Id))];
        bool ok = actual.SequenceEqual(expected);
        add("manifest", ok,
            ok ? $"{Layout.ManifestFile}: {string.Join(", ", actual.Select(e => e.Enabled ? e.Id : e.Id + " (disabled)"))}"
               : $"{Layout.ManifestFile} lists {Format(actual)}; expected {Format(expected)}",
            "ksa-agent deploy", null, null);

        static string Format(List<ManifestEntry> list) => string.Join(", ", list.Select(e => e.Enabled ? e.Id : e.Id + " (disabled)"));
    }

    private void CheckMod(ModSpec mod, Action<string, bool, string, string?, string?, JsonNode?> add)
    {
        string name = $"mod:{mod.Id}";
        List<string> problems = StageProblems(mod, out string? warning);
        if (problems.Count > 0)
        {
            add(name, !mod.Enabled, string.Join("; ", problems), "ksa-agent build", mod.Enabled ? warning : "disabled; not deployed", null);
            return;
        }

        if (!mod.Enabled)
        {
            add(name, true, $"staged in {mod.Stage}; disabled, so not deployed", null, warning, null);
            return;
        }

        string installed = Path.Combine(Layout.ModsDir, mod.Id);
        SyncResult difference = FolderSync.Compare(mod.Stage, installed);
        add(name, !difference.Changed,
            difference.Changed
                ? $"the installed copy in {installed} differs from the stage ({difference.Added.Count} new, {difference.Updated.Count} changed, {difference.Removed.Count} extra files)"
                : $"staged in {mod.Stage} and installed in {installed}",
            "ksa-agent deploy", warning, null);
    }

    private void CheckVehicles(Action<string, bool, string, string?, string?, JsonNode?> add)
    {
        foreach (string folder in Config.Vehicles)
        {
            // Named by the folder as the configuration would write it, so the name is the same on every machine.
            string relative = Path.GetRelativePath(Config.ProjectRoot, folder);
            string name = "vehicles:" + (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative) ? folder : relative.Replace('\\', '/'));
            if (!Directory.Exists(folder))
            {
                add(name, true, $"{folder} does not exist; it is skipped", null, null, new JsonObject { ["folder"] = folder, ["designs"] = 0 });
                continue;
            }

            var problems = new List<string>();
            List<VehicleDesign> designs = VehicleDesigns.Find(folder, problems);
            string found = designs.Count == 0 ? $"no designs in {folder}" : $"{designs.Count} design(s) in {folder}: {string.Join(", ", designs.Select(DesignLabel))}";
            add(name, problems.Count == 0, problems.Count == 0 ? found : string.Join("; ", problems),
                "Rename the designs so their names only use letters, digits, spaces, '-', '_' and '.'.", null,
                new JsonObject { ["folder"] = folder, ["designs"] = designs.Count });
        }
    }

    /// <summary>A design's name, with the name the game uses when its meta.toml says something else.</summary>
    private static string DesignLabel(VehicleDesign design)
    {
        string name = VehicleDesigns.GameName(design);
        return string.Equals(name, design.Id, StringComparison.Ordinal) ? design.Id : $"{design.Id} (listed in the game as \"{name}\")";
    }

    /// <summary>What is wrong with a mod's stage folder; empty when it can be deployed.</summary>
    private static List<string> StageProblems(ModSpec mod, out string? warning)
    {
        warning = null;
        var problems = new List<string>();
        string modToml = Path.Combine(mod.Stage, "mod.toml");
        if (!Directory.Exists(mod.Stage))
        {
            problems.Add($"the stage folder {mod.Stage} does not exist");
            return problems;
        }

        if (!File.Exists(modToml))
        {
            problems.Add($"{modToml} does not exist");
            return problems;
        }

        ModInfo info = ModFiles.ReadModToml(ReadText(modToml), mod.Id);
        string dll = Path.Combine(mod.Stage, info.EntryAssembly + ".dll");
        if (!File.Exists(dll))
        {
            if (info.Declared)
            {
                problems.Add($"mod.toml names the entry assembly {info.EntryAssembly}, but {dll} does not exist");
            }
            else
            {
                warning = $"no [StarMap] table and no {info.EntryAssembly}.dll: it loads as an asset-only mod";
            }
        }

        if (info.Name is not null && info.Name != mod.Id)
        {
            warning = (warning is null ? string.Empty : warning + "; ") + $"mod.toml's name is \"{info.Name}\", but the mod's folder is \"{mod.Id}\"";
        }

        return problems;
    }

    private IEnumerable<ManifestEntry> ExpectedManifest() =>
        [new ManifestEntry(Config.Bridge.Id, true), .. Config.Mods.Select(m => new ManifestEntry(m.Id, m.Enabled))];

    private static string ReadText(string path) => File.ReadAllText(path);
}
