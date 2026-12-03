using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using BepuPhysics.Collidables;
using BepuUtilities.Memory;
using FallingStar.Geometry;
using FallingStar.Runtime;
using FallingStar.TestSupport;
using KSA.Aero;

namespace FallingStar.AeroHost;

/// <summary>
/// Runs the game's own aero mesher (KSA.Aero, loaded from the game DLLs, no game process and no GPU) on vehicle
/// shape sets, then takes the result through the mod's flight path: <see cref="AeroMeshExtractor"/>,
/// <see cref="PlasmaMeshBuilder"/>, <see cref="FlowExposureBaker"/>, <see cref="PlasmaVertexPacker"/> and
/// <see cref="FlowFootprintCalculator"/>. Each mesh is checked and exported in the game's <c>dumpaero</c> format
/// for the preview tools.
///
/// The built-in vehicles are assembled from the game's collider kinds (box, sphere, capsule, cylinder, convex hull)
/// at stock-like sizes. They are stand-ins: the stock parts' collision hulls ship with the game, not with the DLL
/// snapshot. Shape dumps of real vehicles (<c>*.shapes.json</c> written by the game's <c>dumpaero</c> command) can be
/// passed as a directory and go through the same mesher and the same checks.
///
/// Started by tools/aero_host.py: AeroHost &lt;output directory&gt; [directory of *.shapes.json dumps].
/// </summary>
internal static class Program
{
    private static readonly Quaternion AlongX = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -MathF.PI / 2f);
    private static readonly BufferPool HullPool = new();
    private static readonly string[] AxisNames = ["+X", "-X", "+Y", "-Y", "+Z", "-Z"];
    private const int MinHiddenSample = 20;

    /// <summary>Flying nose first, the range the body radius of each built-in vehicle must fall in (its hull's own
    /// radius up to the disc of its whole frontal area).</summary>
    private static readonly Dictionary<string, (float Low, float High)> HullRadius = new()
    {
        ["aero-capsule"] = (1.8f, 1.96f),
        ["aero-rocket"] = (1.5f, 2.3f),
        ["aero-plane"] = (1.1f, 2.0f),
        ["aero-lander"] = (1.6f, 2.4f),
    };
    private static int _passed;
    private static int _failed;

    private static int Main(string[] args)
    {
        if (args.Length < 1)
        {
            Console.Error.WriteLine("usage: AeroHost <output directory> [directory of *.shapes.json dumps]");
            return 2;
        }

        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        string output = Path.GetFullPath(args[0]);
        Directory.CreateDirectory(output);

        var vehicles = new List<(string Name, AeroMeshSource Source)>
        {
            ("aero-capsule", Capsule()),
            ("aero-rocket", Rocket()),
            ("aero-plane", Plane()),
            ("aero-lander", Lander()),
        };
        if (args.Length > 1)
        {
            string dumps = Path.GetFullPath(args[1]);
            string[] files = Directory.Exists(dumps) ? Directory.GetFiles(dumps, "*" + AeroDump.ShapesExtension) : [];
            Array.Sort(files, StringComparer.Ordinal);
            Console.WriteLine($"Shape dumps in {dumps}: {files.Length}");
            foreach (string file in files)
            {
                string name = Path.GetFileName(file);
                name = "dump-" + AeroObjFile.Slug(name[..^AeroDump.ShapesExtension.Length]);
                vehicles.Add((name, AeroDump.ReadShapes(file, out _)));
            }
        }

        foreach ((string name, AeroMeshSource source) in vehicles)
        {
            Console.WriteLine();
            Console.WriteLine($"== {name}");
            try
            {
                Run(name, source, output);
            }
            catch (Exception error)
            {
                Check(false, $"{name}: no exception", error.ToString());
            }
        }

        Console.WriteLine();
        Console.WriteLine($"aero_host: {_passed} passed, {_failed} failed");
        Console.WriteLine("The game's mesher and the mod's mesh path ran here; the built-in vehicles are stand-ins for stock parts.");
        return _failed == 0 ? 0 : 1;
    }

    private static void Run(string name, AeroMeshSource source, string output)
    {
        // The game's build, synchronously (no worker pool), exactly as PartTree starts it.
        using var builder = new AerodynamicsBuilder();
        builder.Start(source, null, null, null);
        AeroMesh? aero = builder.TryTakeFinished(out Aerodynamics? aerodynamics) ? aerodynamics.Mesh : null;
        Check(aero is not null, $"{name}: the game's mesher built an aero mesh");
        if (aero is null || aerodynamics is null)
        {
            return;
        }

        Console.WriteLine((
            $"  game: {source.Shapes.Count} shapes in {source.PartNames.Length} parts, panel width {aero.PanelWidth:F3} m, " +
            $"{aero.Vertices.Count} vertices, {aero.SolidPanels.Length} solid panels ({aero.StructuralPanels} structural), " +
            $"{aero.SheetPanels.Length} sheet panels, {aero.ClusterCount} clusters, {aero.Erased.Count} shapes erased, " +
            $"{aerodynamics.BuildMillis:F1} ms"));

        // The mod's extraction (the code PlasmaMeshes runs every time a vehicle's aero mesh changes).
        bool extracted = AeroMeshExtractor.TryExtract(aero, out AeroMeshExtract extract);
        Check(extracted, $"{name}: extraction found geometry");
        if (!extracted)
        {
            return;
        }

        bool finite = true;
        Vector3 aeroMin = new(float.MaxValue), aeroMax = new(float.MinValue);
        foreach (Vector3 p in extract.Positions)
        {
            finite &= float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z);
            aeroMin = Vector3.Min(aeroMin, p);
            aeroMax = Vector3.Max(aeroMax, p);
        }

        Check(finite, $"{name}: every aero vertex is finite");
        Console.WriteLine((
            $"  shapes bounds {Format(source.Bounds.Min)} .. {Format(source.Bounds.Max)}; aero mesh bounds {Format(aeroMin)} .. {Format(aeroMax)}"));
        double volume = SignedVolume(extract.Positions, extract.SolidIndices);
        Console.WriteLine(($"  game solid panels wind {(volume >= 0.0 ? "outward" : "INWARD")} (signed volume {volume:F2} m3)"));

        // The mod's mesh preparation with the options the runtime chooses.
        long start = Stopwatch.GetTimestamp();
        PlasmaMeshData plasma = PlasmaMeshBuilder.Build(extract.Positions, extract.SolidIndices, extract.SheetIndices, extract.Options);
        double buildMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        start = Stopwatch.GetTimestamp();
        FlowExposure exposure = FlowExposureBaker.Bake(plasma);
        double bakeMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        PlasmaVertex[] packed = PlasmaVertexPacker.Pack(plasma, exposure);
        Console.WriteLine((
            $"  mod:  max edge {extract.Options.MaxEdgeLength:F2} m, {plasma.VertexCount} vertices, {plasma.TriangleCount} triangles, " +
            $"build {buildMs:F2} ms, bake {bakeMs:F2} ms"));

        Check(plasma.TriangleCount > 0 && packed.Length == plasma.VertexCount, $"{name}: plasma mesh has geometry");
        Check(plasma.TriangleCount <= Math.Max(extract.Options.MaxTriangles, (extract.SolidIndices.Length + 2 * extract.SheetIndices.Length) / 3 * 4),
            $"{name}: plasma mesh stays within the triangle budget", $"{plasma.TriangleCount} triangles");
        float slack = extract.Options.SheetThickness + 0.01f;
        Vector3 low = Vector3.Abs(plasma.BoundsMin - aeroMin), high = Vector3.Abs(plasma.BoundsMax - aeroMax);
        float worst = MathF.Max(MathF.Max(low.X, MathF.Max(low.Y, low.Z)), MathF.Max(high.X, MathF.Max(high.Y, high.Z)));
        Check(worst <= slack, $"{name}: plasma mesh bounds match the aero mesh", ($"off by {worst:F3} m"));
        CheckNormals(name, plasma);
        for (int axis = 0; axis < 6; axis++)
        {
            CheckExposure(name, plasma, exposure, in extract, axis);
        }
        FlowFootprint noseFirst = FlowFootprintCalculator.Compute(plasma, new Vector3(-1f, 0f, 0f), exposure);
        if (HullRadius.TryGetValue(name, out (float Low, float High) hull))
        {
            // Fins, wings, boosters and legs add span; the body the flow meets is still the hull.
            Check(noseFirst.BodyRadius >= hull.Low && noseFirst.BodyRadius <= hull.High, $"{name}: nose first, the body radius follows the hull, not the span",
                $"{noseFirst.BodyRadius:F2} m, expected {hull.Low:F2} .. {hull.High:F2}; span radius {noseFirst.CrossRadius:F2} m");
        }

        CheckFootprint(name, "nose first", plasma, exposure, new Vector3(-1f, 0f, 0f));
        CheckFootprint(name, "tail first", plasma, exposure, new Vector3(1f, 0f, 0f));
        CheckFootprint(name, "belly first, 40 deg", plasma, exposure, -Vector3.Normalize(new Vector3(MathF.Cos(0.698f), 0f, MathF.Sin(0.698f))));

        // Export with the game's own writers, then make sure the game-free reader sees the same mesh.
        string obj = Path.Combine(output, name + AeroDump.MeshExtension);
        AeroDump.WriteMesh(obj, aero);
        AeroDump.WriteShapes(Path.Combine(output, name + AeroDump.ShapesExtension), source, aero.PanelWidth);
        AeroObjFile.Mesh read = AeroObjFile.Read(obj);
        bool same = read.Positions.Length == extract.Positions.Length
            && read.SolidPanels == aero.SolidPanels.Length
            && read.SheetPanels == aero.SheetPanels.Length
            && read.SolidIndices.Length == extract.SolidIndices.Length
            && read.SheetIndices.Length == extract.SheetIndices.Length;
        float drift = 0f;
        for (int i = 0; same && i < read.Positions.Length; i++)
        {
            drift = MathF.Max(drift, Vector3.Distance(read.Positions[i], extract.Positions[i]));
        }

        int flips = same ? CountDifferentTriangles(read.SolidIndices, extract.SolidIndices) + CountDifferentTriangles(read.SheetIndices, extract.SheetIndices) : 0;
        Check(same && drift <= 2.0e-5f, $"{name}: the exported .obj reads back as the same mesh",
            ($"vertex drift {drift:E1} m, {flips} triangles differ (quads whose diagonals tie split either way)"));
        Check(!same || flips <= (read.SolidIndices.Length + read.SheetIndices.Length) / 3 / 4,
            $"{name}: the reader triangulates like the game", $"{flips} triangles differ");
        Console.WriteLine($"  wrote {obj}");
    }

    // ---- checks ----

    /// <summary>At the far end of the mesh along each axis the surface must face that way: an inside-out mesh
    /// would push the sheath into the hull.</summary>
    private static void CheckNormals(string name, PlasmaMeshData mesh)
    {
        float margin = 0.02f * MathF.Max(mesh.BoundRadius, 0.1f);
        int bad = 0;
        string worst = "";
        for (int axis = 0; axis < 6; axis++)
        {
            Vector3 direction = Axis(axis);
            float far = float.MinValue;
            foreach (Vector3 p in mesh.Positions)
            {
                far = MathF.Max(far, Vector3.Dot(p, direction));
            }

            float sum = 0f;
            int count = 0;
            for (int i = 0; i < mesh.VertexCount; i++)
            {
                if (Vector3.Dot(mesh.Positions[i], direction) >= far - margin)
                {
                    sum += Vector3.Dot(mesh.Normals[i], direction);
                    count++;
                }
            }

            float mean = count > 0 ? sum / count : 0f;
            if (mean < -0.05f)
            {
                bad++;
                worst = ($"mean normal . axis = {mean:F2} at the {Format(direction)} end");
            }
        }

        Check(bad == 0, $"{name}: normals face outward at all six extremes", worst);
    }

    /// <summary>
    /// Compares the baked exposure with exact rays against the game's panels. Judged: windward vertices with nothing
    /// upstream (must be open), windward vertices behind a distinct solid part (must be shadowed) and vertices
    /// squarely on the lee side of their own body (must be shadowed). Left out, because the bake is deliberately soft
    /// there (it works at about 1/96 of the vehicle size): grazing and mildly lee-facing surfaces, occluders closer
    /// than a few texels (junction bumps), and vertices behind nothing but an edge-on thin plate.
    /// </summary>
    private static void CheckExposure(string name, PlasmaMeshData mesh, FlowExposure exposure, in AeroMeshExtract source, int axis)
    {
        Vector3 upstream = Axis(axis);
        byte[] open = (axis & 1) == 0 ? exposure.Positive : exposure.Negative;
        int component = axis / 2;
        float distinct = 0.08f * mesh.BoundRadius;
        float clearSum = 0f, hiddenSum = 0f, leeSum = 0f;
        int clear = 0, hidden = 0, lee = 0, clearWrong = 0, hiddenWrong = 0, leeWrong = 0;
        for (int i = 0; i < mesh.VertexCount; i++)
        {
            Vector3 normal = mesh.Normals[i];
            float facing = Vector3.Dot(normal, upstream);
            if (facing is > -0.7f and < 0.2f)
            {
                continue;
            }

            Vector3 origin = mesh.Positions[i] + 0.02f * normal;
            float value = open[3 * i + component] / 255f;
            float solid = NearestHit(source.Positions, source.SolidIndices, origin, upstream);
            if (facing <= -0.7f)
            {
                if (solid < float.MaxValue)
                {
                    leeSum += value;
                    lee++;
                    if (value > 0.5f) leeWrong++;
                }
            }
            else if (solid >= distinct && solid < float.MaxValue)
            {
                hiddenSum += value;
                hidden++;
                if (value > 0.5f) hiddenWrong++;
            }
            else if (solid == float.MaxValue && NearestHit(source.Positions, source.SheetIndices, origin, upstream) == float.MaxValue)
            {
                clearSum += value;
                clear++;
                if (value < 0.5f) clearWrong++;
            }
        }

        string side = AxisNames[axis];
        float clearMean = clear > 0 ? clearSum / clear : 1f;
        Check(clear > 0 && clearMean >= 0.85f && clearWrong <= 0.08f * clear, $"{name}: flow from {side}, windward vertices with a clear view are baked open",
            $"mean {clearMean:F2} over {clear}, {clearWrong} baked shadowed");
        float leeMean = lee > 0 ? leeSum / lee : 0f;
        Check(lee > 0 && leeMean <= 0.1f && leeWrong <= 0.08f * lee, $"{name}: flow from {side}, lee-side vertices are baked shadowed",
            $"mean {leeMean:F2} over {lee}, {leeWrong} baked open");
        float hiddenMean = hidden > 0 ? hiddenSum / hidden : 0f;
        // A handful of vertices says nothing either way: judge only a real sample.
        Check(hidden < MinHiddenSample || (hiddenMean <= 0.3f && hiddenWrong <= 0.2f * hidden), $"{name}: flow from {side}, windward vertices behind another part are baked shadowed",
            hidden < MinHiddenSample ? $"only {hidden} such vertices, not judged" : $"mean {hiddenMean:F2} over {hidden}, {hiddenWrong} baked open");
    }

    /// <summary>Distance to the nearest triangle (either side) crossed by the ray, or float.MaxValue.</summary>
    private static float NearestHit(Vector3[] positions, int[] indices, Vector3 origin, Vector3 direction)
    {
        float nearest = float.MaxValue;
        for (int i = 0; i + 2 < indices.Length; i += 3)
        {
            Vector3 a = positions[indices[i]];
            Vector3 edge1 = positions[indices[i + 1]] - a, edge2 = positions[indices[i + 2]] - a;
            Vector3 p = Vector3.Cross(direction, edge2);
            float determinant = Vector3.Dot(edge1, p);
            if (MathF.Abs(determinant) < 1.0e-9f)
            {
                continue;
            }

            float inverse = 1f / determinant;
            Vector3 toOrigin = origin - a;
            float u = Vector3.Dot(toOrigin, p) * inverse;
            if (u < 0f || u > 1f)
            {
                continue;
            }

            Vector3 q = Vector3.Cross(toOrigin, edge1);
            float v = Vector3.Dot(direction, q) * inverse;
            if (v < 0f || u + v > 1f)
            {
                continue;
            }

            float distance = Vector3.Dot(edge2, q) * inverse;
            if (distance > 1.0e-3f && distance < nearest)
            {
                nearest = distance;
            }
        }

        return nearest;
    }

    private static void CheckFootprint(string name, string label, PlasmaMeshData mesh, FlowExposure exposure, Vector3 flow)
    {
        FlowFootprint f = FlowFootprintCalculator.Compute(mesh, flow, exposure);
        Vector3 size = mesh.BoundsMax - mesh.BoundsMin;
        float along = MathF.Abs(flow.X) * size.X + MathF.Abs(flow.Y) * size.Y + MathF.Abs(flow.Z) * size.Z;
        bool finite = float.IsFinite(f.FrontExtent) && float.IsFinite(f.BackExtent) && float.IsFinite(f.CrossRadius)
            && float.IsFinite(f.MajorRadius) && float.IsFinite(f.MinorRadius) && float.IsFinite(f.MajorAngle)
            && float.IsFinite(f.WakeStation) && float.IsFinite(f.FrontalArea) && float.IsFinite(f.Bluntness);
        bool sane = finite
            && f.FrontExtent >= 0f && f.BackExtent >= 0f && f.FrontExtent + f.BackExtent <= along * 1.001f + 0.01f
            && f.FrontExtent + f.BackExtent >= 0.55f * along
            && f.MinorRadius > 0f && f.MinorRadius <= f.MajorRadius * 1.0001f && f.MajorRadius <= f.CrossRadius * 1.0001f + 0.01f
            && f.CrossRadius <= mesh.BoundRadius * 1.0001f + 0.01f
            && f.FrontalArea > 0f && f.FrontalArea <= MathF.PI * f.CrossRadius * f.CrossRadius * 1.02f
            && f.Bluntness is >= 0f and <= 1f
            && f.BodyRadius > 0f && f.BodyRadius <= f.CrossRadius * 1.0001f && f.WakeScale is >= FlowFootprint.MinWakeScale and <= 1f
            && f.WakeStation >= -f.FrontExtent - 0.01f && f.WakeStation <= f.BackExtent + 0.01f;
        Check(sane, $"{name}: footprint, {label}", (
            $"front {f.FrontExtent:F2} back {f.BackExtent:F2} cross {f.CrossRadius:F2} major {f.MajorRadius:F2} minor {f.MinorRadius:F2} " +
            $"wake at {f.WakeStation:F2} area {f.FrontalArea:F1} m2 bluntness {f.Bluntness:F2}; body radius {f.BodyRadius:F2}, " +
            $"wake column {f.MajorRadius * f.WakeScale:F2} x {f.MinorRadius * f.WakeScale:F2}"));
    }

    private static int CountDifferentTriangles(int[] a, int[] b)
    {
        int different = 0;
        for (int i = 0; i + 2 < a.Length; i += 3)
        {
            if (a[i] != b[i] || a[i + 1] != b[i + 1] || a[i + 2] != b[i + 2])
            {
                different++;
            }
        }

        return different;
    }

    private static double SignedVolume(Vector3[] positions, int[] indices)
    {
        double volume = 0.0;
        for (int i = 0; i + 2 < indices.Length; i += 3)
        {
            Vector3 a = positions[indices[i]], b = positions[indices[i + 1]], c = positions[indices[i + 2]];
            volume += Vector3.Dot(a, Vector3.Cross(b, c)) / 6.0;
        }

        return volume;
    }

    private static void Check(bool condition, string what, string detail = "")
    {
        if (condition)
        {
            _passed++;
        }
        else
        {
            _failed++;
        }

        Console.WriteLine($"  {(condition ? "PASS" : "FAIL")}: {what}{(detail.Length > 0 ? " (" + detail + ")" : "")}");
    }

    private static Vector3 Axis(int index) => index switch
    {
        0 => Vector3.UnitX,
        1 => -Vector3.UnitX,
        2 => Vector3.UnitY,
        3 => -Vector3.UnitY,
        4 => Vector3.UnitZ,
        _ => -Vector3.UnitZ,
    };

    private static string Format(Vector3 v) => ($"({v.X:F2}, {v.Y:F2}, {v.Z:F2})");

    // ---- vehicles: nose toward +X, belly toward +Z, metres ----

    /// <summary>A blunt entry capsule as one convex hull: spherical heat shield at -X, conical afterbody.</summary>
    private static AeroMeshSource Capsule()
    {
        var vehicle = new VehicleShapes();
        const float baseRadius = 1.95f, shieldRadius = 4.7f;
        float rim = MathF.Sqrt(shieldRadius * shieldRadius - baseRadius * baseRadius);
        var points = new List<Vector3>();
        for (int ring = 0; ring <= 5; ring++)
        {
            float r = baseRadius * ring / 5f;
            Ring(points, -(MathF.Sqrt(shieldRadius * shieldRadius - r * r) - rim), r, 28);
        }

        Ring(points, 0.18f, baseRadius, 28);
        Ring(points, 2.95f, 0.55f, 28);
        vehicle.Hull(vehicle.Part("CapsuleHull"), points);
        return vehicle.Build(1);
    }

    /// <summary>A launcher stack: ogive nose, tank, engine section, two strap-on boosters and four thin fins.</summary>
    private static AeroMeshSource Rocket()
    {
        var vehicle = new VehicleShapes();
        var nose = new List<Vector3>();
        for (int ring = 0; ring <= 7; ring++)
        {
            float t = ring / 8f;
            Ring(nose, 12f + 4f * t, 1.5f * MathF.Pow(1f - t * t, 0.75f), 24);
        }

        nose.Add(new Vector3(16f, 0f, 0f));
        vehicle.Hull(vehicle.Part("NoseCone"), nose);
        vehicle.Cylinder(vehicle.Part("Tank"), new Vector3(6f, 0f, 0f), 1.5f, 6f, AlongX);
        vehicle.Cylinder(vehicle.Part("EngineSection"), new Vector3(-1f, 0f, 0f), 1.0f, 1.0f, AlongX);
        vehicle.Capsule(vehicle.Part("BoosterLeft"), new Vector3(4f, 2.05f, 0f), 0.6f, 4f, AlongX);
        vehicle.Capsule(vehicle.Part("BoosterRight"), new Vector3(4f, -2.05f, 0f), 0.6f, 4f, AlongX);
        vehicle.Box(vehicle.Part("FinDorsal"), new Vector3(0.9f, 0f, -2.2f), new Vector3(1.0f, 0.03f, 0.8f));
        vehicle.Box(vehicle.Part("FinVentral"), new Vector3(0.9f, 0f, 2.2f), new Vector3(1.0f, 0.03f, 0.8f));
        vehicle.Box(vehicle.Part("FinLeft"), new Vector3(0.9f, 3.3f, 0f), new Vector3(1.0f, 0.75f, 0.03f));
        vehicle.Box(vehicle.Part("FinRight"), new Vector3(0.9f, -3.3f, 0f), new Vector3(1.0f, 0.75f, 0.03f));
        return vehicle.Build(2);
    }

    /// <summary>A winged glider: capsule fuselage, thin low wing and tail fin, two aft nacelles, a canopy bulge.</summary>
    private static AeroMeshSource Plane()
    {
        var vehicle = new VehicleShapes();
        vehicle.Capsule(vehicle.Part("Fuselage"), Vector3.Zero, 1.1f, 6f, AlongX);
        vehicle.Box(vehicle.Part("Wing"), new Vector3(-2.0f, 0f, 0.45f), new Vector3(2.2f, 5.5f, 0.035f));
        vehicle.Box(vehicle.Part("TailFin"), new Vector3(-6.0f, 0f, -1.9f), new Vector3(1.1f, 0.035f, 1.2f));
        vehicle.Cylinder(vehicle.Part("NacelleLeft"), new Vector3(-5.2f, 1.75f, 0f), 0.5f, 1.6f, AlongX);
        vehicle.Cylinder(vehicle.Part("NacelleRight"), new Vector3(-5.2f, -1.75f, 0f), 0.5f, 1.6f, AlongX);
        vehicle.Sphere(vehicle.Part("Canopy"), new Vector3(4.0f, 0f, -0.75f), 0.75f);
        return vehicle.Build(3);
    }

    /// <summary>A boxy lander: box bus, four ball tanks, a conical cabin, an engine and four thin legs.</summary>
    private static AeroMeshSource Lander()
    {
        var vehicle = new VehicleShapes();
        vehicle.Box(vehicle.Part("Bus"), Vector3.Zero, new Vector3(1.0f, 1.3f, 1.3f));
        var cabin = new List<Vector3>();
        Ring(cabin, 1.0f, 1.2f, 20);
        Ring(cabin, 2.8f, 0.5f, 20);
        vehicle.Hull(vehicle.Part("Cabin"), cabin);
        vehicle.Cylinder(vehicle.Part("Engine"), new Vector3(-1.5f, 0f, 0f), 0.6f, 0.5f, AlongX);
        for (int i = 0; i < 4; i++)
        {
            float y = (i & 1) == 0 ? 1f : -1f, z = (i & 2) == 0 ? 1f : -1f;
            vehicle.Sphere(vehicle.Part("Tank" + i), new Vector3(0f, 1.5f * y, 1.5f * z), 0.75f);
            Vector3 top = new(-0.5f, 1.5f * y, 1.5f * z), foot = new(-2.4f, 2.5f * y, 2.5f * z);
            vehicle.Cylinder(vehicle.Part("Leg" + i), 0.5f * (top + foot), 0.08f, 0.5f * Vector3.Distance(top, foot), FromYTo(foot - top));
        }

        return vehicle.Build(4);
    }

    private static void Ring(List<Vector3> points, float x, float radius, int count)
    {
        if (radius <= 1.0e-4f)
        {
            points.Add(new Vector3(x, 0f, 0f));
            return;
        }

        for (int i = 0; i < count; i++)
        {
            float angle = 2f * MathF.PI * i / count;
            points.Add(new Vector3(x, radius * MathF.Cos(angle), radius * MathF.Sin(angle)));
        }
    }

    /// <summary>The rotation taking the colliders' own axis (+Y) to <paramref name="direction"/>.</summary>
    private static Quaternion FromYTo(Vector3 direction)
    {
        direction = Vector3.Normalize(direction);
        float cosine = Vector3.Dot(Vector3.UnitY, direction);
        if (cosine > 0.9999f)
        {
            return Quaternion.Identity;
        }

        if (cosine < -0.9999f)
        {
            return Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI);
        }

        Vector3 axis = Vector3.Normalize(Vector3.Cross(Vector3.UnitY, direction));
        return Quaternion.CreateFromAxisAngle(axis, MathF.Acos(cosine));
    }

    /// <summary>Collects shapes the way the game does for a part tree: one entry per part, the game's shape kinds
    /// and parameter conventions (AeroShapeSetBuilder.TryAdd).</summary>
    private sealed class VehicleShapes
    {
        private readonly AeroShapeSetBuilder _shapes = new();
        private readonly List<string> _parts = [];

        internal int Part(string id)
        {
            _parts.Add(id);
            return _parts.Count - 1;
        }

        internal void Box(int part, Vector3 center, Vector3 halfExtents) =>
            _shapes.Add(new AeroShape(AeroShapeKind.Box, Quaternion.Identity, center, halfExtents), part);

        internal void Sphere(int part, Vector3 center, float radius) =>
            _shapes.Add(new AeroShape(AeroShapeKind.Sphere, Quaternion.Identity, center, new Vector3(radius, 0f, 0f)), part);

        internal void Capsule(int part, Vector3 center, float radius, float halfLength, Quaternion orientation) =>
            _shapes.Add(new AeroShape(AeroShapeKind.Capsule, orientation, center, new Vector3(radius, halfLength, 0f)), part);

        internal void Cylinder(int part, Vector3 center, float radius, float halfLength, Quaternion orientation) =>
            _shapes.Add(new AeroShape(AeroShapeKind.Cylinder, orientation, center, new Vector3(radius, halfLength, 0f)), part);

        /// <summary>A convex hull of points given in the vehicle frame. The physics library recentres a hull on its
        /// centre of mass, so the shape is placed at that centre (the game keeps the same offset for part hulls).</summary>
        internal void Hull(int part, List<Vector3> points)
        {
            Vector3[] copy = points.ToArray();
            if (!ConvexHullHelper.CreateShape(copy, HullPool, out Vector3 center, out ConvexHull hull))
            {
                throw new InvalidOperationException("Points do not enclose a volume.");
            }

            _shapes.Add(new AeroShape(AeroShapeKind.Hull, Quaternion.Identity, center, Vector3.Zero, _shapes.AddHull(hull)), part);
        }

        internal AeroMeshSource Build(ulong hash) => new(_shapes.Build(), _parts.ToArray(), hash);
    }
}
