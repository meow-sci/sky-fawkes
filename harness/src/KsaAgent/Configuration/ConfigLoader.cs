using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using KsaAgent.Commands;
using KsaAgent.Common;
using KsaAgent.Scenarios;

namespace KsaAgent.Configuration;

/// <summary>
/// Finds, merges and validates ksa-agent.json. Validation is strict and complete: an unknown key or a wrong type is
/// an error naming the file and the key, and every problem is reported at once.
/// </summary>
internal static partial class ConfigLoader
{
    public const string GameDirEnv = "KSA_GAME_DIR";
    public const string InstanceEnv = "KSA_AGENT_INSTANCE";
    public const string ProfileEnv = "KSA_AGENT_PROFILE";

    private static readonly Shape Schema = new ObjectShape(new Dictionary<string, Shape>
    {
        ["home"] = Shape.Text,
        ["game"] = new ObjectShape(new Dictionary<string, Shape> { ["path"] = Shape.Text, ["version"] = Shape.Text }),
        ["starmap"] = new ObjectShape(new Dictionary<string, Shape> { ["version"] = Shape.Text, ["sha256"] = Shape.Text }),
        ["instance"] = Shape.Text,
        ["bridge"] = new ObjectShape(new Dictionary<string, Shape> { ["id"] = Shape.Text, ["stage"] = Shape.Text, ["build"] = Shape.TextList }),
        ["mods"] = new ArrayShape(new ObjectShape(new Dictionary<string, Shape>
        {
            ["id"] = Shape.Text,
            ["stage"] = Shape.Text,
            ["build"] = Shape.TextList,
            ["enabled"] = Shape.Flag,
        })),
        ["content"] = new ArrayShape(new ObjectShape(new Dictionary<string, Shape> { ["from"] = Shape.Text, ["to"] = Shape.Text })),
        ["vehicles"] = Shape.TextList,
        ["settings"] = Shape.SettingsMap,
        ["profile"] = Shape.Text,
        ["profiles"] = new MapShape(new ObjectShape(new Dictionary<string, Shape>
        {
            ["description"] = Shape.Text,
            ["settings"] = Shape.SettingsMap,
            ["env"] = Shape.EnvMap,
            ["startup"] = Shape.ObjectList,
        }), "an object of profiles"),
        ["launch"] = new ObjectShape(new Dictionary<string, Shape>
        {
            ["args"] = Shape.TextList,
            ["env"] = Shape.EnvMap,
            ["readyTimeoutSeconds"] = Shape.Number,
            ["startup"] = Shape.ObjectList,
        }),
        ["video"] = new ObjectShape(new Dictionary<string, Shape> { ["obs"] = Shape.Text, ["window"] = Shape.Text, ["ffmpeg"] = Shape.Text }),
    });

