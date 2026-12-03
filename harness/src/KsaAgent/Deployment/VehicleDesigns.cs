using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace KsaAgent.Deployment;

/// <summary>A vehicle design to install: a folder holding vehicle.xml, or a bare .xml file.</summary>
/// <param name="Id">The design's name: its folder name in the instance and the name the game lists it under.</param>
/// <param name="Source">The source folder, or the source .xml file when <see cref="IsFolder"/> is false.</param>
internal sealed record VehicleDesign(string Id, string Source, bool IsFolder)
{
    /// <summary>The file whose last write time dates the design.</summary>
    public string VehicleXml => IsFolder ? Path.Combine(Source, VehicleDesigns.VehicleFile) : Source;
}

/// <summary>
/// Installs vehicle designs into <c>&lt;instance&gt;/Vehicles</c>, where the game lists saved designs. Each design
/// becomes one folder with <c>vehicle.xml</c> and <c>meta.toml</c>. Installing is additive: designs the player saved
/// from inside the game are never touched; only the folders of the designs being installed are replaced.
/// </summary>
internal static partial class VehicleDesigns
{
    public const string VehicleFile = "vehicle.xml";
    public const string MetaFile = "meta.toml";

    /// <summary>
    /// The designs in <paramref name="folder"/>: every subfolder that holds vehicle.xml, and every .xml file directly
    /// inside it. Problems (names the game cannot use) are added to <paramref name="problems"/>.
    /// </summary>
    public static List<VehicleDesign> Find(string folder, List<string> problems)
    {
        var designs = new List<VehicleDesign>();
        foreach (string sub in Directory.GetDirectories(folder).Order(StringComparer.Ordinal))
        {
            if (File.Exists(Path.Combine(sub, VehicleFile)))
            {
                designs.Add(new VehicleDesign(Path.GetFileName(sub), sub, true));
            }
        }

        foreach (string file in Directory.GetFiles(folder).Order(StringComparer.Ordinal))
        {
            // Filtered here rather than with a "*.xml" pattern, which on Windows also matches longer extensions.
            if (string.Equals(Path.GetExtension(file), ".xml", StringComparison.OrdinalIgnoreCase))
            {
                designs.Add(new VehicleDesign(Path.GetFileNameWithoutExtension(file), file, false));
            }
        }

        foreach (VehicleDesign design in designs)
        {
            if (!IsDesignName(design.Id))
            {
                problems.Add($"{design.Source}: the design name \"{design.Id}\" may only contain letters, digits, spaces, '-', '_' and '.'");
            }
        }

        return designs;
    }

    public static bool IsDesignName(string id) =>
        NamePattern().IsMatch(id) && id.Trim() == id && id != "." && id != ".." && !id.EndsWith('.');

    /// <summary>
    /// The meta.toml the game expects beside vehicle.xml: five lines, read with Tomlet. <c>name</c> is the name the
    /// game lists the design under; both dates are the design file's last write time in UTC, written as local
    /// date-times with seven fractional digits, as the game writes them.
    /// </summary>
    public static string MetaToml(string id, DateTime lastWriteUtc, string gameVersion)
    {
        string stamp = lastWriteUtc.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffffff", CultureInfo.InvariantCulture);
        var text = new StringBuilder();
        text.Append("name = ").Append(TomlScanner.Quote(id)).Append('\n');
        text.Append("created = ").Append(stamp).Append('\n');
        text.Append("updated = ").Append(stamp).Append('\n');
        text.Append("version = ").Append(TomlScanner.Quote(gameVersion)).Append('\n');
        text.Append("systems = [ \"Sol\", ]\n");
        return text.ToString();
    }

    /// <summary>
    /// The name the game lists the design under, which is what <c>vehicle.spawn</c> takes. The game reads it from
    /// <c>name</c> in meta.toml and ignores the folder's name, so a folder that was renamed after the game saved it
    /// keeps its old name in the game. A design without its own meta.toml gets one whose name is the design's id.
    /// </summary>
    public static string GameName(VehicleDesign design)
    {
        if (NeedsMeta(design))
        {
            return design.Id;
        }

        try
        {
            string text = File.ReadAllText(Path.Combine(design.Source, MetaFile));
            TomlEntry? name = TomlScanner.Scan(text).FirstOrDefault(e => e.Kind == TomlEntryKind.KeyValue && e.Table.Length == 0 && e.KeyParts is ["name"]);
            return name is not null && TomlScanner.TryParseScalar(name.Raw(text), out object? value) && value is string { Length: > 0 } written ? written : design.Id;
        }
        catch (IOException)
        {
            return design.Id;
        }
    }

    /// <summary>True when installing the design needs a generated meta.toml (and so the game version).</summary>
    public static bool NeedsMeta(VehicleDesign design) => !design.IsFolder || !File.Exists(Path.Combine(design.Source, MetaFile));

    /// <summary>Replaces <c>&lt;vehiclesDir&gt;/&lt;id&gt;</c> with the design.</summary>
    /// <param name="gameVersion">Written into a generated meta.toml; required when <see cref="NeedsMeta"/> is true.</param>
    public static JsonObject Install(VehicleDesign design, string vehiclesDir, string? gameVersion)
    {
        string target = Path.Combine(vehiclesDir, design.Id);
        bool needsMeta = NeedsMeta(design);
        SyncResult files;
        if (design.IsFolder)
        {
            files = FolderSync.Mirror(design.Source, target, needsMeta ? new HashSet<string>(StringComparer.Ordinal) { MetaFile } : null);
        }
        else
        {
            files = InstallBareXml(design.Source, target);
        }

        bool metaChanged = false;
        if (needsMeta)
        {
            string meta = MetaToml(design.Id, File.GetLastWriteTimeUtc(design.VehicleXml), gameVersion!);
            string metaPath = Path.Combine(target, MetaFile);
            if (!File.Exists(metaPath) || File.ReadAllText(metaPath) != meta)
            {
                File.WriteAllText(metaPath, meta, new UTF8Encoding(false));
                metaChanged = true;
            }
        }

        return new JsonObject
        {
            ["id"] = design.Id,
            ["name"] = GameName(design),
            ["from"] = design.Source,
            ["metaWritten"] = needsMeta,
            ["changed"] = files.Changed || metaChanged,
        };
    }

    /// <summary>The folder for a bare .xml: exactly vehicle.xml (a copy of it) and the generated meta.toml.</summary>
    private static SyncResult InstallBareXml(string xml, string target)
    {
        var removed = new List<string>();
        if (Directory.Exists(target))
        {
            foreach (string entry in Directory.GetFileSystemEntries(target))
            {
                string name = Path.GetFileName(entry);
                if (name is VehicleFile or MetaFile || FolderSync.IsIgnored(name))
                {
                    continue;
                }

                if (Directory.Exists(entry))
                {
                    FolderSync.DeleteFolder(entry);
                }
                else
                {
                    File.SetAttributes(entry, FileAttributes.Normal);
                    File.Delete(entry);
                }

                removed.Add(name);
            }
        }

        Directory.CreateDirectory(target);
        string destination = Path.Combine(target, VehicleFile);
        bool existed = File.Exists(destination);
        if (existed && FolderSync.SameContent(xml, destination))
        {
            return new SyncResult([], [], removed, 1);
        }

        File.Copy(xml, destination, overwrite: true);
        return existed ? new SyncResult([], [VehicleFile], removed, 0) : new SyncResult([VehicleFile], [], removed, 0);
    }

    [GeneratedRegex(@"^[A-Za-z0-9 ._\-]+$")]
    private static partial Regex NamePattern();
}
