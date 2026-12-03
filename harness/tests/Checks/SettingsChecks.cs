using System.Text.Json.Nodes;
using KsaAgent.Configuration;
using KsaAgent.Deployment;

namespace KsaAgent.Checks;

/// <summary>settings.toml: created from nothing, edited in place byte for byte, and switched between profiles.</summary>
public static class SettingsChecks
{
    public static void Run(CheckRunner checks)
    {
        Editing(checks);
        Values(checks);
        Profiles(checks);
    }

    private static SettingSpec S(string section, string key, JsonNode? value) => new(section, key, value);

    private static SettingsPlan Plan(params SettingSpec[] managed) => new(managed, []);

    private static void Editing(CheckRunner checks)
    {
        checks.Group("settings.toml: editing");
        SettingsEdit created = SettingsToml.Apply(null, Plan(S("display", "mode", "Windowed"), S("display", "width", 1280), S("system", "lastSystemId", "Sol"), S("audio", "masterVolume", 0)));
        checks.Equal(created.Text, "[display]\nmode = \"Windowed\"\nwidth = 1280\n\n[system]\nlastSystemId = \"Sol\"\n\n[audio]\nmasterVolume = 0\n", "a missing file is created with just our keys, grouped by section");
        checks.Check(created.Created && created.Changed.Count == 4, "creating reports every key as changed");

        const string game = "# written by the game\n[display]\nmode = \"Fullscreen\" # the default\nwidth = 2560\nheight = 1440\nmonitor = { index = 0, name = \"Main\" }\n\n[system]\nlastSystemId = \"Sol\"\nmodes = [\n  \"a\",\n  \"b\",\n]\n\n[graphics]\nwidth = 7\n";
        SettingsEdit edited = SettingsToml.Apply(game, Plan(S("display", "mode", "Windowed"), S("display", "width", 1280), S("system", "lastSystemId", "Sol")));
        checks.Equal(edited.Text, game.Replace("\"Fullscreen\"", "\"Windowed\"").Replace("width = 2560", "width = 1280"),
            "only our values change: comments, other keys, inline tables and multi-line arrays stay byte for byte");
        checks.Check(edited.Changed.SequenceEqual(["display.mode", "display.width"]), "a key that already has the value is not reported as changed");
        checks.Check(edited.Text.Contains("[graphics]\nwidth = 7\n"), "a key of the same name in another section is not touched");
        checks.Equal(SettingsToml.Apply(edited.Text, Plan(S("display", "mode", "Windowed"), S("display", "width", 1280))).Text, edited.Text, "applying again changes nothing");

        string crlf = game.Replace("\n", "\r\n");
        SettingsEdit windows = SettingsToml.Apply(crlf, Plan(S("display", "width", 1280), S("display", "vsync", true), S("interface", "welcomePopup", false)));
        checks.Equal(windows.Text,
            crlf.Replace("width = 2560", "width = 1280").Replace("monitor = { index = 0, name = \"Main\" }\r\n", "monitor = { index = 0, name = \"Main\" }\r\nvsync = true\r\n")
            + "\r\n[interface]\r\nwelcomePopup = false\r\n",
            "a CRLF file stays CRLF: a missing key goes after its section's last key, a missing section at the end");

        const string noNewline = "[display]\nwidth = 1";
        checks.Equal(SettingsToml.Apply(noNewline, Plan(S("display", "height", 720))).Text, "[display]\nwidth = 1\nheight = 720\n", "a file without a final newline gets one before an added key");
        checks.Equal(SettingsToml.Apply("[display]\n\n[audio]\nmasterVolume = 100\n", Plan(S("display", "posX", 60))).Text,
            "[display]\nposX = 60\n\n[audio]\nmasterVolume = 100\n", "a key for an empty section goes right after its header");
        checks.Equal(SettingsToml.Apply("[display]\n  width = 1\n", Plan(S("display", "height", 2))).Text, "[display]\n  width = 1\n  height = 2\n", "an added key copies the indentation of its neighbour");
        checks.Equal(SettingsToml.Apply("display.width = 1\n", Plan(S("display", "width", 2), S("display", "height", 3))).Text, "display.width = 2\ndisplay.height = 3\n",
            "dotted keys at the top level are found and added in the same form");
        checks.Equal(SettingsToml.Apply("[[saves]]\nwidth = 9\n[display]\nwidth = 1\n", Plan(S("display", "width", 2))).Text, "[[saves]]\nwidth = 9\n[display]\nwidth = 2\n",
            "an array of tables is never mistaken for a section");
        checks.Equal(SettingsToml.Apply("[display]\nwidth = 1\nwidth = 3\n", Plan(S("display", "width", 2))).Text, "[display]\nwidth = 2\nwidth = 2\n",
            "a key that appears twice in its section is set in both places");
        checks.Equal(SettingsToml.Apply("[\"display\"]\n\"width\" = 1\n", Plan(S("display", "width", 2))).Text, "[\"display\"]\n\"width\" = 2\n", "quoted section and key names match");
        checks.Equal(SettingsToml.Apply("[display]\nwidth = 1\n[display.sub]\nwidth = 5\n", Plan(S("display", "width", 2))).Text, "[display]\nwidth = 2\n[display.sub]\nwidth = 5\n",
            "a nested table is a different section");
    }