    /// <summary>Finds ksa-agent.json: the given file, or the nearest one at or above <paramref name="workingDirectory"/>.</summary>
    public static string Find(string? explicitFile, string workingDirectory)
    {
        if (!string.IsNullOrWhiteSpace(explicitFile))
        {
            string full = Path.GetFullPath(explicitFile, workingDirectory);
            return File.Exists(full)
                ? full
                : throw new AgentException(ErrorCodes.Config, $"The configuration file {full} does not exist.");
        }

        for (DirectoryInfo? folder = new(workingDirectory); folder is not null; folder = folder.Parent)
        {
            string candidate = Path.Combine(folder.FullName, AgentConfig.FileName);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new AgentException(ErrorCodes.Config,
            $"No {AgentConfig.FileName} in {workingDirectory} or any folder above it. Run from inside the project or pass --config <file>.");
    }

    /// <summary>Loads the configuration, applying the local override and the environment variables.</summary>
    /// <param name="environment">Reads an environment variable; injected so checks do not depend on the machine.</param>
    public static AgentConfig Load(string? explicitFile, string workingDirectory, Func<string, string?> environment)
    {
        string file = Find(explicitFile, workingDirectory);
        string root = Path.GetDirectoryName(file)!;
        string localFile = Path.Combine(root, AgentConfig.LocalFileName);
        var problems = new List<string>();

        JsonObject? main = Read(file, problems);
        JsonObject? local = File.Exists(localFile) ? Read(localFile, problems) : null;
        if (main is not null)
        {
            Schema.Check(main, "", file, problems);
        }

        if (local is not null)
        {
            Schema.Check(local, "", localFile, problems);
        }

        if (problems.Count > 0 || main is null)
        {
            throw Invalid(problems);
        }

        JsonObject merged = local is null ? main : Merge(main, local);
        var context = new Origin(file, local is null ? null : localFile, local);
        AgentConfig config = Build(merged, root, workingDirectory, context, environment, problems);
        if (problems.Count > 0)
        {
            throw Invalid(problems);
        }

        return config with { LocalConfigFile = local is null ? null : localFile };
    }

    /// <summary>Objects merge member by member, recursively; anything else in <paramref name="over"/> replaces.</summary>
    public static JsonObject Merge(JsonObject baseObject, JsonObject over)
    {
        var result = (JsonObject)baseObject.DeepClone();
        foreach (KeyValuePair<string, JsonNode?> pair in over)
        {
            result[pair.Key] = result[pair.Key] is JsonObject inner && pair.Value is JsonObject overInner
                ? Merge(inner, overInner)
                : pair.Value?.DeepClone();
        }

        return result;
    }

    /// <summary>True when <paramref name="name"/> can be a single folder name on every supported system.</summary>
    public static bool IsFolderName(string name) =>
        name.Length > 0 && name.Trim() == name && name != "." && name != ".." && !name.EndsWith('.') &&
        name.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) < 0 && !name.Any(char.IsControl);

    private static JsonObject? Read(string path, List<string> problems)
    {
        try
        {
            return JsonText.ParseObject(File.ReadAllText(path));
        }
        catch (FormatException error)
        {
            problems.Add($"{path}: {error.Message}");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            problems.Add($"{path}: cannot be read: {error.Message}");
        }

        return null;
    }

    private static AgentException Invalid(List<string> problems) =>
        new(ErrorCodes.Config,
            problems.Count == 1 ? problems[0] : $"The configuration has {problems.Count} problems:\n  " + string.Join("\n  ", problems),
            new JsonObject { ["problems"] = JsonText.Strings(problems) });

