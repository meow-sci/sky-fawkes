using System.Text;
using System.Text.Json.Nodes;
using KsaAgent.Configuration;

namespace KsaAgent.Deployment;

/// <summary>What settings.toml must contain: keys to write, and keys to delete so the game restores its own default.</summary>
/// <param name="Managed">Keys with the values they must have, in the order they are written.</param>
/// <param name="Removed">Keys some profile sets that the selected layers do not; their lines are deleted.</param>
internal sealed record SettingsPlan(IReadOnlyList<SettingSpec> Managed, IReadOnlyList<SettingSpec> Removed);

/// <summary>The result of applying a <see cref="SettingsPlan"/>.</summary>
/// <param name="Changed">Keys written because they were missing or had another value.</param>
/// <param name="Removed">Keys whose lines were deleted.</param>
internal sealed record SettingsEdit(string Text, bool Created, IReadOnlyList<string> Changed, IReadOnlyList<string> Removed);

/// <summary>A managed key whose current value differs from the wanted one; <see cref="Actual"/> is null when it is missing.</summary>
internal sealed record SettingDifference(string Name, string Expected, string? Actual);

/// <summary>
/// Seeds and maintains the instance's settings.toml so the game starts unattended. The game rewrites the whole file
/// with every setting on each start, so this class never rewrites it: it changes the values of its own keys in
/// place, adds the keys that are missing and deletes the keys a profile no longer wants, and keeps every other line
/// byte for byte (line endings, comments and key order included).
/// </summary>
internal static class SettingsToml
{
    /// <summary>
    /// Values that make the game start straight into a flight scene with no blocking window: windowed at a known
    /// size and place, no system picker, no welcome popup, no changelog, no update check, silent.
    /// </summary>
    /// <param name="lastVersion">The running game's version; a different lastVersion opens the changelog window. Null leaves it alone.</param>
    public static IReadOnlyList<SettingSpec> UnattendedDefaults(string? lastVersion)
    {
        List<SettingSpec> defaults =
        [
            new("display", "mode", JsonValue.Create("Windowed")),
            new("display", "width", JsonValue.Create(1280)),
            new("display", "height", JsonValue.Create(720)),
            new("display", "posX", JsonValue.Create(60)),
            new("display", "posY", JsonValue.Create(60)),
            new("display", "vsync", JsonValue.Create(true)),
            new("system", "selectSystemOnStart", JsonValue.Create(false)),
            new("system", "lastSystemId", JsonValue.Create("Sol")),
            new("system", "displayChangelogOnChange", JsonValue.Create(false)),
            new("system", "checkForUpdates", JsonValue.Create(false)),
        ];
        if (!string.IsNullOrEmpty(lastVersion))
        {
            defaults.Add(new SettingSpec("system", "lastVersion", JsonValue.Create(lastVersion)));
        }

        defaults.Add(new SettingSpec("interface", "welcomePopup", JsonValue.Create(false)));
        defaults.Add(new SettingSpec("audio", "masterVolume", JsonValue.Create(0)));
        return defaults;
    }

    /// <summary>
    /// Layers the built-in defaults, the top-level settings and the selected profile's settings (later wins; null
    /// stops managing a key). Every key that any profile sets but that is not managed after layering is removed, so
    /// switching from one profile to another undoes what the first one changed.
    /// </summary>
    public static SettingsPlan Plan(AgentConfig config, ProfileSpec? profile, string? lastVersion)
    {
        var order = new List<string>();
        var values = new Dictionary<string, SettingSpec>(StringComparer.Ordinal);
        void Layer(IEnumerable<SettingSpec> layer)
        {
            foreach (SettingSpec setting in layer)
            {
                if (setting.Value is null)
                {
                    values.Remove(setting.Name);
                    continue;
                }

                if (!order.Contains(setting.Name))
                {
                    order.Add(setting.Name);
                }

                values[setting.Name] = setting;
            }
        }

        Layer(UnattendedDefaults(lastVersion));
        Layer(config.Settings);
        if (profile is not null)
        {
            Layer(profile.Settings);
        }

        List<SettingSpec> managed = [.. order.Where(values.ContainsKey).Select(name => values[name])];
        var removed = new List<SettingSpec>();
        foreach (SettingSpec setting in config.Profiles.SelectMany(p => p.Settings))
        {
            if (setting.Value is not null && !values.ContainsKey(setting.Name) && removed.All(r => r.Name != setting.Name))
            {
                removed.Add(setting with { Value = null });
            }
        }

        return new SettingsPlan(managed, removed);
    }

