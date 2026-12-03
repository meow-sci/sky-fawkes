using System.Globalization;
using System.Numerics;
using System.Text.Json;
using FallingStar.Geometry;
using FallingStar.Gpu;
using FallingStar.Physics;
using FallingStar.TestSupport;

namespace FallingStar.PreviewScenarios;

/// <summary>
/// Evaluates the real entry model (staircase shock gas, wall at its steady hot-wall temperature) and look mapping
/// for every named flight case of <see cref="AtmosphereFixtures.FlightCases"/> on the capsule shape (plus the stage
/// and glider for the Earth peak-heating case) and writes the looks as a scenario file for the WebGL harness:
/// { "options": {}, "defaults": {...}, "scenarios": [...] } with SI lengths and final linear radiance (no gains).
/// The physics uses each case's own nose radius; the shape supplies the footprint.
/// Usage: dotnet run --project tools/PreviewScenarios/PreviewScenarios.csproj -c Release [output.json] [--aero directory]...
/// (default: artifacts/preview/scenarios.physical.json under the repository root), then
/// python3 tools/preview/render.py --scenarios artifacts/preview/scenarios.physical.json --sheet --cols 4 --name physical
///
/// Aero meshes in the game's export format (<see cref="AeroObjFile"/>) found in artifacts/aero/ and in every --aero
/// directory get a second file next to the first, scenarios.aero.json: each mesh at the Earth peak-heating case,
/// flying nose first, tail first and belly first at 40 degrees, with the nose radius taken from the shape as in flight.
/// python3 tools/preview/render.py --scenarios artifacts/preview/scenarios.aero.json --sheet --cols 3 --name aero
/// </summary>
internal static class Program
{
    private const int SheathLayers = 6;
    private const int WakeTubes = 4;
    private const double Time = 3.7;

    private sealed record Shape(string Name, Vector3 Flow, Camera Camera);

    private sealed record Camera(double Azimuth, double Elevation, double Distance, double Fov, double Lead);

    private sealed record Prepared(PlasmaMeshData Mesh, FlowExposure Exposure);

    private static readonly Shape Capsule = new("capsule", new Vector3(0f, 0f, 1f), new Camera(90, 8, 34, 40, 3.5));
    private static readonly Shape Stage = new("stage", new Vector3(0f, 0f, 1f), new Camera(90, 8, 46, 40, 3.0));
    private static readonly Shape Glider = new("glider", Vector3.Normalize(new Vector3(0f, 0.64f, -0.77f)), new Camera(60, 4, 40, 40, 1.5));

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
            : Path.Combine(root, "artifacts", "preview", "scenarios.physical.json");

        var meshes = new Dictionary<string, Prepared>();
        foreach ((string name, Func<(Vector3[] Positions, int[] Indices)> create) in new (string, Func<(Vector3[], int[])>)[]
                 {
                     ("capsule", TestShapes.Capsule), ("stage", TestShapes.Stage), ("glider", TestShapes.Glider),
                 })
        {
            (Vector3[] positions, int[] indices) = create();
            PlasmaMeshData mesh = PlasmaMeshBuilder.Build(positions, indices);
            meshes[name] = new Prepared(mesh, FlowExposureBaker.Bake(mesh));
        }

        var runs = new List<(string Name, FlightCase Flight, Shape Shape)>();
        foreach (FlightCase flight in AtmosphereFixtures.FlightCases)
        {
            runs.Add((flight.Name, flight, Capsule));
            if (flight.Name == "earth-70km")
            {
                runs.Add((flight.Name + "-stage", flight, Stage));
                runs.Add((flight.Name + "-glider", flight, Glider));
            }
        }

        WriteFile(output, runs, meshes, shapeNoseRadius: false);

