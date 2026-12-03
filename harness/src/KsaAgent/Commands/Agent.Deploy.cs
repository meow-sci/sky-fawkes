using System.Text;
using System.Text.Json.Nodes;
using KsaAgent.Common;
using KsaAgent.Configuration;
using KsaAgent.Deployment;
using KsaAgent.Processes;

namespace KsaAgent.Commands;

internal sealed partial class Agent
{
    /// <summary>How long a build may run before it is stopped.</summary>
    private static readonly TimeSpan BuildTimeout = TimeSpan.FromMinutes(20);

    /// <summary>
    /// Installs StarMap (download, verify, unpack) when it is missing, creates the instance folder, builds the mods
    /// whose stage folder does not exist yet, and deploys. Running it again changes nothing that is already right.
    /// </summary>
    public JsonObject Setup(bool force, string? profileOption)
    {
        ProfileSpec? profile = SelectProfile(profileOption);
        using InstanceLock instanceLock = LockInstance();
        RefuseWhileRunning("set up");
        var installer = new StarMapInstaller(context.Downloader, Log);
        StarMapRelease release = installer.Resolve(Config.StarMapVersion, Config.StarMapSha256);
        StarMapInstall starMap = installer.Install(release, Layout, force);
        bool created = !Directory.Exists(Layout.InstanceDir);
        Directory.CreateDirectory(Layout.InstanceDir);

        // A fresh checkout has no build output yet; building what is missing makes setup a single step.
        List<string> unbuilt = [.. Config.AllMods.Where(m => m.Enabled && m.Build.Count > 0 && StageProblems(m, out _).Count > 0).Select(m => m.Id)];
        JsonObject? built = unbuilt.Count > 0 ? BuildCore(unbuilt) : null;
        JsonObject deployed = DeployCore(false, profile);
        deployed.Remove("ok");
        return new JsonObject
        {
            ["ok"] = true,
            ["instance"] = new JsonObject { ["name"] = Config.Instance, ["dir"] = Layout.InstanceDir, ["created"] = created },
            ["starmap"] = starMap.ToJson(),
            ["game"] = GameJson(FindGame()),
            ["built"] = built?["builds"]?.DeepClone(),
            ["deploy"] = deployed,
        };
    }

    /// <summary>Runs the build command of the bridge and of each enabled mod (or only of the named ones), in order.</summary>
    public JsonObject Build(IReadOnlyList<string>? only) => BuildCore(only);

    /// <summary>
    /// Brings the instance up to date: mirrors each enabled mod's stage folder into <c>mods/</c>, removes mod folders
    /// the configuration does not name, writes manifest.toml, copies content, installs vehicle designs and applies
    /// the settings of the selected profile.
    /// </summary>
    /// <param name="force">Deploy even though the game of this instance is running (it keeps what it already loaded).</param>
    public JsonObject Deploy(bool build, bool force, string? profileOption)
    {
        ProfileSpec? profile = SelectProfile(profileOption);
        using InstanceLock instanceLock = LockInstance();
        if (!force)
        {
            RefuseWhileRunning("deploy to");
        }

        JsonObject? built = build ? BuildCore(null) : null;
        JsonObject result = DeployCore(force, profile);
        if (built is not null)
        {
            result["built"] = built["builds"]?.DeepClone();
        }

        return result;
    }

    private JsonObject BuildCore(IReadOnlyList<string>? only)
    {
        List<ModSpec> targets;
        if (only is null || only.Count == 0)
        {
            targets = [.. Config.AllMods.Where(m => m.Enabled && m.Build.Count > 0)];
        }
        else
        {
            targets = [];
            foreach (string id in only)
            {
                ModSpec mod = Config.AllMods.FirstOrDefault(m => m.Id == id)
                    ?? throw new AgentException(ErrorCodes.Usage, $"There is no mod \"{id}\"; the configured mods are {string.Join(", ", Config.AllMods.Select(m => m.Id))}.");
                if (mod.Build.Count == 0)
                {
                    throw new AgentException(ErrorCodes.Usage, $"The mod \"{id}\" has no build command in {Config.ConfigFile}.");
                }

                targets.Add(mod);
            }
        }

        var builds = new JsonArray();
        foreach (ModSpec mod in targets)
        {
            List<string> command = [.. mod.Build];
            // A program given as a relative path ("tools/build.sh") is relative to the project root, like every path in the file.
            if (command[0].Contains('/') || command[0].Contains('\\'))
            {
                command[0] = Path.GetFullPath(command[0], Config.ProjectRoot);
            }

            Log.Info($"building {mod.Id}: {string.Join(" ", command)}");
            ChildResult run = ChildProcess.Run(command, Config.ProjectRoot, Log, BuildTimeout);
            if (run.ExitCode != 0)
            {
                string how = run.ExitCode is int code ? $"exit code {code}" : $"no result after {BuildTimeout.TotalMinutes} minutes, stopped";
                throw new AgentException(ErrorCodes.BuildFailed,
                    $"Building {mod.Id} failed ({how}). Last output:\n{string.Join("\n", LogTailForMessage(run.Tail))}",
                    new JsonObject { ["id"] = mod.Id, ["command"] = JsonText.Strings(command), ["exitCode"] = run.ExitCode, ["tail"] = JsonText.Strings(run.Tail) });
            }

            List<string> problems = StageProblems(mod, out _);
            if (problems.Count > 0)
            {
                throw new AgentException(ErrorCodes.StageMissing,
                    $"{mod.Id} built, but its stage is not usable: {string.Join("; ", problems)}. The build must put the mod in {mod.Stage}.");
            }

            builds.Add(new JsonObject
            {
                ["id"] = mod.Id,
                ["command"] = JsonText.Strings(command),
                ["exitCode"] = run.ExitCode,
                ["seconds"] = Math.Round(run.Seconds, 2),
                ["stage"] = mod.Stage,
            });
        }

        return new JsonObject { ["ok"] = true, ["builds"] = builds };
    }