    /// <summary>Applies <paramref name="plan"/> to the current file text, or creates the file when <paramref name="existing"/> is null.</summary>
    public static SettingsEdit Apply(string? existing, SettingsPlan plan)
    {
        if (existing is null)
        {
            return new SettingsEdit(AppendSections(string.Empty, plan.Managed, "\n"), true, [.. plan.Managed.Select(s => s.Name)], []);
        }

        string newline = TomlScanner.DetectNewline(existing);
        List<TomlEntry> entries = TomlScanner.Scan(existing);
        bool Matches(TomlEntry entry, SettingSpec setting) =>
            entry.Kind == TomlEntryKind.KeyValue && !entry.InArrayTable && entry.Table == setting.Section && entry.Key == setting.Key;

        var replacements = new List<(int Start, int End, string Text)>();
        var insertions = new SortedDictionary<int, StringBuilder>();
        var changed = new List<string>();
        var removed = new List<string>();
        var deleted = new HashSet<TomlEntry>();

        foreach (SettingSpec setting in plan.Removed)
        {
            foreach (TomlEntry entry in entries.Where(e => Matches(e, setting)))
            {
                deleted.Add(entry);
                replacements.Add((entry.LineStart, entry.LineEnd, string.Empty));
                if (!removed.Contains(setting.Name))
                {
                    removed.Add(setting.Name);
                }
            }
        }

        var missing = new List<SettingSpec>();
        foreach (SettingSpec setting in plan.Managed)
        {
            string literal = TomlScanner.Format(setting.Value!);
            List<TomlEntry> found = [.. entries.Where(e => Matches(e, setting))];
            foreach (TomlEntry entry in found.Where(e => !TomlScanner.SameValue(e.Raw(existing), setting.Value!)))
            {
                replacements.Add((entry.ValueStart, entry.ValueEnd, literal));
                if (!changed.Contains(setting.Name))
                {
                    changed.Add(setting.Name);
                }
            }

            if (found.Count > 0)
            {
                continue;
            }

            changed.Add(setting.Name);
            // After the section's last remaining key keeps related keys together; after its header when it has none.
            TomlEntry? anchor = entries.LastOrDefault(e => e.Kind == TomlEntryKind.KeyValue && !e.InArrayTable && e.Table == setting.Section && !deleted.Contains(e))
                ?? entries.LastOrDefault(e => e.Kind == TomlEntryKind.Table && e.Table == setting.Section);
            if (anchor is null)
            {
                missing.Add(setting);
                continue;
            }

            string indent = string.Empty;
            string prefix = string.Empty;
            if (anchor.Kind == TomlEntryKind.KeyValue)
            {
                int first = anchor.LineStart;
                while (first < existing.Length && existing[first] is ' ' or '\t')
                {
                    first++;
                }

                indent = existing[anchor.LineStart..first];
                // A key written with a dotted prefix (display.width = 1 at the top level) is matched by the same form.
                prefix = string.Concat(anchor.KeyParts[..^1].Select(p => TomlScanner.FormatKey(p) + "."));
            }

            if (!insertions.TryGetValue(anchor.LineEnd, out StringBuilder? text))
            {
                text = new StringBuilder();
                insertions[anchor.LineEnd] = text;
                if (anchor.LineEnd == existing.Length && !existing.EndsWith('\n'))
                {
                    text.Append(newline);
                }
            }

            text.Append(indent).Append(prefix).Append(TomlScanner.FormatKey(setting.Key)).Append(" = ").Append(literal).Append(newline);
        }

        string edited = Rebuild(existing, replacements, insertions);
        return new SettingsEdit(missing.Count == 0 ? edited : AppendSections(edited, missing, newline), false, changed, removed);
    }

    /// <summary>The managed keys whose values differ from <paramref name="wanted"/>, and those that are missing.</summary>
    public static List<SettingDifference> Compare(string existing, IEnumerable<SettingSpec> wanted)
    {
        List<TomlEntry> entries = TomlScanner.Scan(existing);
        var differences = new List<SettingDifference>();
        foreach (SettingSpec setting in wanted.Where(s => s.Value is not null))
        {
            TomlEntry? entry = entries.FirstOrDefault(e =>
                e.Kind == TomlEntryKind.KeyValue && !e.InArrayTable && e.Table == setting.Section && e.Key == setting.Key);
            if (entry is null || !TomlScanner.SameValue(entry.Raw(existing), setting.Value!))
            {
                differences.Add(new SettingDifference(setting.Name, TomlScanner.Format(setting.Value!), entry?.Raw(existing)));
            }
        }

        return differences;
    }

    /// <summary>The names of <paramref name="keys"/> that are present in the file.</summary>
    public static List<string> Present(string existing, IEnumerable<SettingSpec> keys)
    {
        List<TomlEntry> entries = TomlScanner.Scan(existing);
        return [.. keys
            .Where(k => entries.Any(e => e.Kind == TomlEntryKind.KeyValue && !e.InArrayTable && e.Table == k.Section && e.Key == k.Key))
            .Select(k => k.Name)];
    }

    private static string Rebuild(string text, List<(int Start, int End, string Text)> replacements, SortedDictionary<int, StringBuilder> insertions)
    {
        replacements.Sort((a, b) => a.Start.CompareTo(b.Start));
        var points = new SortedSet<int>([.. replacements.Select(r => r.Start), .. insertions.Keys]);
        var builder = new StringBuilder(text.Length + 256);
        int cursor = 0;
        foreach (int point in points)
        {
            if (point < cursor)
            {
                continue;
            }

            builder.Append(text, cursor, point - cursor);
            cursor = point;
            if (insertions.TryGetValue(point, out StringBuilder? inserted))
            {
                builder.Append(inserted);
            }

            foreach ((int start, int end, string replacement) in replacements.Where(r => r.Start == point))
            {
                builder.Append(replacement);
                cursor = Math.Max(cursor, end);
            }
        }

        builder.Append(text, cursor, text.Length - cursor);
        return builder.ToString();
    }

    private static string AppendSections(string text, IReadOnlyList<SettingSpec> settings, string newline)
    {
        var builder = new StringBuilder(text);
        foreach (IGrouping<string, SettingSpec> section in settings.GroupBy(s => s.Section))
        {
            if (builder.Length > 0 && builder[^1] != '\n')
            {
                builder.Append(newline);
            }

            // One blank line between sections, as the game writes them.
            if (builder.Length > 0 && !builder.ToString().EndsWith(newline + newline, StringComparison.Ordinal))
            {
                builder.Append(newline);
            }

            builder.Append('[').Append(string.Join('.', section.Key.Split('.').Select(TomlScanner.FormatKey))).Append(']').Append(newline);
            foreach (SettingSpec setting in section)
            {
                builder.Append(TomlScanner.FormatKey(setting.Key)).Append(" = ").Append(TomlScanner.Format(setting.Value!)).Append(newline);
            }
        }

        return builder.ToString();
    }
}