    private static AgentConfig Build(JsonObject json, string root, string workingDirectory, Origin origin, Func<string, string?> environment, List<string> problems)
    {
        string Full(string relative) => Path.GetFullPath(relative, root);

        string home = Text(json["home"]) ?? ".harness";
        if (home.Trim().Length == 0)
        {
            problems.Add(origin.Say("home", "must not be empty"));
        }

        // A path in the file is relative to the project; one in the environment is relative to where the command runs.
        string gamePath = Text(json["game"]?["path"]) ?? string.Empty;
        string gameSource = gamePath.Trim().Length > 0 ? "game.path" : string.Empty;
        gamePath = gameSource.Length > 0 ? Full(gamePath.Trim()) : string.Empty;
        string? gameFromEnv = environment(GameDirEnv);
        if (!string.IsNullOrWhiteSpace(gameFromEnv))
        {
            gamePath = Path.GetFullPath(gameFromEnv.Trim(), workingDirectory);
            gameSource = GameDirEnv;
        }

        string starMapVersion = Text(json["starmap"]?["version"]) ?? "latest";
        if (starMapVersion != "latest" && !VersionPattern().IsMatch(starMapVersion))
        {
            problems.Add(origin.Say("starmap.version", $"must be \"latest\" or a release tag such as \"0.5.4\", not \"{starMapVersion}\""));
        }

        string sha = (Text(json["starmap"]?["sha256"]) ?? string.Empty).Trim().ToLowerInvariant();
        if (sha.Length > 0 && !Sha256Pattern().IsMatch(sha))
        {
            problems.Add(origin.Say("starmap.sha256", "must be 64 hexadecimal digits, or empty"));
        }

        string instance = Text(json["instance"]) ?? "default";
        string instanceSource = "config";
        string? instanceFromEnv = environment(InstanceEnv);
        if (!string.IsNullOrWhiteSpace(instanceFromEnv))
        {
            instance = instanceFromEnv.Trim();
            instanceSource = InstanceEnv;
        }

        if (!IsFolderName(instance))
        {
            problems.Add(instanceSource == "config"
                ? origin.Say("instance", $"\"{instance}\" is not a usable folder name")
                : $"{InstanceEnv}=\"{instance}\" is not a usable folder name");
        }

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ModSpec bridge = ParseMod(json["bridge"] as JsonObject, "bridge", root, origin, ids, problems, isBridge: true);
        var mods = new List<ModSpec>();
        if (json["mods"] is JsonArray modList)
        {
            for (int i = 0; i < modList.Count; i++)
            {
                mods.Add(ParseMod(modList[i] as JsonObject, $"mods[{i}]", root, origin, ids, problems, isBridge: false));
            }
        }

        var content = new List<ContentSpec>();
        if (json["content"] is JsonArray contentList)
        {
            for (int i = 0; i < contentList.Count; i++)
            {
                string key = $"content[{i}]";
                string? from = Text(contentList[i]?["from"]);
                string? to = Text(contentList[i]?["to"]);
                if (string.IsNullOrWhiteSpace(from))
                {
                    problems.Add(origin.Say(key + ".from", "is required"));
                }

                if (string.IsNullOrWhiteSpace(to))
                {
                    problems.Add(origin.Say(key + ".to", "is required (a folder inside the instance, such as \"Vehicles\")"));
                }
                else if (!IsInsideRelative(to))
                {
                    problems.Add(origin.Say(key + ".to", $"must be a relative folder that stays inside the instance, not \"{to}\""));
                }

                if (!string.IsNullOrWhiteSpace(from) && IsInsideRelative(to ?? string.Empty))
                {
                    content.Add(new ContentSpec(Full(from), to!.Replace('\\', '/').Trim('/')));
                }
            }
        }

        var vehicles = new List<string>();
        List<string> vehicleFolders = TextList(json["vehicles"]);
        for (int i = 0; i < vehicleFolders.Count; i++)
        {
            if (vehicleFolders[i].Trim().Length == 0)
            {
                problems.Add(origin.Say($"vehicles[{i}]", "must be a folder path, not empty"));
                continue;
            }

            vehicles.Add(Full(vehicleFolders[i].Trim()));
        }

        List<SettingSpec> settings = ParseSettings(json["settings"] as JsonObject, "settings", origin, problems);
        List<ProfileSpec> profiles = [];
        if (json["profiles"] is JsonObject profileMap)
        {
            foreach (KeyValuePair<string, JsonNode?> pair in profileMap)
            {
                string key = $"profiles.{pair.Key}";
                if (!ProfilePattern().IsMatch(pair.Key))
                {
                    problems.Add(origin.Say(key, "a profile name is made of letters, digits, '.', '-' and '_'"));
                }

                var profile = pair.Value as JsonObject ?? [];
                profiles.Add(new ProfileSpec(
                    pair.Key,
                    Text(profile["description"]) ?? string.Empty,
                    ParseSettings(profile["settings"] as JsonObject, key + ".settings", origin, problems),
                    ParseEnv(profile["env"] as JsonObject, key + ".env", origin, problems),
                    ParseStartup(profile["startup"] as JsonArray, key + ".startup", origin, problems)));
            }
        }

        string profileName = Text(json["profile"]) ?? string.Empty;
        string profileSource = profileName.Length > 0 ? "config" : string.Empty;
        string? profileFromEnv = environment(ProfileEnv);
        if (!string.IsNullOrWhiteSpace(profileFromEnv))
        {
            profileName = profileFromEnv.Trim();
            profileSource = ProfileEnv;
        }

        if (profileName.Length > 0 && profiles.All(p => p.Name != profileName))
        {
            string where = profileSource == ProfileEnv ? $"{ProfileEnv}=\"{profileName}\"" : origin.Say("profile", $"\"{profileName}\"");
            problems.Add($"{where} names a profile that does not exist; {DescribeProfiles(profiles)}");
        }

        double timeout = 240;
        if (JsonText.TryNumber(json["launch"]?["readyTimeoutSeconds"], out double givenTimeout))
        {
            timeout = givenTimeout;
            if (timeout is <= 0 or > 86_400)
            {
                problems.Add(origin.Say("launch.readyTimeoutSeconds", "must be more than 0 and at most 86400"));
            }
        }

        return new AgentConfig
        {
            ProjectRoot = root,
            ConfigFile = origin.MainFile,
            Home = Full(home.Trim().Length == 0 ? ".harness" : home),
            GamePath = gamePath,
            GamePathSource = gameSource,
            GameVersion = (Text(json["game"]?["version"]) ?? string.Empty).Trim(),
            StarMapVersion = starMapVersion,
            StarMapSha256 = sha,
            Instance = instance,
            InstanceSource = instanceSource,
            Bridge = bridge,
            Mods = mods,
            Content = content,
            Vehicles = vehicles,
            Settings = settings,
            Profiles = profiles,
            Profile = profileName,
            ProfileSource = profileSource,
            LaunchArgs = TextList(json["launch"]?["args"]),
            LaunchEnv = ParseEnv(json["launch"]?["env"] as JsonObject, "launch.env", origin, problems),
            ReadyTimeoutSeconds = timeout,
            LaunchStartup = ParseStartup(json["launch"]?["startup"] as JsonArray, "launch.startup", origin, problems),
            VideoObs = Text(json["video"]?["obs"]) is { } obs && obs.Trim().Length > 0 ? Full(obs.Trim()) : string.Empty,
            VideoWindow = Text(json["video"]?["window"]) is { } window && window.Trim().Length > 0 ? window.Trim() : AgentConfig.DefaultVideoWindow,
            VideoFfmpeg = Text(json["video"]?["ffmpeg"]) is { } ffmpeg && ffmpeg.Trim().Length > 0 ? Full(ffmpeg.Trim()) : string.Empty,
        };
    }

