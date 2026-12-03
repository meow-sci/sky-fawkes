using System.Diagnostics;
using System.Numerics;
using System.Text.Json;
using FallingStar.Geometry;
using FallingStar.TestSupport;

namespace FallingStar.PreviewData;

/// <summary>
/// Runs the mod's mesh preparation (build + exposure bake) on the look-dev shapes and writes the result as JSON
/// for the WebGL preview harness:
/// { "meshes": { name: { positions, normals, expPos, expNeg, indices, boundsMin, boundsMax, triangleCount, vertexCount } } }.
/// Positions stay in the input frame (the harness recentres); expPos/expNeg are the packed GPU bytes / 255.
/// Aero meshes in the game's export format (<see cref="AeroObjFile"/>) found in artifacts/aero/ and in every
/// directory given with --aero are prepared too, under their file names: tools/aero_host.py writes them from the
/// game's mesher, and the game's dumpaero command writes them for real vehicles.
/// Usage: dotnet run --project tools/PreviewData/PreviewData.csproj -c Release [output.json] [--aero directory]...
/// (default: artifacts/preview/meshes.json under the repository root).
/// </summary>
internal static class Program
{
    private const int BakeResolution = 96;
    private const int Decimals = 5;

    private static int Main(string[] args)
    {
        string root = FindRepositoryRoot();
        string? positional = null;
        var aeroDirectories = new List<string> { Path.Combine(root, "artifacts", "aero") };
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--aero" && i + 1 < args.Length)
            {
                aeroDirectories.Add(Path.GetFullPath(args[++i]));
            }
            else
            {
                positional ??= args[i];
            }
        }

        string output = positional is not null
            ? Path.GetFullPath(positional)
            : Path.Combine(root, "artifacts", "preview", "meshes.json");

        List<PreparedMesh> meshes = PrepareMeshes(aeroDirectories);

        // Top-level sections of the document, written in order. Add further sections (e.g. "scenarios") here.
        var sections = new List<(string Name, Action<Utf8JsonWriter> Write)>
        {
            ("meshes", writer => WriteMeshes(writer, meshes)),
        };