        // The same for exported aero meshes, in the preview frame, each from three directions.
        var aeroRuns = new List<(string Name, FlightCase Flight, Shape Shape)>();
        FlightCase peak = AtmosphereFixtures.Flight("earth-70km");
        foreach (string directory in aeroDirectories)
        {
            foreach (string path in AeroObjFile.Find(directory))
            {
                AeroObjFile.Mesh aero = AeroObjFile.Read(path);
                string slug = AeroObjFile.Slug(aero.Name);
                Vector3[] positions = Array.ConvertAll(aero.Positions, AeroObjFile.ToPreviewFrame);
                Vector3 min = new(float.MaxValue), max = new(float.MinValue);
                foreach (Vector3 p in positions)
                {
                    min = Vector3.Min(min, p);
                    max = Vector3.Max(max, p);
                }

                PlasmaMeshData mesh = PlasmaMeshBuilder.Build(positions, aero.SolidIndices, aero.SheetIndices, PlasmaMeshOptions.ForBounds(min, max));
                if (mesh.TriangleCount == 0)
                {
                    continue;
                }

                var prepared = new Prepared(mesh, FlowExposureBaker.Bake(mesh));
                meshes[slug] = prepared;
                foreach ((string view, Vector3 flow, double azimuth, double elevation) in AeroViews)
                {
                    FlowFootprint footprint = FlowFootprintCalculator.Compute(mesh, flow, prepared.Exposure);
                    var camera = new Camera(azimuth, elevation, 2.2 * mesh.BoundRadius + 26.0, 40, 0.6 * mesh.BoundRadius / Math.Max(footprint.CrossRadius, 0.1f));
                    aeroRuns.Add(($"{slug}-{view}", peak, new Shape(slug, flow, camera)));
                }
            }
        }

        if (aeroRuns.Count > 0)
        {
            Console.WriteLine();
            WriteFile(Path.Combine(Path.GetDirectoryName(output) ?? ".", "scenarios.aero.json"), aeroRuns, meshes, shapeNoseRadius: true);
        }