    /// <summary>"the profiles are: low (...), high (...)" or "no profiles are defined", for error messages.</summary>
    public static string DescribeProfiles(IReadOnlyList<ProfileSpec> profiles) =>
        profiles.Count == 0
            ? "no profiles are defined"
            : "the profiles are: " + string.Join(", ", profiles.Select(p => p.Description.Length > 0 ? $"{p.Name} ({p.Description})" : p.Name));

    private static ModSpec ParseMod(JsonObject? json, string key, string root, Origin origin, HashSet<string> ids, List<string> problems, bool isBridge)
    {
        if (json is null)
        {
            problems.Add(origin.Say(key, isBridge ? "is required: { \"id\": ..., \"stage\": ..., \"build\": [...] }" : "must be an object"));
            return new ModSpec(string.Empty, root, [], true);
        }

        string id = Text(json["id"]) ?? string.Empty;
        string stage = Text(json["stage"]) ?? string.Empty;
        if (id.Length == 0)
        {
            problems.Add(origin.Say(key + ".id", "is required (the mod's folder name)"));
        }
        else if (!IsFolderName(id))
        {
            problems.Add(origin.Say(key + ".id", $"\"{id}\" is not a usable folder name"));
        }
        else if (string.Equals(id, "Core", StringComparison.OrdinalIgnoreCase))
        {
            problems.Add(origin.Say(key + ".id", "\"Core\" is the game's own content and is always loaded first"));
        }
        else if (!ids.Add(id))
        {
            problems.Add(origin.Say(key + ".id", $"\"{id}\" is used twice (mod folder names must differ even ignoring case)"));
        }

        if (stage.Trim().Length == 0)
        {
            problems.Add(origin.Say(key + ".stage", "is required (the folder the build stages the mod into)"));
        }

        List<string> build = TextList(json["build"]);
        if (build.Count > 0 && build[0].Trim().Length == 0)
        {
            problems.Add(origin.Say(key + ".build", "must start with a program name"));
        }

        bool enabled = json["enabled"] is not JsonValue flag || flag.GetValue<bool>();
        return new ModSpec(id, Path.GetFullPath(stage.Trim().Length == 0 ? "." : stage, root), build, enabled);
    }