    private JsonObject DeployCore(bool force, ProfileSpec? profile)
    {
        // Everything is checked before anything changes, so a refused deploy leaves the instance as it was.
        var problems = new List<string>();
        foreach (ModSpec mod in Config.AllMods.Where(m => m.Enabled))
        {
            problems.AddRange(StageProblems(mod, out _).Select(p => $"{mod.Id}: {p}"));
        }

        if (problems.Count > 0)
        {
            throw new AgentException(ErrorCodes.StageMissing,
                $"Cannot deploy: {string.Join("; ", problems)}. Build first with 'ksa-agent build' (or 'ksa-agent deploy --build').",
                new JsonObject { ["problems"] = JsonText.Strings(problems) });
        }

        (List<VehicleDesign> designs, List<string> skippedVehicleFolders) = PlanVehicles();
        string? version = designs.Any(VehicleDesigns.NeedsMeta) ? GameVersion() : null;
        if (designs.Any(VehicleDesigns.NeedsMeta) && version is null)
        {
            throw new AgentException(ErrorCodes.Config,
                "Vehicle designs need a meta.toml with the game's version, but game.version is empty and KSA.dll's version cannot be read. Set game.version in ksa-agent.json.");
        }

        Directory.CreateDirectory(Layout.ModsDir);
        var configured = new HashSet<string>(Config.AllMods.Select(m => m.Id), StringComparer.Ordinal);
        var removedMods = new List<string>();
        // Removed first: on a case-insensitive file system a folder spelled differently from its id must go before
        // the mod is copied under its exact id.
        foreach (string folder in Directory.GetDirectories(Layout.ModsDir).Order(StringComparer.Ordinal))
        {
            string name = Path.GetFileName(folder);
            if (!configured.Contains(name))
            {
                FolderSync.DeleteFolder(folder);
                removedMods.Add(name);
            }
        }

        var mods = new JsonArray();
        foreach (ModSpec mod in Config.AllMods)
        {
            string target = Path.Combine(Layout.ModsDir, mod.Id);
            if (!mod.Enabled)
            {
                mods.Add(new JsonObject { ["id"] = mod.Id, ["enabled"] = false, ["installed"] = Directory.Exists(target) });
                continue;
            }

            SyncResult sync = FolderSync.Mirror(mod.Stage, target);
            JsonObject entry = sync.ToJson();
            entry.Insert(0, "id", mod.Id);
            entry.Insert(1, "enabled", true);
            entry.Insert(2, "from", mod.Stage);
            entry.Insert(3, "to", target);
            mods.Add(entry);
        }

        string manifest = ModFiles.WriteManifest(ExpectedManifest());
        bool manifestChanged = WriteIfChanged(Layout.ManifestFile, manifest);

        var content = new JsonArray();
        foreach (ContentSpec spec in Config.Content)
        {
            string target = Path.Combine(Layout.InstanceDir, spec.To.Replace('/', Path.DirectorySeparatorChar));
            if (!Directory.Exists(spec.From))
            {
                content.Add(new JsonObject { ["from"] = spec.From, ["to"] = target, ["skipped"] = true, ["reason"] = "the source folder does not exist" });
                continue;
            }

            // Additive: files already in the instance and not in the source (the player's own) stay.
            JsonObject entry = FolderSync.CopyOver(spec.From, target).ToJson();
            entry.Remove("removed");
            entry.Insert(0, "from", spec.From);
            entry.Insert(1, "to", target);
            content.Add(entry);
        }

        string vehiclesDir = Path.Combine(Layout.InstanceDir, "Vehicles");
        var vehicles = new JsonArray([.. designs.Select(d => (JsonNode?)VehicleDesigns.Install(d, vehiclesDir, version))]);

        JsonObject settings = ApplySettings(profile);
        var result = new JsonObject
        {
            ["ok"] = true,
            ["instance"] = Layout.InstanceDir,
            ["profile"] = profile?.Name,
            ["forced"] = force,
            ["mods"] = mods,
            ["removedMods"] = JsonText.Strings(removedMods),
            ["manifest"] = new JsonObject
            {
                ["file"] = Layout.ManifestFile,
                ["changed"] = manifestChanged,
                ["mods"] = JsonText.Strings(ModFiles.ReadManifest(manifest).Select(e => e.Enabled ? e.Id : e.Id + " (disabled)")),
            },
            ["content"] = content,
            ["vehicles"] = vehicles,
            ["vehicleFoldersSkipped"] = JsonText.Strings(skippedVehicleFolders),
            ["settings"] = settings,
        };
        return result;
    }