        Directory.CreateDirectory(Path.GetDirectoryName(output) ?? ".");
        using (FileStream stream = File.Create(output))
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = false }))
        {
            writer.WriteStartObject();
            foreach ((string name, Action<Utf8JsonWriter> write) in sections)
            {
                writer.WritePropertyName(name);
                write(writer);
            }

            writer.WriteEndObject();
        }

        string? problem = Verify(output, meshes);
        Console.WriteLine($"Wrote {output} ({new FileInfo(output).Length / 1024.0:F1} KiB).");
        if (problem is not null)
        {
            Console.Error.WriteLine($"Verification failed: {problem}");
            return 1;
        }

        Console.WriteLine("Verified: array lengths consistent, indices in range.");
        return 0;
    }

    private sealed record PreparedMesh(string Name, PlasmaMeshData Mesh, PlasmaVertex[] Vertices);

    private static List<PreparedMesh> PrepareMeshes(List<string> aeroDirectories)
    {
        var shapes = new List<(string Name, Vector3[] Positions, int[] Solid, int[] Sheet)>();
        foreach ((string name, Func<(Vector3[] Positions, int[] Indices)> create) in new (string, Func<(Vector3[], int[])>)[]
                 {
                     ("sphere", TestShapes.PreviewSphere),
                     ("capsule", TestShapes.Capsule),
                     ("stage", TestShapes.Stage),
                     ("glider", TestShapes.Glider),
                 })
        {
            (Vector3[] positions, int[] indices) = create();
            shapes.Add((name, positions, indices, []));
        }

        var finned = TestShapes.FinnedStage();
        shapes.Add(("finned", finned.Positions, finned.SolidIndices, finned.SheetIndices));

        foreach (string directory in aeroDirectories)
        {
            foreach (string file in AeroObjFile.Find(directory))
            {
                AeroObjFile.Mesh aero = AeroObjFile.Read(file);
                shapes.Add((AeroObjFile.Slug(aero.Name), Array.ConvertAll(aero.Positions, AeroObjFile.ToPreviewFrame), aero.SolidIndices, aero.SheetIndices));
            }
        }

        // Warm up the JIT so the printed timings reflect steady-state cost.
        FlowExposureBaker.Bake(PlasmaMeshBuilder.Build(shapes[0].Positions, shapes[0].Solid, shapes[0].Sheet, Options(shapes[0].Positions)));

        var prepared = new List<PreparedMesh>();
        foreach ((string name, Vector3[] positions, int[] solid, int[] sheet) in shapes)
        {
            PlasmaMeshOptions options = Options(positions);
            long start = Stopwatch.GetTimestamp();
            PlasmaMeshData mesh = PlasmaMeshBuilder.Build(positions, solid, sheet, options);
            double buildMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            start = Stopwatch.GetTimestamp();
            FlowExposure exposure = FlowExposureBaker.Bake(mesh, BakeResolution);
            double bakeMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            Console.WriteLine(
                $"{name,-8} max edge {options.MaxEdgeLength,5:F2} m  {mesh.VertexCount,6} vertices  {mesh.TriangleCount,6} triangles  " +
                $"build {buildMs,6:F2} ms  bake {bakeMs,6:F2} ms");
            prepared.Add(new PreparedMesh(name, mesh, PlasmaVertexPacker.Pack(mesh, exposure)));
        }

        return prepared;
    }

    /// <summary>The refinement the mod uses in flight for a shape of these bounds.</summary>
    private static PlasmaMeshOptions Options(Vector3[] positions)
    {
        Vector3 min = new(float.MaxValue), max = new(float.MinValue);
        foreach (Vector3 p in positions)
        {
            min = Vector3.Min(min, p);
            max = Vector3.Max(max, p);
        }

        return PlasmaMeshOptions.ForBounds(min, max);
    }

    private static void WriteMeshes(Utf8JsonWriter writer, List<PreparedMesh> meshes)
    {
        writer.WriteStartObject();
        foreach (PreparedMesh prepared in meshes)
        {
            PlasmaMeshData mesh = prepared.Mesh;
            PlasmaVertex[] vertices = prepared.Vertices;
            writer.WriteStartObject(prepared.Name);

            writer.WriteStartArray("positions");
            foreach (Vector3 p in mesh.Positions)
            {
                WriteVector(writer, p);
            }

            writer.WriteEndArray();

            writer.WriteStartArray("normals");
            foreach (Vector3 n in mesh.Normals)
            {
                WriteVector(writer, n);
            }

            writer.WriteEndArray();

            writer.WriteStartArray("expPos");
            foreach (PlasmaVertex v in vertices)
            {
                WriteUnorm(writer, v.OpenPosX);
                WriteUnorm(writer, v.OpenPosY);
                WriteUnorm(writer, v.OpenPosZ);
                WriteUnorm(writer, v.Sharpness);
            }

            writer.WriteEndArray();

            writer.WriteStartArray("expNeg");
            foreach (PlasmaVertex v in vertices)
            {
                WriteUnorm(writer, v.OpenNegX);
                WriteUnorm(writer, v.OpenNegY);
                WriteUnorm(writer, v.OpenNegZ);
                WriteUnorm(writer, v.Reserved);
            }

            writer.WriteEndArray();

            writer.WriteStartArray("indices");
            foreach (int index in mesh.Indices)
            {
                writer.WriteNumberValue(index);
            }

            writer.WriteEndArray();

            writer.WriteStartArray("boundsMin");
            WriteVector(writer, mesh.BoundsMin);
            writer.WriteEndArray();
            writer.WriteStartArray("boundsMax");
            WriteVector(writer, mesh.BoundsMax);
            writer.WriteEndArray();

            writer.WriteNumber("triangleCount", mesh.TriangleCount);
            writer.WriteNumber("vertexCount", mesh.VertexCount);
            writer.WriteEndObject();
        }

        writer.WriteEndObject();
    }

    private static void WriteVector(Utf8JsonWriter writer, Vector3 v)
    {
        WriteFloat(writer, v.X);
        WriteFloat(writer, v.Y);
        WriteFloat(writer, v.Z);
    }

    private static void WriteUnorm(Utf8JsonWriter writer, byte value) => WriteFloat(writer, value / 255f);

    private static void WriteFloat(Utf8JsonWriter writer, float value)
    {
        double rounded = Math.Round((double)value, Decimals);
        writer.WriteNumberValue(rounded == 0.0 ? 0.0 : rounded);
    }

    /// <summary>Reads the file back and checks every array length against the prepared meshes.</summary>
    private static string? Verify(string path, List<PreparedMesh> meshes)
    {
        using FileStream stream = File.OpenRead(path);
        using JsonDocument document = JsonDocument.Parse(stream);
        JsonElement all = document.RootElement.GetProperty("meshes");
        foreach (PreparedMesh prepared in meshes)
        {
            JsonElement m = all.GetProperty(prepared.Name);
            int vertexCount = m.GetProperty("vertexCount").GetInt32();
            int triangleCount = m.GetProperty("triangleCount").GetInt32();
            if (vertexCount != prepared.Mesh.VertexCount || triangleCount != prepared.Mesh.TriangleCount)
            {
                return $"{prepared.Name}: counts differ from the built mesh";
            }

            (string Name, int Expected)[] arrays =
            [
                ("positions", 3 * vertexCount), ("normals", 3 * vertexCount), ("expPos", 4 * vertexCount),
                ("expNeg", 4 * vertexCount), ("indices", 3 * triangleCount), ("boundsMin", 3), ("boundsMax", 3),
            ];
            foreach ((string name, int expected) in arrays)
            {
                int length = m.GetProperty(name).GetArrayLength();
                if (length != expected)
                {
                    return $"{prepared.Name}.{name} has {length} values, expected {expected}";
                }
            }

            foreach (JsonElement index in m.GetProperty("indices").EnumerateArray())
            {
                int i = index.GetInt32();
                if (i < 0 || i >= vertexCount)
                {
                    return $"{prepared.Name}: index {i} out of range";
                }
            }
        }

        return null;
    }

    private static string FindRepositoryRoot()
    {
        foreach (string start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            for (DirectoryInfo? dir = new(start); dir is not null; dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "FallingStar.slnx")))
                {
                    return dir.FullName;
                }
            }
        }

        return Directory.GetCurrentDirectory();
    }
}