    private static List<SettingSpec> ParseSettings(JsonObject? json, string key, Origin origin, List<string> problems)
    {
        var settings = new List<SettingSpec>();
        if (json is null)
        {
            return settings;
        }

        foreach (KeyValuePair<string, JsonNode?> pair in json)
        {
            int dot = pair.Key.LastIndexOf('.');
            if (dot <= 0 || dot == pair.Key.Length - 1 || pair.Key.Split('.').Any(part => part.Trim().Length == 0 || part.Trim() != part))
            {
                problems.Add(origin.Say($"{key}.{pair.Key}", "must be written \"section.key\", such as \"display.width\""));
                continue;
            }

            settings.Add(new SettingSpec(pair.Key[..dot], pair.Key[(dot + 1)..], pair.Value?.DeepClone()));
        }

        return settings;
    }

    private static Dictionary<string, string?> ParseEnv(JsonObject? json, string key, Origin origin, List<string> problems)
    {
        var env = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (json is null)
        {
            return env;
        }

        foreach (KeyValuePair<string, JsonNode?> pair in json)
        {
            if (pair.Key.Length == 0 || pair.Key.Contains('='))
            {
                problems.Add(origin.Say($"{key}.{pair.Key}", "is not a usable environment variable name"));
                continue;
            }

            env[pair.Key] = Text(pair.Value);
        }

        return env;
    }

    private static List<CallStep> ParseStartup(JsonArray? json, string key, Origin origin, List<string> problems)
    {
        var calls = new List<CallStep>();
        if (json is null)
        {
            return calls;
        }

        for (int i = 0; i < json.Count; i++)
        {
            string where = $"{key}[{i}]";
            if (json[i] is not JsonObject entry)
            {
                continue;
            }

            CallStep? call = ScenarioParser.ParseCall(entry, i, allowSave: false, [], (field, problem) => problems.Add(origin.Say($"{where}.{field}", problem)));
            if (call is not null)
            {
                calls.Add(call);
            }
        }

        return calls;
    }

    private static bool IsInsideRelative(string path)
    {
        string normal = path.Replace('\\', '/').Trim();
        return normal.Length > 0 && !Path.IsPathRooted(normal) && !normal.Contains(':') &&
               normal.Split('/', StringSplitOptions.RemoveEmptyEntries).All(part => part != ".." && part != ".");
    }

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;

    private static List<string> TextList(JsonNode? node) => node is JsonArray array ? [.. array.Select(item => Text(item) ?? string.Empty)] : [];

    [GeneratedRegex(@"^[0-9A-Za-z][0-9A-Za-z._\-]*$")]
    private static partial Regex VersionPattern();