    /// <summary>The designs of every configured vehicle folder that exists, checked for usable and unique names.</summary>
    private (List<VehicleDesign> Designs, List<string> Skipped) PlanVehicles()
    {
        var designs = new List<VehicleDesign>();
        var skipped = new List<string>();
        var problems = new List<string>();
        foreach (string folder in Config.Vehicles)
        {
            if (!Directory.Exists(folder))
            {
                skipped.Add(folder);
                continue;
            }

            designs.AddRange(VehicleDesigns.Find(folder, problems));
        }

        // The game's folders are case-insensitive on Windows and macOS, so two names differing only in case would collide.
        foreach (IGrouping<string, VehicleDesign> same in designs.GroupBy(d => d.Id, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
        {
            problems.Add($"the design name \"{same.Key}\" is used by more than one source: {string.Join(", ", same.Select(d => d.Source))}");
        }

        // The game lists a design under the name in its meta.toml, so two folders with the same name there would be one entry.
        foreach (IGrouping<string, VehicleDesign> same in designs.GroupBy(VehicleDesigns.GameName, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
        {
            if (same.Select(d => d.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
            {
                problems.Add($"the game would list more than one design as \"{same.Key}\" (the name in meta.toml): {string.Join(", ", same.Select(d => d.Source))}");
            }
        }

        if (problems.Count > 0)
        {
            throw new AgentException(ErrorCodes.Config, $"Cannot install vehicle designs: {string.Join("; ", problems)}.",
                new JsonObject { ["problems"] = JsonText.Strings(problems) });
        }

        return (designs, skipped);
    }

    /// <summary>
    /// Writes settings.toml for <paramref name="profile"/>: our keys get their values, keys another profile set and
    /// this one does not are deleted, and every other line stays as it is. The file is only written when it changes.
    /// </summary>
    private JsonObject ApplySettings(ProfileSpec? profile)
    {
        string? version = GameVersion();
        SettingsPlan plan = SettingsToml.Plan(Config, profile, version);
        string? existing = File.Exists(Layout.SettingsFile) ? File.ReadAllText(Layout.SettingsFile) : null;
        SettingsEdit edit = SettingsToml.Apply(existing, plan);
        bool written = WriteIfChanged(Layout.SettingsFile, edit.Text);
        return new JsonObject
        {
            ["file"] = Layout.SettingsFile,
            ["profile"] = profile?.Name,
            ["created"] = edit.Created,
            ["written"] = written,
            ["changed"] = JsonText.Strings(edit.Changed),
            ["removed"] = JsonText.Strings(edit.Removed),
            ["lastVersion"] = version,
        };
    }

    private InstanceLock LockInstance() => InstanceLock.Acquire(Layout.LockFile, TimeSpan.FromSeconds(10));

    private void RefuseWhileRunning(string action)
    {
        if (IsRunning(out RunRecord? run))
        {
            throw new AgentException(ErrorCodes.Running,
                $"Instance '{Config.Instance}' is running (process {run!.GamePid ?? run.LauncherPid}); cannot {action} it now. Stop it first with 'ksa-agent stop'.");
        }
    }

    /// <summary>Writes the file (UTF-8, no byte order mark) only when its text differs; true when it was written.</summary>
    private static bool WriteIfChanged(string path, string text)
    {
        if (File.Exists(path) && File.ReadAllText(path) == text)
        {
            return false;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text, new UTF8Encoding(false));
        return true;
    }

    private static IEnumerable<string> LogTailForMessage(IReadOnlyList<string> tail) => tail.Skip(Math.Max(0, tail.Count - 15));
}
