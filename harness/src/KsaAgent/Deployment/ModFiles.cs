using System.Text;

namespace KsaAgent.Deployment;

/// <summary>One mod in the game's manifest.toml.</summary>
internal sealed record ManifestEntry(string Id, bool Enabled);

/// <summary>What the harness needs from a mod's mod.toml.</summary>
/// <param name="Name">The top-level <c>name</c>, which StarMap expects to equal the folder name.</param>
/// <param name="EntryAssembly">The assembly StarMap loads, without ".dll".</param>
/// <param name="Declared">The file has a <c>[StarMap]</c> table, so the mod is meant to carry code.</param>
internal sealed record ModInfo(string? Name, string EntryAssembly, bool Declared);

/// <summary>
/// manifest.toml (which mods load, in order) and mod.toml (what a mod is). The manifest is always written whole: a
/// mod folder that it does not list makes the game stop at a blocking "MOD FOUND" window.
/// </summary>
internal static class ModFiles
{
    /// <summary>The manifest text: the game's own Core first, then <paramref name="mods"/> in load order.</summary>
    public static string WriteManifest(IEnumerable<ManifestEntry> mods)
    {
        var builder = new StringBuilder();
        foreach (ManifestEntry entry in new[] { new ManifestEntry("Core", true) }.Concat(mods))
        {
            if (builder.Length > 0)
            {
                builder.Append('\n');
            }

            builder.Append("[[mods]]\n");
            builder.Append("id = ").Append(TomlScanner.Quote(entry.Id)).Append('\n');
            builder.Append("enabled = ").Append(entry.Enabled ? "true" : "false").Append('\n');
        }

        return builder.ToString();
    }

    public static List<ManifestEntry> ReadManifest(string text)
    {
        var mods = new List<(string? Id, bool Enabled)>();
        foreach (TomlEntry entry in TomlScanner.Scan(text))
        {
            if (entry.Kind == TomlEntryKind.ArrayTable && entry.Table == "mods")
            {
                // A mod is enabled unless the file says otherwise, as in the game's own reader.
                mods.Add((null, true));
                continue;
            }

            if (entry.Kind != TomlEntryKind.KeyValue || !entry.InArrayTable || entry.Table != "mods" || mods.Count == 0)
            {
                continue;
            }

            TomlScanner.TryParseScalar(entry.Raw(text), out object? value);
            mods[^1] = entry.Key switch
            {
                "id" when value is string id => (id, mods[^1].Enabled),
                "enabled" when value is bool enabled => (mods[^1].Id, enabled),
                _ => mods[^1],
            };
        }

        return [.. mods.Where(m => !string.IsNullOrEmpty(m.Id)).Select(m => new ManifestEntry(m.Id!, m.Enabled))];
    }

    /// <summary>
    /// Reads mod.toml. StarMap loads <c>[StarMap] EntryAssembly</c>, and the mod's id when that is not given; a
    /// mod without the table and without that assembly is an asset-only mod.
    /// </summary>
    public static ModInfo ReadModToml(string text, string modId)
    {
        string? name = null;
        string? entryAssembly = null;
        bool declared = false;
        foreach (TomlEntry entry in TomlScanner.Scan(text))
        {
            if (entry.Kind == TomlEntryKind.Table && entry.Table == "StarMap")
            {
                declared = true;
                continue;
            }

            if (entry.Kind != TomlEntryKind.KeyValue || entry.InArrayTable)
            {
                continue;
            }

            TomlScanner.TryParseScalar(entry.Raw(text), out object? value);
            if (entry.Table.Length == 0 && entry.Key == "name" && value is string modName)
            {
                name = modName;
            }
            else if (entry.Table == "StarMap" && entry.Key == "EntryAssembly" && value is string assembly && assembly.Trim().Length > 0)
            {
                declared = true;
                entryAssembly = assembly.Trim();
            }
        }

        return new ModInfo(name, entryAssembly ?? modId, declared);
    }
}