        return 0;
    }

    /// <summary>Views of an aero mesh in the preview frame (nose -Z, up +Y): name, downstream flow, camera azimuth and elevation.</summary>
    private static readonly (string View, Vector3 Flow, double Azimuth, double Elevation)[] AeroViews =
    [
        ("nose", new Vector3(0f, 0f, 1f), 90, 8),
        ("tail", new Vector3(0f, 0f, -1f), 90, 8),
        ("belly", new Vector3(0f, MathF.Sin(0.698f), MathF.Cos(0.698f)), 60, 6),
    ];

    private static void WriteFile(string output, List<(string Name, FlightCase Flight, Shape Shape)> runs, Dictionary<string, Prepared> meshes, bool shapeNoseRadius)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(output) ?? ".");
        using (FileStream file = File.Create(output))
        using (var writer = new Utf8JsonWriter(file, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteStartObject("options");
            writer.WriteEndObject();
            WriteDefaults(writer);
            writer.WriteStartArray("scenarios");
            Console.WriteLine(
                $"{"scenario",-28} {"B",5} {"T_s K",7} {"q W/cm2 cold/hot",17} {"wall K",7} {"shock",6} {"wake",6} {"hull",6} {"standoff m",10} {"wake m",7}  R_n shape");
            foreach ((string name, FlightCase flight, Shape shape) in runs)
            {
                WriteScenario(writer, name, flight, shape, meshes[shape.Name], shapeNoseRadius);
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        Console.WriteLine($"Wrote {output} ({runs.Count} scenarios).");
    }

    private static void WriteDefaults(Utf8JsonWriter writer)
    {
        writer.WriteStartObject("defaults");
        writer.WriteNumber("time", Time);
        writer.WriteNumber("exposure", 1.0);
        WriteCamera(writer, Capsule.Camera);
        writer.WriteStartObject("plasma");
        writer.WriteString("units", "si");
        writer.WriteNumber("layers", SheathLayers);
        writer.WriteNumber("wakeLayers", WakeTubes);
        writer.WriteNumber("rarefied", 0);
        writer.WriteNumber("seed", 1);
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static void WriteScenario(Utf8JsonWriter writer, string name, FlightCase flight, Shape shape, Prepared prepared, bool shapeNoseRadius)
    {
        AtmosphereModel atmosphere = AtmosphereFixtures.Model(flight.Atmosphere);
        FreeStream stream = flight.Stream;
        IShockGas gas = atmosphere.Staircase;
        FlowFootprint footprint = FlowFootprintCalculator.Compute(prepared.Mesh, shape.Flow, prepared.Exposure);
        // In flight the nose radius comes from the shape; the named cases carry the radius of the vehicle they describe.
        double noseRadius = shapeNoseRadius ? PlasmaLookSolver.NoseRadius(footprint) : flight.NoseRadius;
        double wall = EntryModel.SteadyWallTemperature(stream, atmosphere, gas, noseRadius);
        EntryState state = EntryModel.Evaluate(stream, atmosphere, gas, noseRadius, wall);
        EntryState cold = EntryModel.Evaluate(stream, atmosphere, gas, noseRadius, 0.0);
        var frame = new PlasmaFrameParams { FlowDirection = shape.Flow, SheathLayers = SheathLayers, WakeTubes = WakeTubes, Seed = 1 };
        PlasmaLook look = PlasmaLookSolver.Solve(state, atmosphere, footprint, stream, wall, LookSettings.Default, ref frame);

        writer.WriteStartObject();
        writer.WriteString("name", name);
        writer.WriteString("mesh", shape.Name);
        WriteVector(writer, "flow", shape.Flow);
        WriteCamera(writer, shape.Camera);
        writer.WriteNumber("time", Time);
        writer.WriteStartObject("plasma");
        writer.WriteString("units", "si");
        writer.WriteNumber("layers", SheathLayers);
        writer.WriteNumber("wakeLayers", WakeTubes);
        writer.WriteNumber("rarefied", 0);
        writer.WriteNumber("standoff", Round(frame.Standoff));
        writer.WriteNumber("flank", Round(frame.FlankLength));
        writer.WriteNumber("trail", Round(frame.WakeLength));
        writer.WriteNumber("reference", Round(frame.ReferenceRadius));
        writer.WriteNumber("front", Round(frame.FrontExtent));
        writer.WriteNumber("major", Round(frame.WakeMajor));
        writer.WriteNumber("minor", Round(frame.WakeMinor));
        writer.WriteNumber("angle", Round(frame.WakeAngle));
        writer.WriteNumber("station", Round(frame.WakeStation));
        WriteVector(writer, "shock", frame.ShockRadiance);
        WriteVector(writer, "wake", frame.WakeRadiance);
        WriteVector(writer, "hull", frame.HullRadiance);
        writer.WriteNumber("ragged", Round(frame.Raggedness));
        writer.WriteNumber("contrast", Round(frame.StreakContrast));
        writer.WriteNumber("neck", Round(frame.NeckRatio));
        writer.WriteNumber("seed", frame.Seed);
        writer.WriteNumber("scroll", Round(look.ScrollRate));
        writer.WriteEndObject();
        writer.WriteEndObject();

        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{name,-28} {state.Brightness,5:F2} {state.ShockTemperature,7:F0} {cold.ConvectiveHeatFlux / 1e4,8:F1}/{state.ConvectiveHeatFlux / 1e4,-8:F1} {wall,7:F0} " +
            $"{Peak(frame.ShockRadiance),6:G3} {Peak(frame.WakeRadiance),6:G3} {Peak(frame.HullRadiance),6:G3} {frame.Standoff,10:F3} {frame.WakeLength,7:F1}  " +
            $"{noseRadius:G3} m {(shapeNoseRadius ? "used" : "case")}, {PlasmaLookSolver.NoseRadius(footprint):F2} m shape; tint {Format(state.Tint)}{(look.Visible ? "" : "; not visible")}"));
    }

    private static void WriteCamera(Utf8JsonWriter writer, Camera camera)
    {
        writer.WriteStartObject("cam");
        writer.WriteNumber("az", camera.Azimuth);
        writer.WriteNumber("el", camera.Elevation);
        writer.WriteNumber("dist", camera.Distance);
        writer.WriteNumber("fov", camera.Fov);
        writer.WriteNumber("lead", camera.Lead);
        writer.WriteEndObject();
    }

    private static void WriteVector(Utf8JsonWriter writer, string name, Vector3 value)
    {
        writer.WriteStartArray(name);
        writer.WriteNumberValue(Round(value.X));
        writer.WriteNumberValue(Round(value.Y));
        writer.WriteNumberValue(Round(value.Z));
        writer.WriteEndArray();
    }

    private static double Round(float value) =>
        float.IsFinite(value) ? double.Parse(value.ToString("G5", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture) : 0.0;

    private static float Peak(Vector3 v) => MathF.Max(v.X, MathF.Max(v.Y, v.Z));

    private static string Format(Vector3 v) => string.Create(CultureInfo.InvariantCulture, $"({v.X:F2}, {v.Y:F2}, {v.Z:F2})");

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

        throw new InvalidOperationException("Repository root (FallingStar.slnx) not found; pass an output path.");
    }
}