    private static void Values(CheckRunner checks)
    {
        checks.Group("settings.toml: values");
        checks.Equal(TomlScanner.Format("Windowed"), "\"Windowed\"", "strings are quoted");
        checks.Equal(TomlScanner.Format("a \"b\" \\ c\n\t\u0001é"), "\"a \\\"b\\\" \\\\ c\\n\\t\\u0001é\"", "quotes, backslashes and control characters are escaped; other text stays");
        checks.Equal(TomlScanner.Format(true), "true", "booleans");
        checks.Equal(TomlScanner.Format(1280), "1280", "integers");
        checks.Equal(TomlScanner.Format(0.5), "0.5", "fractions");
        checks.Equal(TomlScanner.FormatKey("plain_key-1") + " " + TomlScanner.FormatKey("needs quote"), "plain_key-1 \"needs quote\"", "keys are quoted only when needed");
        checks.Check(TomlScanner.SameValue("\"Windowed\"", "Windowed") && TomlScanner.SameValue("'Windowed'", "Windowed") && !TomlScanner.SameValue("\"windowed\"", "Windowed"),
            "strings compare by content, basic or literal, case-sensitively");
        checks.Check(TomlScanner.SameValue("1_280", 1280) && TomlScanner.SameValue("0x500", 1280) && TomlScanner.SameValue("+1280", 1280), "integers compare by value in any notation");
        checks.Check(!TomlScanner.SameValue("1280.0", 1280) && TomlScanner.SameValue("0.50", 0.5) && TomlScanner.SameValue("5e-1", 0.5), "a float is not the integer the game expects; floats compare by value");
        checks.Check(TomlScanner.SameValue("true", true) && !TomlScanner.SameValue("\"true\"", true), "booleans are not strings");
        checks.Check(TomlScanner.SameValue("\"caf\\u00e9\"", "café") && TomlScanner.SameValue("\"\\\"q\\\"\"", "\"q\""), "escapes are decoded before comparing");
        string written = SettingsToml.Apply("[a]\nx = 1\n", Plan(S("a", "x", "tab\there \"q\""))).Text;
        checks.Check(TomlScanner.Scan(written).Any(e => e.Key == "x" && TomlScanner.SameValue(e.Raw(written), "tab\there \"q\"")), "a value needing escapes is written so that it reads back the same");
    }

    private static void Profiles(CheckRunner checks)
    {
        checks.Group("settings.toml: profiles");
        using var project = new TestProject();
        AgentConfig config = ConfigLoader.Load(null, project.Root, project.Read);
        SettingsPlan low = SettingsToml.Plan(config, config.FindProfile("low"), "v1.2.3.4");
        SettingsPlan high = SettingsToml.Plan(config, config.FindProfile("high"), "v1.2.3.4");
        checks.Check(low.Managed.Any(s => s.Name == "display.width" && (int?)s.Value == 960) && low.Managed.Any(s => s.Name == "audio.masterVolume" && (int?)s.Value == 5),
            "layers: built-in defaults, then top-level settings, then the profile");
        checks.Check(low.Managed.Any(s => s.Name == "system.lastVersion" && (string?)s.Value == "v1.2.3.4") && low.Managed.Any(s => s.Name == "system.selectSystemOnStart"),
            "the unattended defaults and lastVersion are always managed");
        checks.Check(high.Removed.Select(s => s.Name).SequenceEqual(["graphics.ambientOcclusion"]) && low.Removed.Count == 0,
            "a key only another profile sets is removed; one every profile sets is not");
        checks.Check(SettingsToml.Plan(config, null, null).Removed.Select(s => s.Name).SequenceEqual(["graphics.ambientOcclusion"]) && !SettingsToml.Plan(config, null, null).Managed.Any(s => s.Name == "system.lastVersion"),
            "with no profile, keys that only profiles set are removed; without a version, lastVersion is left alone");

        const string gameFile = "[display]\nmode = \"Fullscreen\"\nwidth = 2560\nheight = 1440\n\n[graphics]\nquality = \"High\"\nambientOcclusion = true\nterrainGodrays = true\n\n[audio]\nmasterVolume = 100\n";
        string afterLow = SettingsToml.Apply(gameFile, low).Text;
        checks.Check(afterLow.Contains("width = 960\n") && afterLow.Contains("ambientOcclusion = false\n") && afterLow.Contains("masterVolume = 5\n"), "low: its values are written");
        SettingsEdit toHigh = SettingsToml.Apply(afterLow, high);
        checks.Check(toHigh.Text.Contains("width = 1280\n") && !toHigh.Text.Contains("ambientOcclusion") && toHigh.Removed.SequenceEqual(["graphics.ambientOcclusion"]),
            "then high: the shared key takes high's value and the low-only key's line is deleted");
        checks.Check(toHigh.Text.Contains("[graphics]\nquality = \"High\"\nterrainGodrays = true\n\n[audio]") && toHigh.Text.StartsWith("[display]\nmode = \"Windowed\"\nwidth = 1280\nheight = 720\n", StringComparison.Ordinal),
            "every unrelated line stays as it was", toHigh.Text);
        checks.Equal(SettingsToml.Apply(toHigh.Text, high).Text, toHigh.Text, "applying high again changes nothing");
        checks.Check(SettingsToml.Present(afterLow, high.Removed).SequenceEqual(["graphics.ambientOcclusion"]) && SettingsToml.Compare(toHigh.Text, high.Managed).Count == 0,
            "the doctor's view: keys present that the profile removes, and no differences after applying");
    }
}
