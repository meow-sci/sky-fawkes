using System.Globalization;
using System.Numerics;

namespace FallingStar.TestSupport;

/// <summary>
/// Reads an aero mesh in the format the game exports: the terminal command <c>dumpaero</c> writes the edited or
/// controlled vehicle's aero mesh to <c>&lt;Documents&gt;/exports/aero/&lt;name&gt;.obj</c>, and
/// <c>tools/aero_host.py</c> writes the same format from the game's mesher without running the game.
/// The file holds <c>v x y z</c> lines (vehicle assembly frame, metres) followed by 1-based faces of three or four
/// corners in the groups <c>structural</c> and <c>contoured</c> (solid panels) and <c>sheets</c> (zero-thickness
/// panels).
/// </summary>
public static class AeroObjFile
{
    /// <summary>An aero mesh as the mod's mesh preparation takes it.</summary>
    public sealed record Mesh(
        string Name,
        Vector3[] Positions,
        int[] SolidIndices,
        int[] SheetIndices,
        int SolidPanels,
        int SheetPanels);

    /// <summary>The <c>.obj</c> files directly inside <paramref name="directory"/>, by name; empty when it does not exist.</summary>
    public static IReadOnlyList<string> Find(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return [];
        }

        string[] files = Directory.GetFiles(directory, "*.obj");
        Array.Sort(files, StringComparer.Ordinal);
        return files;
    }

    /// <summary>
    /// Reads one export. Quads are split along their shorter diagonal with the winding kept, which is the rule of
    /// the game's own triangulation (the one the mod calls in flight).
    /// </summary>
    public static Mesh Read(string path)
    {
        var positions = new List<Vector3>();
        var solid = new List<int>();
        var sheet = new List<int>();
        int solidPanels = 0, sheetPanels = 0;
        bool inSheets = false;
        Span<int> corners = stackalloc int[4];
        int lineNumber = 0;

        foreach (string raw in File.ReadLines(path))
        {
            lineNumber++;
            ReadOnlySpan<char> line = raw.AsSpan().Trim();
            if (line.Length < 2 || line[0] == '#')
            {
                continue;
            }

            if (line.StartsWith("v "))
            {
                positions.Add(ParseVertex(line[2..], path, lineNumber));
            }
            else if (line.StartsWith("g "))
            {
                inSheets = line[2..].Trim().Equals("sheets", StringComparison.OrdinalIgnoreCase);
            }
            else if (line.StartsWith("f "))
            {
                int count = ParseFace(line[2..], corners, positions.Count, path, lineNumber);
                List<int> target = inSheets ? sheet : solid;
                AddPanel(target, positions, corners[..count]);
                if (inSheets)
                {
                    sheetPanels++;
                }
                else
                {
                    solidPanels++;
                }
            }
        }

        return new Mesh(Path.GetFileNameWithoutExtension(path), positions.ToArray(), solid.ToArray(), sheet.ToArray(), solidPanels, sheetPanels);
    }

    /// <summary>
    /// Vehicle assembly frame (nose +X, belly +Z, as the mod assumes for stock vehicles) to the frame of the preview
    /// shapes (nose -Z, up +Y): a proper rotation, so windings and the per-axis exposure bake carry over exactly.
    /// </summary>
    public static Vector3 ToPreviewFrame(Vector3 v) => new(v.Y, -v.Z, -v.X);

    /// <summary>A name usable as a preview mesh and scenario key: lower case, runs of other characters become '-'.</summary>
    public static string Slug(string name)
    {
        var builder = new System.Text.StringBuilder(name.Length);
        foreach (char c in name)
        {
            if (char.IsAsciiLetterOrDigit(c))
            {
                builder.Append(char.ToLowerInvariant(c));
            }
            else if (builder.Length > 0 && builder[^1] != '-')
            {
                builder.Append('-');
            }
        }

        string slug = builder.ToString().Trim('-');
        return slug.Length > 0 ? slug : "mesh";
    }

    private static void AddPanel(List<int> indices, List<Vector3> positions, ReadOnlySpan<int> corners)
    {
        int a = corners[0], b = corners[1], c = corners[2];
        if (corners.Length == 3)
        {
            indices.Add(a);
            indices.Add(b);
            indices.Add(c);
            return;
        }

        int d = corners[3];
        if ((positions[c] - positions[a]).LengthSquared() <= (positions[d] - positions[b]).LengthSquared())
        {
            indices.Add(a);
            indices.Add(b);
            indices.Add(c);
            indices.Add(a);
            indices.Add(c);
            indices.Add(d);
        }
        else
        {
            indices.Add(b);
            indices.Add(c);
            indices.Add(d);
            indices.Add(b);
            indices.Add(d);
            indices.Add(a);
        }
    }

    private static Vector3 ParseVertex(ReadOnlySpan<char> text, string path, int lineNumber)
    {
        Span<float> values = stackalloc float[3];
        int found = 0;
        foreach (Range range in text.Split(' '))
        {
            ReadOnlySpan<char> token = text[range];
            if (token.IsEmpty)
            {
                continue;
            }

            if (found == 3)
            {
                break;
            }

            if (!float.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out values[found++]))
            {
                throw new InvalidDataException($"{path}({lineNumber}): '{token}' is not a number.");
            }
        }

        if (found < 3)
        {
            throw new InvalidDataException($"{path}({lineNumber}): a vertex needs three coordinates.");
        }

        return new Vector3(values[0], values[1], values[2]);
    }

    private static int ParseFace(ReadOnlySpan<char> text, Span<int> corners, int vertexCount, string path, int lineNumber)
    {
        int found = 0;
        foreach (Range range in text.Split(' '))
        {
            ReadOnlySpan<char> token = text[range];
            if (token.IsEmpty)
            {
                continue;
            }

            if (found == corners.Length)
            {
                throw new InvalidDataException($"{path}({lineNumber}): faces of more than four corners are not aero panels.");
            }

            // Tolerate "index/uv/normal" corners from other exporters: only the position index matters.
            int slash = token.IndexOf('/');
            if (slash >= 0)
            {
                token = token[..slash];
            }

            if (!int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out int index))
            {
                throw new InvalidDataException($"{path}({lineNumber}): '{token}' is not a vertex index.");
            }

            int zeroBased = index > 0 ? index - 1 : vertexCount + index;
            if (zeroBased < 0 || zeroBased >= vertexCount)
            {
                throw new InvalidDataException($"{path}({lineNumber}): vertex index {index} is out of range.");
            }

            corners[found++] = zeroBased;
        }

        if (found < 3)
        {
            throw new InvalidDataException($"{path}({lineNumber}): a face needs at least three corners.");
        }

        return found;
    }
}