    [GeneratedRegex(@"^[0-9a-f]{64}$")]
    private static partial Regex Sha256Pattern();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._\-]*$")]
    private static partial Regex ProfilePattern();

    /// <summary>Says which file a merged key came from, so a problem points at the file to edit.</summary>
    private sealed class Origin(string mainFile, string? localFile, JsonObject? local)
    {
        public string MainFile { get; } = mainFile;

        public string Say(string key, string problem) => $"{FileOf(key)}: '{key}' {problem}";

        private string FileOf(string key)
        {
            if (localFile is null || local is null)
            {
                return MainFile;
            }

            // Arrays are replaced whole, so the first segment decides for them; objects are followed as far as they go.
            JsonNode? node = local;
            foreach (string part in key.Split('.'))
            {
                string name = part.Split('[')[0];
                if (node is not JsonObject map || !map.TryGetPropertyValue(name, out node))
                {
                    return MainFile;
                }

                if (part.Contains('['))
                {
                    return localFile;
                }
            }

            return localFile;
        }
    }

    /// <summary>The expected type of a configuration value, for the per-file check.</summary>
    private abstract class Shape
    {
        public static readonly Shape Text = new ScalarShape("a string", JsonValueKind.String);
        public static readonly Shape Number = new ScalarShape("a number", JsonValueKind.Number);
        public static readonly Shape Flag = new ScalarShape("true or false", JsonValueKind.True, JsonValueKind.False);
        public static readonly Shape TextList = new ArrayShape(Text);
        public static readonly Shape ObjectList = new ArrayShape(new AnyObjectShape());

        /// <summary>"section.key": string, number, true/false, or null to stop managing the key.</summary>
        public static readonly Shape SettingsMap = new MapShape(
            new ScalarShape("a string, number, true/false or null", JsonValueKind.String, JsonValueKind.Number, JsonValueKind.True, JsonValueKind.False, JsonValueKind.Null),
            "an object of \"section.key\": value");

        /// <summary>NAME: value, or null to remove the variable from the game's environment.</summary>
        public static readonly Shape EnvMap = new MapShape(new ScalarShape("a string or null", JsonValueKind.String, JsonValueKind.Null), "an object of NAME: \"value\"");

        public abstract void Check(JsonNode? node, string path, string file, List<string> problems);

        protected static void Wrong(string path, string file, string expected, List<string> problems) =>
            problems.Add($"{file}: '{path}' must be {expected}");
    }

    private sealed class ScalarShape(string description, params JsonValueKind[] kinds) : Shape
    {
        public override void Check(JsonNode? node, string path, string file, List<string> problems)
        {
            JsonValueKind kind = node?.GetValueKind() ?? JsonValueKind.Null;
            if (!kinds.Contains(kind))
            {
                Wrong(path, file, description, problems);
            }
        }
    }

    private sealed class AnyObjectShape : Shape
    {
        public override void Check(JsonNode? node, string path, string file, List<string> problems)
        {
            if (node is not JsonObject)
            {
                Wrong(path, file, "an object", problems);
            }
        }
    }

    private sealed class ArrayShape(Shape item) : Shape
    {
        public override void Check(JsonNode? node, string path, string file, List<string> problems)
        {
            if (node is not JsonArray array)
            {
                Wrong(path, file, "an array", problems);
                return;
            }

            for (int i = 0; i < array.Count; i++)
            {
                item.Check(array[i], $"{path}[{i}]", file, problems);
            }
        }
    }

    private sealed class MapShape(Shape value, string description) : Shape
    {
        public override void Check(JsonNode? node, string path, string file, List<string> problems)
        {
            if (node is not JsonObject map)
            {
                Wrong(path, file, description, problems);
                return;
            }

            foreach (KeyValuePair<string, JsonNode?> pair in map)
            {
                value.Check(pair.Value, $"{path}.{pair.Key}", file, problems);
            }
        }
    }

    private sealed class ObjectShape(Dictionary<string, Shape> members) : Shape
    {
        public override void Check(JsonNode? node, string path, string file, List<string> problems)
        {
            if (node is not JsonObject map)
            {
                Wrong(path, file, "an object", problems);
                return;
            }

            foreach (KeyValuePair<string, JsonNode?> pair in map)
            {
                string child = path.Length == 0 ? pair.Key : $"{path}.{pair.Key}";
                if (members.TryGetValue(pair.Key, out Shape? shape))
                {
                    shape.Check(pair.Value, child, file, problems);
                    continue;
                }

                string? near = members.Keys.FirstOrDefault(known => Distance(known, pair.Key) <= 2);
                problems.Add($"{file}: unknown key '{child}'" + (near is null
                    ? $" (known keys here: {string.Join(", ", members.Keys)})"
                    : $" (did you mean '{(path.Length == 0 ? near : path + "." + near)}'?)"));
            }
        }

        private static int Distance(string a, string b)
        {
            a = a.ToLowerInvariant();
            b = b.ToLowerInvariant();
            int[] previous = [.. Enumerable.Range(0, b.Length + 1)];
            for (int i = 1; i <= a.Length; i++)
            {
                int[] current = new int[b.Length + 1];
                current[0] = i;
                for (int j = 1; j <= b.Length; j++)
                {
                    current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
                }

                previous = current;
            }

            return previous[b.Length];
        }
    }
}
