using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json.Nodes;
using KsaAgent.Commands;
using KsaAgent.Common;
using KsaAgent.Configuration;
using KsaAgent.Deployment;
using KsaAgent.Processes;

namespace KsaAgent.Checks;

/// <summary>Manifest and mod.toml, folder mirroring and copying, vehicle designs, the StarMap install and whole deploys.</summary>
public static class DeploymentChecks
{
    public static void Run(CheckRunner checks)
    {
        ModFileChecks(checks);
        Mirroring(checks);
        Vehicles(checks);
        StarMap(checks);
        Deploy(checks);
    }

    private static void ModFileChecks(CheckRunner checks)
    {
        checks.Group("manifest.toml and mod.toml");
        string manifest = ModFiles.WriteManifest([new("agent-bridge", true), new("mod a", true), new("off", false)]);
        checks.Equal(manifest, "[[mods]]\nid = \"Core\"\nenabled = true\n\n[[mods]]\nid = \"agent-bridge\"\nenabled = true\n\n[[mods]]\nid = \"mod a\"\nenabled = true\n\n[[mods]]\nid = \"off\"\nenabled = false\n",
            "the manifest lists Core first, then every mod in order, disabled ones as enabled = false");
        checks.Check(ModFiles.ReadManifest(manifest).SequenceEqual([new("Core", true), new("agent-bridge", true), new("mod a", true), new("off", false)]), "the manifest reads back");
        checks.Check(ModFiles.ReadManifest("[[mods]]\r\nid = 'x' # comment\r\n[[mods]]\r\nenabled = false\r\nid = \"y\"\r\n").SequenceEqual([new("x", true), new("y", false)]),
            "a manifest written by the game or by hand reads too (CRLF, literal strings, any key order)");

        ModInfo declared = ModFiles.ReadModToml("name = \"falling\"\nversion = \"1\"\n\n[StarMap]\nEntryAssembly = \"FallingStar\"\n", "falling");
        checks.Check(declared.EntryAssembly == "FallingStar" && declared.Declared && declared.Name == "falling", "mod.toml: [StarMap] EntryAssembly names the dll");
        ModInfo plain = ModFiles.ReadModToml("name = \"assets\"\n[other]\nEntryAssembly = \"Nope\"\n", "assets-only");
        checks.Check(plain.EntryAssembly == "assets-only" && !plain.Declared, "without [StarMap] the entry assembly is the mod id, and an EntryAssembly elsewhere does not count");
    }

    private static void Mirroring(CheckRunner checks)
    {
        checks.Group("folder mirroring and copying");
        string root = Path.Combine(Path.GetTempPath(), "ksa agent sync " + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            string source = Path.Combine(root, "stage");
            string target = Path.Combine(root, "installed");
            Write(Path.Combine(source, "mod.toml"), "a");
            Write(Path.Combine(source, "Mod.dll"), "dll");
            Write(Path.Combine(source, "Assets", "deep", "x.bin"), "x");
            Write(Path.Combine(source, ".DS_Store"), "finder");
            Write(Path.Combine(target, "Mod.dll"), "old dll");
            Write(Path.Combine(target, "stale.dll"), "stale");
            Write(Path.Combine(target, "OldAssets", "y.bin"), "y");
            Write(Path.Combine(target, "OldAssets", ".DS_Store"), "finder");

            // A reader holding the old file open, as a game holds a loaded DLL.
            var holder = new FileStream(Path.Combine(target, "Mod.dll"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            SyncResult first = FolderSync.Mirror(source, target);
            checks.Check(first.Added.SequenceEqual(["Assets/deep/x.bin", "mod.toml"]) && first.Updated.SequenceEqual(["Mod.dll"]) && first.Removed.SequenceEqual(["OldAssets/y.bin", "stale.dll"]),
                "mirror: adds, updates and removes, and says which", $"{first.ToJson()}");
            using (var reader = new StreamReader(holder))
            {
                checks.Check(reader.ReadToEnd() == "old dll" && !Directory.EnumerateFiles(target, "*.partial", SearchOption.AllDirectories).Any(),
                    "a file is replaced whole by a rename: an open copy keeps its old content, and no temporary file is left");
            }

            checks.Check(!Directory.Exists(Path.Combine(target, "OldAssets")) && !File.Exists(Path.Combine(target, ".DS_Store")) && File.ReadAllText(Path.Combine(target, "Mod.dll")) == "dll",
                "mirror: a folder left empty (but for Finder's file) goes, and Finder's files are not copied");
            SyncResult second = FolderSync.Mirror(source, target);
            checks.Check(!second.Changed && second.Unchanged == 3, "mirror: a second run changes nothing");
            checks.Check(!FolderSync.Compare(source, target).Changed, "compare: an exact copy has no differences");
            File.WriteAllText(Path.Combine(target, "mod.toml"), "changed");
            checks.Check(FolderSync.Compare(source, target).Updated.SequenceEqual(["mod.toml"]), "compare: a changed file is found");

            Write(Path.Combine(target, "meta.toml"), "generated");
            FolderSync.Mirror(source, target, new HashSet<string> { "meta.toml" });
            checks.Check(File.Exists(Path.Combine(target, "meta.toml")), "mirror: a file asked to be kept stays");

            string content = Path.Combine(root, "content");
            string saves = Path.Combine(root, "saves");
            Write(Path.Combine(content, "one", "a.sav"), "new");
            Write(Path.Combine(saves, "one", "a.sav"), "old");
            Write(Path.Combine(saves, "player", "b.sav"), "player's own");
            SyncResult copied = FolderSync.CopyOver(content, saves);
            checks.Check(copied.Updated.SequenceEqual(["one/a.sav"]) && File.ReadAllText(Path.Combine(saves, "player", "b.sav")) == "player's own" && copied.Removed.Count == 0,
                "content copy: replaces its own files and never deletes others");
        }
        finally
        {
            FolderSync.DeleteFolder(root);
        }
    }

    private static void Vehicles(CheckRunner checks)
    {
        checks.Group("vehicle designs");
        var stamp = new DateTime(2026, 8, 10, 6, 44, 36, DateTimeKind.Utc).AddTicks(6350866);
        checks.Equal(VehicleDesigns.MetaToml("PadTest", stamp, "v2026.11.25.5949"),
            "name = \"PadTest\"\ncreated = 2026-08-10T06:44:36.6350866\nupdated = 2026-08-10T06:44:36.6350866\nversion = \"v2026.11.25.5949\"\nsystems = [ \"Sol\", ]\n",
            "meta.toml is the five lines the game reads, dated in UTC with seven digits and no zone");
        checks.Check(VehicleDesigns.IsDesignName("Pad Test_2.b-c") && !VehicleDesigns.IsDesignName("a/b") && !VehicleDesigns.IsDesignName("pad#1") && !VehicleDesigns.IsDesignName(" pad")
            && !VehicleDesigns.IsDesignName("pad."), "design names: letters, digits, space, '-', '_' and '.', no leading space or trailing dot");

        using var project = new TestProject();
        project.WriteFile("designs/Pad Test/vehicle.xml", "<Vehicle id=\"pad\"/>");
        project.WriteFile("designs/Pad Test/parts/extra.xml", "<Part/>");
        project.WriteFile("designs/Has Meta/vehicle.xml", "<Vehicle/>");
        project.WriteFile("designs/Has Meta/meta.toml", "name = \"Has Meta\"\n");
        project.WriteFile("designs/notes/readme.txt", "not a design");
        project.WriteFile("designs/Bare-One.xml", "<Vehicle id=\"bare\"/>");
        File.SetLastWriteTimeUtc(project.PathOf("designs/Bare-One.xml"), stamp);
        AgentLayout layout = project.Layout;
        string vehicles = Path.Combine(layout.InstanceDir, "Vehicles");
        project.WriteFile(".h/instances/test/Vehicles/Player Design/vehicle.xml", "<Vehicle id=\"player\"/>");
        project.WriteFile(".h/instances/test/Vehicles/Pad Test/stale.txt", "from an older deploy");

        var problems = new List<string>();
        List<VehicleDesign> found = VehicleDesigns.Find(project.PathOf("designs"), problems);
        checks.Check(found.Select(d => d.Id).SequenceEqual(["Has Meta", "Pad Test", "Bare-One"]) && problems.Count == 0,
            "a subfolder with vehicle.xml and a bare .xml are designs; a folder without vehicle.xml is not");

        JsonObject result = project.Agent().Deploy(false, false, null);
        JsonArray installed = result["vehicles"]!.AsArray();
        checks.Check(installed.Count == 3 && installed.All(v => (bool?)v!["metaWritten"] == ((string?)v["id"] != "Has Meta")),
            "deploy lists each design and whether its meta.toml was written", installed.ToJsonString());
        checks.Check(File.ReadAllText(Path.Combine(vehicles, "Bare-One", "vehicle.xml")) == "<Vehicle id=\"bare\"/>"
            && File.ReadAllText(Path.Combine(vehicles, "Bare-One", "meta.toml")) == VehicleDesigns.MetaToml("Bare-One", stamp, "v1.2.3.4"),
            "a bare .xml becomes <name>/vehicle.xml with a meta.toml dated by the file and versioned by the game");
        checks.Check(File.Exists(Path.Combine(vehicles, "Pad Test", "parts", "extra.xml")) && File.Exists(Path.Combine(vehicles, "Pad Test", "meta.toml"))
            && !File.Exists(Path.Combine(vehicles, "Pad Test", "stale.txt")), "a design folder is replaced as a whole, with its meta.toml written");
        checks.Equal(File.ReadAllText(Path.Combine(vehicles, "Has Meta", "meta.toml")), "name = \"Has Meta\"\n", "a design's own meta.toml is copied, not rewritten");
        checks.Check(File.ReadAllText(Path.Combine(vehicles, "Player Design", "vehicle.xml")) == "<Vehicle id=\"player\"/>", "designs saved in the game are never touched");
        checks.Check(result["vehicleFoldersSkipped"]!.AsArray().Select(n => (string?)n).SequenceEqual([project.PathOf("missing designs")]), "a vehicle folder that does not exist is skipped and reported");
        JsonObject again = project.Agent().Deploy(false, false, null);
        checks.Check(again["vehicles"]!.AsArray().All(v => (bool?)v!["changed"] == false), "a second deploy changes no design");

        // The game lists a design under the name in its meta.toml, whatever its folder is called.
        project.WriteFile("designs/Renamed/vehicle.xml", "<Vehicle/>");
        project.WriteFile("designs/Renamed/meta.toml", "# saved by the game as\nname = \"Old Name\" # then the folder was renamed\nversion = \"v1\"\n\n[other]\nname = \"not this\"\n");
        JsonObject renamed = project.Agent().Deploy(false, false, null)["vehicles"]!.AsArray().First(v => (string?)v!["id"] == "Renamed")!.AsObject();
        checks.Check((string?)renamed["name"] == "Old Name" && installed.All(v => (string?)v!["name"] == (string?)v["id"]),
            "deploy reports the name the game lists each design under: its meta.toml's name, else the design's own", renamed.ToJsonString());
        JsonObject doctor = project.Agent().Doctor();
        checks.Check(doctor["checks"]!.AsArray().Any(c => ((string?)c!["detail"])!.Contains("Renamed (listed in the game as \"Old Name\")")), "doctor says when the game uses another name than the folder's");
        project.WriteFile("designs/Old Name.xml", "<Vehicle/>");
        AgentException? twice = ConfigChecks.Failure(() => project.Agent().Deploy(false, false, null));
        checks.Check(twice?.Code == ErrorCodes.Config && twice.Message.Contains("more than one design as \"Old Name\""), "two designs the game would list under one name stop the deploy", twice?.Message);
        File.Delete(project.PathOf("designs/Old Name.xml"));

        // A controller build that is older than its sources.
        project.WriteFile("h/artifacts/bin/ksa-agent.dll", "build");
        project.WriteFile("h/src/KsaAgent/KsaAgent.csproj", "<Project/>");
        project.WriteFile("h/src/KsaAgent/Cli/App.cs", "class A;");
        project.WriteFile("h/src/KsaAgent/obj/Generated.cs", "class G;");
        project.WriteFile("h/src/KsaAgent/notes.md", "notes");
        string build = project.PathOf("h/artifacts/bin/ksa-agent.dll");
        string[] sources = [project.PathOf("h/src/KsaAgent"), project.PathOf("h/src/Shared")];
        DateTime builtAt = new(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(build, builtAt);
        foreach (string file in Directory.EnumerateFiles(project.PathOf("h/src"), "*", SearchOption.AllDirectories))
        {
            File.SetLastWriteTimeUtc(file, builtAt.AddHours(-1));
        }

        checks.Check(BuildFreshness.SourceRoot(build) == project.PathOf("h/src") && BuildFreshness.SourceRoot(project.PathOf("designs/Bare-One.xml")) is null,
            "the controller's sources are found beside a build in its usual place, and not beside a copy elsewhere");
        checks.Check(BuildFreshness.NewerSource(build, sources) is null, "a build newer than every source is current");
        File.SetLastWriteTimeUtc(project.PathOf("h/src/KsaAgent/obj/Generated.cs"), builtAt.AddHours(2));
        File.SetLastWriteTimeUtc(project.PathOf("h/src/KsaAgent/notes.md"), builtAt.AddHours(2));
        checks.Check(BuildFreshness.NewerSource(build, sources) is null, "build output and files that are not sources do not make a build stale");
        File.SetLastWriteTimeUtc(project.PathOf("h/src/KsaAgent/Cli/App.cs"), builtAt.AddHours(1));
        checks.Check(BuildFreshness.NewerSource(build, sources) == project.PathOf("h/src/KsaAgent/Cli/App.cs"), "a source written after the build is named");
        checks.Check(doctor["checks"]!.AsArray().Any(c => (string?)c!["name"] == "controller" && (bool?)c["ok"] == true), "doctor has a check for the controller's own build");

        project.WriteFile("designs/bad#name.xml", "<Vehicle/>");
        AgentException? bad = ConfigChecks.Failure(() => project.Agent().Deploy(false, false, null));
        checks.Check(bad?.Code == ErrorCodes.Config && bad.Message.Contains("bad#name.xml"), "a design name the game cannot use stops the deploy, naming the file", bad?.Message);
    }

    private static void StarMap(CheckRunner checks)
    {
        checks.Group("StarMap install");
        using var project = new TestProject();
        string zip = project.PathOf("release/StarMap-9.9.9.zip");
        Directory.CreateDirectory(Path.GetDirectoryName(zip)!);
        using (ZipArchive archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            foreach (string name in new[] { "StarMap.dll", "StarMap.exe", "StarMap.Core.dll", "0Harmony.dll" })
            {
                using StreamWriter writer = new(archive.CreateEntry(name).Open());
                writer.Write(name);
            }
        }

        string sha = StarMapInstaller.Sha256(zip);
        var downloader = new FakeDownloader(zip);
        var installer = new StarMapInstaller(downloader, ProgressLog.Silent);
        AgentLayout layout = project.Layout;
        StarMapRelease pinned = installer.Resolve("9.9.9", sha);
        checks.Check(pinned.Url == StarMapInstaller.AssetUri("9.9.9") && downloader.Texts == 0, "a pinned version with a hash needs no API call");
        checks.Check(pinned.Url.ToString() == "https://github.com/StarMapLoader/StarMap/releases/download/9.9.9/StarMap-9.9.9.zip", "the asset address follows the release naming");

        StarMapInstall first = installer.Install(pinned, layout, force: false);
        checks.Check(first.Downloaded && first.Extracted && File.Exists(Path.Combine(layout.StarMapDir("9.9.9"), "StarMap.dll")) && File.Exists(layout.StarMapZip("9.9.9")),
            "the zip is downloaded, verified and unpacked into starmap/<version>");
        StarMapInstall second = installer.Install(pinned, layout, force: false);
        checks.Check(!second.Downloaded && !second.Extracted && downloader.Downloads == 1, "installing again does nothing");
        installer.Install(pinned, layout, force: true);
        checks.Check(downloader.Downloads == 2, "--force downloads and unpacks again");

        StarMapRelease wrong = pinned with { Version = "9.9.8", Sha256 = new string('a', 64) };
        AgentException? mismatch = ConfigChecks.Failure(() => installer.Install(wrong, layout, force: false));
        checks.Check(mismatch?.Code == ErrorCodes.HashMismatch && !File.Exists(layout.StarMapZip("9.9.8")) && !Directory.Exists(layout.StarMapDir("9.9.8")),
            "a download whose hash does not match is refused and deleted", mismatch?.Message);
        checks.Check(mismatch?.Details?["expected"] is not null && (string?)mismatch.Details["actual"] == sha, "the error names both hashes");

        string json = $$"""{ "tag_name": "9.9.9", "assets": [ { "name": "StarMap-9.9.9.zip", "browser_download_url": "https://example.invalid/StarMap-9.9.9.zip", "digest": "sha256:{{sha.ToUpperInvariant()}}" } ] }""";
        downloader.Text = json;
        StarMapRelease latest = installer.Resolve("latest", string.Empty);
        checks.Check(latest.Version == "9.9.9" && latest.Sha256 == sha && latest.Url.Host == "example.invalid" && downloader.LastUri!.AbsolutePath.EndsWith("/releases/latest", StringComparison.Ordinal),
            "\"latest\" asks the GitHub API and takes the tag, the asset and its digest");
        checks.Check(ConfigChecks.Failure(() => StarMapInstaller.ParseRelease("""{ "tag_name": "1", "assets": [ { "name": "StarMap-1.zip", "browser_download_url": "https://x/y" } ] }"""))?.Code == ErrorCodes.DownloadFailed,
            "a release without a published digest is refused (it could not be verified)");

        string notStarMap = project.PathOf("release/other.zip");
        using (ZipArchive archive = ZipFile.Open(notStarMap, ZipArchiveMode.Create))
        {
            archive.CreateEntry("readme.txt");
        }

        var other = new StarMapInstaller(new FakeDownloader(notStarMap), ProgressLog.Silent);
        AgentException? notIt = ConfigChecks.Failure(() => other.Install(new StarMapRelease("9.9.7", StarMapInstaller.AssetUri("9.9.7"), StarMapInstaller.Sha256(notStarMap)), layout, false));
        checks.Check(notIt?.Message.Contains("StarMap.dll") == true && !Directory.Exists(layout.StarMapDir("9.9.7")), "a zip without StarMap.dll is not installed");

        checks.Group("setup");
        File.WriteAllText(project.PathOf("ksa-agent.json"), File.ReadAllText(project.PathOf("ksa-agent.json")).Replace("\"0.5.4\"", "\"9.9.6\"").Replace(new string('0', 64), sha));
        project.WriteFile("designs/Pad/vehicle.xml", "<Vehicle/>");
        var setupAgent = new Agent(project.Context(downloader: new FakeDownloader(zip)));
        JsonObject setup = setupAgent.Setup(false, "high");
        checks.Check((bool?)setup["ok"] == true && (bool?)setup["starmap"]?["downloaded"] == true && (bool?)setup["instance"]?["created"] == true
            && File.Exists(Path.Combine(project.Layout.StarMapDir("9.9.6"), "StarMap.dll")) && (string?)setup["deploy"]?["profile"] == "high",
            "setup installs StarMap, creates the instance and deploys with the chosen profile", setup.ToJsonString());
        JsonObject setupAgain = new Agent(project.Context(downloader: new FakeDownloader(zip))).Setup(false, null);
        checks.Check((bool?)setupAgain["starmap"]?["downloaded"] == false && (bool?)setupAgain["instance"]?["created"] == false, "setup a second time downloads nothing");
    }

    private static void Deploy(CheckRunner checks)
    {
        checks.Group("deploy");
        using var project = new TestProject();
        project.WriteFile("content/saves/Quick/save.bin", "save");
        project.WriteFile(".h/instances/test/saves/Mine/save.bin", "mine");
        project.WriteFile(".h/instances/test/mods/stray-mod/mod.toml", "name = \"stray-mod\"\n");
        project.WriteFile(".h/instances/test/mods/agent-bridge/Old.dll", "old");
        project.WriteFile(".h/instances/test/logs/KittenSpaceAgency.1.log", "game log");
        AgentLayout layout = project.Layout;

        JsonObject result = project.Agent().Deploy(false, false, null);
        JsonObject bridge = result["mods"]![0]!.AsObject();
        checks.Check((string?)bridge["id"] == "agent-bridge" && bridge["added"]!.AsArray().Count == 2 && bridge["removed"]!.AsArray().Select(n => (string?)n).SequenceEqual(["Old.dll"]),
            "the bridge's stage is mirrored, removing what is no longer staged", bridge.ToJsonString());
        checks.Check(result["removedMods"]!.AsArray().Select(n => (string?)n).SequenceEqual(["stray-mod"]) && !Directory.Exists(Path.Combine(layout.ModsDir, "stray-mod")),
            "a mod folder the configuration does not name is removed (it would stop the game at a window)");
        checks.Check(File.Exists(Path.Combine(layout.ModsDir, "mod-a", "Assets", "texture.bin")) && !Directory.Exists(Path.Combine(layout.ModsDir, "mod-off")),
            "enabled mods are installed with their assets; a disabled one is not copied");
        checks.Equal(File.ReadAllText(layout.ManifestFile), ModFiles.WriteManifest([new("agent-bridge", true), new("mod-a", true), new("mod-off", false)]),
            "manifest.toml lists Core, the bridge and the mods in order");
        checks.Check(File.ReadAllText(Path.Combine(layout.GameLogsDir, "KittenSpaceAgency.1.log")) == "game log" && File.ReadAllText(Path.Combine(layout.InstanceDir, "saves", "Mine", "save.bin")) == "mine",
            "other instance folders and the player's saves are left alone");
        checks.Check(File.Exists(Path.Combine(layout.InstanceDir, "saves", "Quick", "save.bin")) && (bool?)result["content"]![1]!["skipped"] == true, "content is copied; a missing content folder is skipped");
        string settings = File.ReadAllText(layout.SettingsFile);
        checks.Check(settings.Contains("width = 960") && settings.Contains("lastVersion = \"v1.2.3.4\"") && settings.Contains("masterVolume = 5") && (string?)result["profile"] == "low",
            "settings.toml gets the defaults, the top-level settings and the default profile's", settings);

        JsonObject again = project.Agent().Deploy(false, false, null);
        checks.Check(again["mods"]!.AsArray().All(m => m!["added"] is null || (m["added"]!.AsArray().Count == 0 && m["updated"]!.AsArray().Count == 0))
            && (bool?)again["manifest"]?["changed"] == false && (bool?)again["settings"]?["written"] == false, "deploying again changes nothing", again.ToJsonString());

        JsonObject high = project.Agent().Deploy(false, false, "high");
        settings = File.ReadAllText(layout.SettingsFile);
        checks.Check(settings.Contains("width = 1280") && !settings.Contains("ambientOcclusion") && high["settings"]!["removed"]!.AsArray().Count == 1,
            "deploying with another profile switches its keys and removes the other's");

        File.Delete(project.PathOf("stage/mod-a/mod.toml"));
        string manifestBefore = File.ReadAllText(layout.ManifestFile);
        AgentException? missing = ConfigChecks.Failure(() => project.Agent().Deploy(false, false, null));
        checks.Check(missing?.Code == ErrorCodes.StageMissing && missing.Message.Contains("mod-a") && missing.Message.Contains("ksa-agent build"),
            "a mod whose stage is incomplete stops the deploy and says to build", missing?.Message);
        checks.Check(File.ReadAllText(layout.ManifestFile) == manifestBefore && File.Exists(Path.Combine(layout.ModsDir, "mod-a", "mod-a.dll")), "a refused deploy changes nothing");
        project.WriteFile("stage/mod-a/mod.toml", "name = \"mod-a\"\n");

        using Process self = Process.GetCurrentProcess();
        new RunRecord
        {
            Instance = "test", State = RunRecord.Running, LauncherPid = Environment.ProcessId, LauncherStartUtc = self.StartTime.ToUniversalTime(),
            GamePid = Environment.ProcessId, GameStartUtc = self.StartTime.ToUniversalTime(), StartedUtc = DateTime.UtcNow, CommandLine = [], WorkingDirectory = "",
            StdoutLog = layout.StdoutLog, HostKind = "dotnet", Strategy = "test", Profile = "low",
        }.Save(layout.RunFile);
        AgentException? running = ConfigChecks.Failure(() => project.Agent().Deploy(false, false, null));
        checks.Check(running?.Code == ErrorCodes.Running && running.Message.Contains("ksa-agent stop"), "deploy refuses while the instance runs");
        checks.Check((bool?)project.Agent().Deploy(false, true, null)["forced"] == true, "--force deploys anyway");
        File.Delete(layout.RunFile);

        JsonObject doctor = project.Agent().Doctor();
        string[] failed = [.. doctor["checks"]!.AsArray().Where(c => (bool?)c!["ok"] != true).Select(c => (string)c!["name"]!)];
        checks.Check(failed.SequenceEqual(["gameVersion"]) || failed.Length == 0, "after a deploy the doctor is content (a fake KSA.dll has no version to compare)", string.Join(", ", failed));
        checks.Check(doctor["checks"]!.AsArray().Any(c => (string?)c!["name"] == "profiles" && ((string?)c["detail"])!.Contains("high (big)")), "the doctor lists the profiles with their descriptions");
    }

    private static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private sealed class FakeDownloader(string zip) : IDownloader
    {
        public int Downloads { get; private set; }

        public int Texts { get; private set; }

        public string Text { get; set; } = "{}";

        public Uri? LastUri { get; private set; }

        public string GetText(Uri uri)
        {
            Texts++;
            LastUri = uri;
            return Text;
        }

        public void Download(Uri uri, string destination)
        {
            Downloads++;
            LastUri = uri;
            File.Copy(zip, destination, overwrite: true);
        }
    }
}
