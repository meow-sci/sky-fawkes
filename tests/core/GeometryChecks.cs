using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SkyFawkes.Geometry;
using SkyFawkes.TestSupport;
using Mesh = (System.Numerics.Vector3[] Positions, int[] Indices);

namespace SkyFawkes.CoreChecks;

/// <summary>Checks for src/Core/Geometry: mesh preparation, sheet slabs, refinement, exposure bake,
/// flow frame, footprint, vertex packing and the spark emitters.</summary>
public static class GeometryChecks
{
    private const float Open = 0.6f;
    private const float Closed = 0.4f;

    public static void Run(CheckRunner checks)
    {
        checks.Group("geometry: hard-edged cube soup", () => CubeSoup(checks));
        checks.Group("geometry: weld reliability", () => WeldReliability(checks));
        checks.Group("geometry: sphere normals and topology", () => SphereTopology(checks));
        checks.Group("geometry: winding repair", () => WindingRepair(checks));
        checks.Group("geometry: degenerate and non-finite input", () => DegenerateInput(checks));
        checks.Group("geometry: empty input", () => EmptyInput(checks));
        checks.Group("geometry: sharpness", () => Sharpness(checks));
        checks.Group("geometry: sheet slabs", () => SheetSlabs(checks));
        checks.Group("geometry: refinement", () => Refinement(checks));
        checks.Group("geometry: rounding of wide panels", () => Rounding(checks));
        checks.Group("exposure: sphere", () => SphereExposure(checks));
        checks.Group("exposure: shielded stack", () => ShieldedStackExposure(checks));
        checks.Group("exposure: sheet slab and partial shadow", () => SlabAndShadowExposure(checks));
        checks.Group("flow frame", () => FlowFrameChecks(checks));
        checks.Group("footprint", () => Footprint(checks));
        checks.Group("vertex: layout", () => VertexLayout(checks));
        checks.Group("vertex: pack round trip", () => PackRoundTrip(checks));
        checks.Group("sparks: emitter weight", () => EmitterWeight(checks));
        checks.Group("sparks: emitters spread over the parts of a hull", () => EmitterSpread(checks));
        checks.Group("sparks: emitter cap and appended copies", () => EmitterCapAndCopies(checks));
        checks.Group("sparks: emitters favour exposed and sharp places", () => EmitterPreference(checks));
        checks.Group("sparks: degenerate emitter input", () => EmitterDegenerate(checks));
        checks.Group("streamers: roots spread over the surface by area", () => StreamerRootSpread(checks));
        checks.Group("streamers: root count, order and degenerate input", () => StreamerRootCount(checks));
        checks.Group("streamers: roots on a wall the hull carries on beside are shut", () => StreamerRootWalls(checks));
        checks.Group("streamers: the wall search samples what a test of every triangle samples", () => StreamerWallSearch(checks));
        checks.Group("geometry: refinement and rounding give the bytes the plain routines gave", () => BuilderReferences(checks));
        checks.Group("footprint: what the first pass keeps for the others gives the bytes separate passes gave", () => FootprintReference(checks));
        checks.Group("windows: a glass mesh split into its windows", () => Windows(checks));
        checks.Group("timing", () => Timing(checks));
    }

    // ------------------------------------------------------------------ mesh preparation

    private static void CubeSoup(CheckRunner checks)
    {
        Mesh soup = TestShapes.Unindex(TestShapes.Box(new Vector3(-1f), new Vector3(1f)));
        checks.Check(soup.Positions.Length == 36 && soup.Indices.Length == 0, "cube soup has 36 unindexed input vertices");

        PlasmaMeshData mesh = PlasmaMeshBuilder.Build(soup.Positions, soup.Indices);
        checks.Check(mesh.VertexCount == 8, $"cube soup welds to 8 vertices (got {mesh.VertexCount})");
        checks.Check(mesh.TriangleCount == 12, $"cube keeps 12 triangles (got {mesh.TriangleCount})");

        float worst = 1f;
        for (int i = 0; i < mesh.VertexCount; i++)
        {
            Vector3 p = mesh.Positions[i];
            Vector3 diagonal = Vector3.Normalize(new Vector3(MathF.Sign(p.X), MathF.Sign(p.Y), MathF.Sign(p.Z)));
            worst = MathF.Min(worst, Vector3.Dot(mesh.Normals[i], diagonal));
        }

        checks.Check(worst > 0.9999f, $"corner normals lie along the diagonals (min dot {worst:F6})");
        checks.Check(AllUnit(mesh.Normals), "normals are unit length");
        checks.Check(IsClosed(mesh), "every welded edge is shared by exactly two consistently wound triangles");
        checks.Near(SignedVolume(mesh), 8.0, 1e-4, "cube signed volume");
        checks.Check(mesh.BoundsMin == new Vector3(-1f) && mesh.BoundsMax == new Vector3(1f) && mesh.Center == Vector3.Zero,
            "cube bounds and centre");
        checks.Near(mesh.BoundRadius, Math.Sqrt(3.0), 1e-5, "bound radius is half the bounds diagonal");
        checks.Near(mesh.VertexAreas.Sum(), 24.0, 1e-4, "vertex areas sum to the surface area");
        checks.Check(mesh.Sharpness.All(s => MathF.Abs(s - 0.5f) < 1e-3f), "cube corner sharpness is 0.5");

        int[] sequential = Enumerable.Range(0, 36).ToArray();
        PlasmaMeshData indexed = PlasmaMeshBuilder.Build(soup.Positions, sequential);
        checks.Check(indexed.VertexCount == 8 && indexed.TriangleCount == 12, "same soup with sequential indices gives 8 / 12");
    }

    private static void WeldReliability(CheckRunner checks)
    {
        const float weld = 0.002f;
        var rng = new Rng(11);
        int merged = 0, separated = 0;
        const int trials = 2000;
        for (int i = 0; i < trials; i++)
        {
            Vector3 p = rng.InCube(3f);
            Vector3 direction = rng.OnSphere();
            var welder = new VertexWelder(4, weld);
            int a = welder.Add(p);
            if (welder.Add(p + direction * (weld * 0.995f)) == a) merged++;
            if (welder.Add(p + direction * (weld * 1.05f)) != a) separated++;
        }

        checks.Check(merged == trials, $"points just inside the weld distance always merge ({merged}/{trials}, any cell position)");
        checks.Check(separated == trials, $"points just outside the weld distance never merge ({separated}/{trials})");

        Mesh soup = TestShapes.Unindex(TestShapes.Box(new Vector3(-1f), new Vector3(1f)));
        Vector3[] offsets = [Vector3.Zero, new(0.0013f, 0.0027f, 0.0041f), new(12.3456f, -7.89f, 100.001f)];
        bool allEight = true;
        foreach (Vector3 offset in offsets)
        {
            var jittered = new Vector3[soup.Positions.Length];
            for (int i = 0; i < jittered.Length; i++)
            {
                jittered[i] = soup.Positions[i] + offset + rng.InCube(0.0005f);
            }

            allEight &= PlasmaMeshBuilder.Build(jittered, []).VertexCount == 8;
        }

        checks.Check(allEight, "a jittered (+-0.5 mm) cube soup welds to 8 vertices at several offsets");

        Mesh twoCubes = TestShapes.Merge(
            TestShapes.Box(new Vector3(-1f), new Vector3(1f)),
            TestShapes.Box(new Vector3(-1f + 0.003f), new Vector3(1f + 0.003f)));
        checks.Check(PlasmaMeshBuilder.Build(twoCubes.Positions, twoCubes.Indices).VertexCount == 16,
            "corners 3 mm apart (> weld distance) stay separate");
    }

    private static void SphereTopology(CheckRunner checks)
    {
        var center = new Vector3(3f, -1f, 0.5f);
        Mesh sphere = TestShapes.Translate(TestShapes.Sphere(2f, 16, 32), center);
        Mesh soup = TestShapes.Unindex(sphere);
        PlasmaMeshData mesh = PlasmaMeshBuilder.Build(soup.Positions, soup.Indices);
        checks.Check(mesh.VertexCount == sphere.Positions.Length,
            $"sphere soup welds back to {sphere.Positions.Length} vertices (got {mesh.VertexCount})");
        checks.Check(mesh.TriangleCount == sphere.Indices.Length / 3, "sphere keeps every triangle");
        float worst = MinRadialDot(mesh, _ => center);
        checks.Check(worst > 0.995f, $"sphere normals are radial (min dot {worst:F5})");
        checks.Check(IsClosed(mesh), "every welded edge is shared by exactly two consistently wound triangles");
        checks.Near(SignedVolume(mesh), 4.0 / 3.0 * Math.PI * 8.0, 0.05 * 4.0 / 3.0 * Math.PI * 8.0, "sphere volume within 5%");
    }

    private static void WindingRepair(CheckRunner checks)
    {
        Mesh sphere = TestShapes.Sphere(1.5f, 12, 24);
        Mesh inverted = TestShapes.Invert(sphere);

        PlasmaMeshData repaired = PlasmaMeshBuilder.Build(inverted.Positions, inverted.Indices);
        checks.Check(MinRadialDot(repaired, _ => Vector3.Zero) > 0.99f, "inverted sphere: normals repaired to point outward");
        checks.Check(SignedVolume(repaired) > 0.0, "inverted sphere: volume positive after repair");
        checks.Check(IsClosed(repaired), "inverted sphere: still closed and consistently wound");

        PlasmaMeshData raw = PlasmaMeshBuilder.Build(inverted.Positions, inverted.Indices, new PlasmaMeshOptions { FixOrientation = false });
        checks.Check(MaxRadialDot(raw, _ => Vector3.Zero) < -0.99f && SignedVolume(raw) < 0.0,
            "FixOrientation = false keeps the inward winding");

        var offset = new Vector3(5f, 0f, 0f);
        Mesh mixed = TestShapes.Merge(sphere, TestShapes.Translate(inverted, offset));
        PlasmaMeshData both = PlasmaMeshBuilder.Build(mixed.Positions, mixed.Indices);
        float worst = MinRadialDot(both, p => p.X > 2.5f ? offset : Vector3.Zero);
        checks.Check(worst > 0.99f, $"two shells, one inverted: each oriented outward independently (min dot {worst:F4})");

        Mesh invertedSoup = TestShapes.Unindex(TestShapes.Invert(TestShapes.Box(new Vector3(-1f), new Vector3(1f))));
        PlasmaMeshData cube = PlasmaMeshBuilder.Build(invertedSoup.Positions, invertedSoup.Indices);
        checks.Check(MinRadialDot(cube, _ => Vector3.Zero) > 0.99f && SignedVolume(cube) > 0.0, "inverted cube soup repaired");
    }

    private static void DegenerateInput(CheckRunner checks)
    {
        Mesh box = TestShapes.Box(new Vector3(-1f), new Vector3(1f));
        var positions = new List<Vector3>(box.Positions)
        {
            new(float.NaN, 0f, 0f),                       // 8
            new(float.PositiveInfinity, 0f, 0f),          // 9
            box.Positions[0] + new Vector3(1e-4f, 0f, 0f), // 10: welds onto 0
            (box.Positions[0] + box.Positions[1]) * 0.5f, // 11: collinear with 0-1
            new(1e20f, 0f, 0f),                           // 12: absurd but finite
        };
        var indices = new List<int>(box.Indices);
        indices.AddRange([0, 0, 1, 0, 1, 8, 0, 9, 1, 0, 1, 10, 0, 1, 11, 0, 1, 999, -1, 0, 1, 0, 1, 12, 2, 5]);
        PlasmaMeshData mesh = PlasmaMeshBuilder.Build(positions.ToArray(), indices.ToArray());
        checks.Check(mesh.VertexCount == 8 && mesh.TriangleCount == 12,
            $"bad triangles dropped: repeated, NaN, Inf, welded-away, collinear, out of range, partial (got {mesh.VertexCount} / {mesh.TriangleCount})");
        checks.Check(mesh.Normals.All(n => float.IsFinite(n.X) && float.IsFinite(n.Y) && float.IsFinite(n.Z)) && IsClosed(mesh),
            "remaining mesh is finite and closed");

        Mesh soup = TestShapes.Unindex(box);
        var soupPositions = new List<Vector3>(soup.Positions)
        {
            new(float.NaN, 1f, 1f), new(0f, 0f, 0f), new(1f, 0f, 0f), // NaN triangle
            new(5f, 5f, 5f), new(6f, 6f, 6f),                         // trailing partial triangle
        };
        PlasmaMeshData soupMesh = PlasmaMeshBuilder.Build(soupPositions.ToArray(), []);
        checks.Check(soupMesh.VertexCount == 8 && soupMesh.TriangleCount == 12, "soup: NaN triangle and trailing vertices dropped");

        PlasmaMeshData collinear = PlasmaMeshBuilder.Build([new(0f, 0f, 0f), new(1f, 0f, 0f), new(2f, 0f, 0f)], []);
        checks.Check(collinear.VertexCount == 0 && collinear.TriangleCount == 0, "all-degenerate input gives an empty mesh");

        bool oddOptions = true;
        foreach (float weld in new[] { -1f, float.NaN, 0f })
        {
            PlasmaMeshData m = PlasmaMeshBuilder.Build(soup.Positions, [], new PlasmaMeshOptions { WeldDistance = weld });
            oddOptions &= m.VertexCount == 8 && m.TriangleCount == 12;
        }

        checks.Check(oddOptions, "weld distance -1 / NaN / 0 merges exact duplicates only");
        PlasmaMeshData huge = PlasmaMeshBuilder.Build(soup.Positions, [], new PlasmaMeshOptions { WeldDistance = float.PositiveInfinity });
        checks.Check(huge.TriangleCount == 0, "infinite weld distance collapses everything without throwing");
    }

    private static void EmptyInput(CheckRunner checks)
    {
        PlasmaMeshData empty = PlasmaMeshBuilder.Build([], []);
        checks.Check(empty.VertexCount == 0 && empty.TriangleCount == 0 && empty.Positions.Length == 0 &&
                     empty.Normals.Length == 0 && empty.Sharpness.Length == 0 && empty.Indices.Length == 0 &&
                     empty.VertexAreas.Length == 0,
            "empty input gives an empty, valid mesh");
        checks.Check(empty.Center == Vector3.Zero && empty.BoundRadius == 0f && empty.BoundsMin == Vector3.Zero, "empty bounds are zero");

        FlowExposure exposure = FlowExposureBaker.Bake(empty);
        checks.Check(exposure.Positive.Length == 0 && exposure.Negative.Length == 0, "baking an empty mesh gives empty exposure");
        checks.Check(PlasmaVertexPacker.Pack(empty, exposure).Length == 0, "packing an empty mesh gives no vertices");
        FlowFootprint footprint = FlowFootprintCalculator.Compute(empty, Vector3.UnitX);
        checks.Check(footprint.FrontExtent == 0f && footprint.CrossRadius == 0f && footprint.FrontalArea == 0f &&
                     footprint.MajorRadius == 1e-3f && footprint.Bluntness == 0f,
            "footprint of an empty mesh is zero (radii at their 1e-3 floor)");

        checks.Check(PlasmaMeshBuilder.Build([Vector3.Zero, Vector3.UnitX], []).TriangleCount == 0, "two positions, no triangle");
        checks.Check(PlasmaMeshBuilder.Build([Vector3.Zero, Vector3.UnitX, Vector3.UnitY], [0, 1]).TriangleCount == 0,
            "partial index triple ignored");
        checks.Check(PlasmaMeshBuilder.Build([], [], []).TriangleCount == 0, "sheet overload with no input");
    }

    private static void Sharpness(CheckRunner checks)
    {
        // Flat base (several rings, so interior base vertices only see flat neighbours), cylinder, cone and a
        // 0.3 m hemispherical nose.
        Mesh bullet = TestShapes.Lathe(
            [
                (0.0, 0.0), (0.4, 0.0), (0.8, 0.0), (1.2, 0.0), (1.6, 0.0), (2.0, 0.0), (2.0, 1.5), (2.0, 3.0),
                (2.0, 4.5), (2.0, 6.0), (1.15, 7.35), (0.3, 8.7), (0.277, 8.815), (0.212, 8.912), (0.115, 8.977), (0.0, 9.0),
            ],
            32);
        foreach (float maxEdge in new[] { 0f, 0.3f })
        {
            PlasmaMeshData mesh = PlasmaMeshBuilder.Build(bullet.Positions, bullet.Indices, new PlasmaMeshOptions { MaxEdgeLength = maxEdge });
            int tip = 0;
            float flat = 0f;
            for (int i = 0; i < mesh.VertexCount; i++)
            {
                Vector3 p = mesh.Positions[i];
                if (p.Z > mesh.Positions[tip].Z) tip = i;
                if (MathF.Abs(p.Z) < 1e-4f && new Vector2(p.X, p.Y).Length() < 1.3f) flat = MathF.Max(flat, mesh.Sharpness[i]);
            }

            string label = maxEdge > 0f ? $"refined to {maxEdge} m" : "unrefined";
            checks.Check(mesh.Sharpness[tip] > 0.9f && flat < 0.05f && mesh.Sharpness[tip] - flat > 0.5f,
                $"{label}: small-radius nose is sharper than the flat base (nose {mesh.Sharpness[tip]:F3}, flat max {flat:F3})");
            checks.Check(mesh.Sharpness.All(s => s >= 0f && s <= 1f), $"{label}: sharpness within 0..1");

            float[] shell = ShellShape.Sharpness(mesh.Sharpness, mesh.Indices);
            float shellFlat = 0f;
            for (int i = 0; i < mesh.VertexCount; i++)
            {
                Vector3 p = mesh.Positions[i];
                if (MathF.Abs(p.Z) < 1e-4f && new Vector2(p.X, p.Y).Length() < 1.3f) shellFlat = MathF.Max(shellFlat, shell[i]);
            }

            checks.Check(shell.Length == mesh.VertexCount && shell.All(s => s >= 0f && s <= 1f) && shell[tip] - shellFlat > 0.3f,
                $"{label}: averaged for the shells, the nose is still sharper than the flat base (nose {shell[tip]:F3}, flat max {shellFlat:F3})");
        }

        // A strip of quads whose vertices alternate between 0 and 1 along it, as creases and panel middles can:
        // averaged, no vertex is far from its neighbours any more, and a constant stays as it is.
        var strip = new List<int>();
        var alternating = new float[2 * 12];
        for (int i = 0; i < 12; i++)
        {
            alternating[2 * i] = alternating[2 * i + 1] = i % 2;
            if (i < 11)
            {
                int a = 2 * i, b = a + 1, c = a + 2, d = a + 3;
                strip.AddRange([a, c, b, b, c, d]);
            }
        }

        float[] smoothed = ShellShape.Sharpness(alternating, [.. strip]);
        float jump = 0f;
        for (int i = 2; i < 20; i += 2) jump = MathF.Max(jump, MathF.Abs(smoothed[i + 2] - smoothed[i]));
        checks.Check(jump < 0.1f, $"shell shape: neighbours that alternate 0, 1, 0 differ by under 0.1 inside the strip ({jump:F3})");
        float[] constant = ShellShape.Sharpness(Enumerable.Repeat(0.4f, 24).ToArray(), [.. strip]);
        checks.Check(constant.All(v => MathF.Abs(v - 0.4f) < 1e-6f), "shell shape: a constant stays as it is");
        float[] odd = ShellShape.Sharpness([float.NaN, 2f, -1f, 0.5f], [0, 7, 8]);
        checks.Check(odd[0] == 0f && odd[1] == 1f && odd[2] == 0f && odd[3] == 0.5f,
            "shell shape: NaN taken as 0, values held to 0..1, edges to an index out of range skipped");

        // The spread: half the chord between neighbouring unit normals, the largest over a vertex's edges.
        Vector3 tilted = Vector3.Normalize(new Vector3(1f, 0f, 1f));
        float[] spread = ShellShape.Spread([Vector3.UnitZ, Vector3.UnitZ, tilted, -Vector3.UnitZ, Vector3.UnitZ], [0, 1, 2, 2, 3, 3, 9, 9, 9]);
        float expected45 = MathF.Sin(MathF.PI / 8f), expected135 = MathF.Sin(3f * MathF.PI / 8f);
        checks.Check(MathF.Abs(spread[0] - expected45) < 1e-5f && MathF.Abs(spread[1] - expected45) < 1e-5f
                     && MathF.Abs(spread[2] - expected135) < 1e-5f && MathF.Abs(spread[3] - expected135) < 1e-5f && spread[4] == 0f,
            "shell shape: the spread is the sine of half the largest angle to a neighbour's normal (45 degrees: 0.383; 135: 0.924; no edge: 0)");
        PlasmaMeshData ball = Build(TestShapes.Sphere(1f, 24, 48));
        float[] ballSpread = ShellShape.Spread(ball.Normals, ball.Indices);
        checks.Check(ballSpread.All(v => v > 0f && v < 0.15f), $"shell shape: a fine sphere's spread is small everywhere (largest {ballSpread.Max():F3})");
        checks.Check(ShellShape.Pack(0f, 0f) == 0 && ShellShape.Pack(1f, 1f) == 255 && ShellShape.Pack(0.5f, 0.01f) == 0x81
                     && ShellShape.Pack(float.NaN, float.NaN) == 0x0F && ShellShape.Pack(2f, -1f) == 0xF0 && ShellShape.Pack(0.5f, 2f / 15f) == 0x82,
            "shell shape: packed as sharpness (nearest of 16) high and spread (rounded up) low; NaN sharpness 0, NaN spread 1");
    }

    private static void SheetSlabs(CheckRunner checks)
    {
        const float thickness = 0.04f;

        // Lone square sheet, two triangles.
        Mesh square = TestShapes.Quad(new Vector3(-1f, -1f, 0f), new Vector3(2f, 0f, 0f), new Vector3(0f, 2f, 0f));
        PlasmaMeshData slab = PlasmaMeshBuilder.Build(square.Positions, [], square.Indices);
        checks.Check(slab.VertexCount == 8 && slab.TriangleCount == 12,
            $"square sheet becomes a closed slab of 8 vertices / 12 triangles (got {slab.VertexCount} / {slab.TriangleCount})");
        checks.Check(IsClosed(slab), "slab: every welded edge shared by exactly two consistently wound triangles");
        checks.Near(SignedVolume(slab), 4.0 * thickness, 1e-4, "slab volume = area x thickness (positive)");
        bool sidesOpposite = true, rimOutward = true;
        for (int i = 0; i < slab.VertexCount; i++)
        {
            Vector3 p = slab.Positions[i], n = slab.Normals[i];
            sidesOpposite &= p.Z > 0f ? n.Z > 0.5f : n.Z < -0.5f;
            var inPlane = new Vector2(n.X, n.Y);
            rimOutward &= Vector2.Dot(inPlane, Vector2.Normalize(new Vector2(p.X, p.Y))) > 0.5f;
        }

        checks.Check(sidesOpposite, "slab: vertex normals on the two faces point to opposite sides");
        checks.Check(rimOutward, "slab: rim normals point outward in the sheet plane");
        checks.Check(FaceNormalsOpposite(slab), "slab: front and back face normals are exactly opposite");

        // Subdivided sheet with arbitrary (alternating) winding.
        Mesh fine = TestShapes.Subdivide(square, 3);
        int[] mixedWinding = (int[])fine.Indices.Clone();
        for (int t = 3; t + 2 < mixedWinding.Length; t += 6)
        {
            (mixedWinding[t + 1], mixedWinding[t + 2]) = (mixedWinding[t + 2], mixedWinding[t + 1]);
        }

        PlasmaMeshData fineSlab = PlasmaMeshBuilder.Build(fine.Positions, [], mixedWinding);
        checks.Check(IsClosed(fineSlab), "mixed-winding subdivided sheet: closed, consistently wound slab");
        checks.Near(SignedVolume(fineSlab), 4.0 * thickness, 1e-4, "mixed-winding sheet: slab volume");
        bool interiorFaces = true;
        for (int i = 0; i < fineSlab.VertexCount; i++)
        {
            Vector3 p = fineSlab.Positions[i];
            if (MathF.Abs(p.X) < 0.9f && MathF.Abs(p.Y) < 0.9f)
            {
                interiorFaces &= p.Z > 0f ? fineSlab.Normals[i].Z > 0.999f : fineSlab.Normals[i].Z < -0.999f;
            }
        }

        checks.Check(interiorFaces, "mixed-winding sheet: interior normals are +n on the front face and -n on the back");

        PlasmaMeshData thick = PlasmaMeshBuilder.Build(square.Positions, [], square.Indices, new PlasmaMeshOptions { SheetThickness = 0.1f });
        checks.Near(SignedVolume(thick), 0.4, 1e-4, "SheetThickness = 0.1 m gives a 0.1 m slab");
        PlasmaMeshData coarseWeld = PlasmaMeshBuilder.Build(square.Positions, [], square.Indices, new PlasmaMeshOptions { WeldDistance = 0.5f });
        checks.Check(coarseWeld.VertexCount == 8 && IsClosed(coarseWeld), "a weld distance above the slab thickness is clamped (faces stay apart)");

        // Fin sheet sharing two root vertex indices (a vertical box edge) with a box hull.
        Mesh box = TestShapes.Box(new Vector3(-1f), new Vector3(1f));
        Vector3[] withFin = [.. box.Positions, new(2f, 2f, -1f), new(2f, 2f, 1f)];
        int[] fin = [2, 8, 9, 2, 9, 6];
        PlasmaMeshData alone = PlasmaMeshBuilder.Build(box.Positions, box.Indices);
        PlasmaMeshData finned = PlasmaMeshBuilder.Build(withFin, box.Indices, fin);
        float worstCorner = 1f;
        int matched = 0;
        for (int i = 0; i < alone.VertexCount; i++)
        {
            int j = Array.IndexOf(finned.Positions, alone.Positions[i]);
            if (j >= 0)
            {
                matched++;
                worstCorner = MathF.Min(worstCorner, Vector3.Dot(alone.Normals[i], finned.Normals[j]));
            }
        }

        checks.Check(matched == 8 && worstCorner > 0.99999f,
            $"fin on a box edge leaves the box corner normals unchanged ({matched} corners, min dot {worstCorner:F6})");
        checks.Check(finned.VertexCount == 16 && finned.TriangleCount == 24 && IsClosed(finned),
            $"box + fin slab: 16 vertices, 24 triangles, closed (got {finned.VertexCount} / {finned.TriangleCount})");
        checks.Near(SignedVolume(finned), 8.0 + 2.0 * Math.Sqrt(2.0) * thickness, 1e-3, "box + fin slab volume");

        var finnedStage = TestShapes.FinnedStage();
        PlasmaMeshData stage = PlasmaMeshBuilder.Build(finnedStage.Positions, finnedStage.SolidIndices, finnedStage.SheetIndices);
        PlasmaMeshData bare = PlasmaMeshBuilder.Build(finnedStage.Positions, finnedStage.SolidIndices);
        checks.Check(IsClosed(stage) && stage.TriangleCount > bare.TriangleCount && SignedVolume(stage) > SignedVolume(bare),
            $"finned stage: closed, fins add slabs ({bare.TriangleCount} -> {stage.TriangleCount} triangles)");
    }

    private static void Refinement(CheckRunner checks)
    {
        Mesh box = TestShapes.Box(new Vector3(-2f, -2f, -0.5f), new Vector3(2f, 2f, 0.5f));
        PlasmaMeshData coarse = PlasmaMeshBuilder.Build(box.Positions, box.Indices);
        PlasmaMeshData refined = PlasmaMeshBuilder.Build(box.Positions, box.Indices, new PlasmaMeshOptions { MaxEdgeLength = 0.5f });
        checks.Check(coarse.TriangleCount == 12, "refinement off leaves the triangle count unchanged");
        float longest = LongestEdge(refined);
        checks.Check(longest <= 0.5f + 1e-5f, $"4 x 4 x 1 box refined to 0.5 m: longest edge {longest:F4} ({refined.TriangleCount} triangles)");
        checks.Check(IsClosed(refined), "refined box is still closed and consistently wound");
        checks.Near(SignedVolume(refined), 16.0, 1e-3, "refined box keeps its volume");
        checks.Check(refined.BoundsMin == coarse.BoundsMin && refined.BoundsMax == coarse.BoundsMax, "refined box keeps its bounds");
        checks.Near(refined.VertexAreas.Sum(), 2.0 * (16.0 + 4.0 + 4.0), 1e-3, "refined box vertex areas sum to the surface area");

        PlasmaMeshData capped = PlasmaMeshBuilder.Build(box.Positions, box.Indices,
            new PlasmaMeshOptions { MaxEdgeLength = 0.01f, MaxTriangles = 2000 });
        checks.Check(capped.TriangleCount <= 2000 && capped.TriangleCount > 12 && IsClosed(capped),
            $"triangle cap honoured with whole passes only ({capped.TriangleCount} <= 2000, closed)");

        Mesh sphere = TestShapes.Sphere(1f, 12, 24);
        PlasmaMeshData overCap = PlasmaMeshBuilder.Build(sphere.Positions, sphere.Indices,
            new PlasmaMeshOptions { MaxEdgeLength = 0.01f, MaxTriangles = 100 });
        checks.Check(overCap.TriangleCount == sphere.Indices.Length / 3, "input above the cap is left as is (never decimated)");

        var finnedStage = TestShapes.FinnedStage();
        PlasmaMeshData finned = PlasmaMeshBuilder.Build(finnedStage.Positions, finnedStage.SolidIndices, finnedStage.SheetIndices,
            new PlasmaMeshOptions { MaxEdgeLength = 0.8f });
        checks.Check(IsClosed(finned) && LongestEdge(finned) <= 0.8f + 1e-5f, "refined finned stage (slabs included) is closed");
    }

    private static void Rounding(CheckRunner checks)
    {
        // A 12 m cube in 12 triangles, edges of 12 and 17 m: like the wrap the game makes of a large craft.
        Mesh box = TestShapes.Box(new Vector3(-6f), new Vector3(6f));
        var refineOnly = new PlasmaMeshOptions { MaxEdgeLength = 1f };
        var round = new PlasmaMeshOptions { MaxEdgeLength = 1f, RoundFromPanel = 1f, RoundFullPanel = 2.5f };
        PlasmaMeshData faceted = PlasmaMeshBuilder.Build(box.Positions, box.Indices, refineOnly);
        PlasmaMeshData rounded = PlasmaMeshBuilder.Build(box.Positions, box.Indices, round);
        checks.Near(faceted.InputPanel, (12.0 + 12.0 + 12.0 * Math.Sqrt(2.0)) / 3.0, 1e-3, "panel width of a 12 m cube: its triangles' mean edge");
        checks.Check(faceted.Rounding == 0f && rounded.Rounding == 1f, "rounding is off unless asked for, and full for 13.7 m panels");
        checks.Check(rounded.Indices.AsSpan().SequenceEqual(faceted.Indices) && IsClosed(rounded), "rounding moves vertices only: same triangles, still closed");
        double creaseBefore = SharpestCrease(faceted), creaseAfter = SharpestCrease(rounded);
        // The sharpest is at a corner, where three faces meet: 90 degrees between two refined triangles before.
        checks.Check(creaseBefore > 89.0 && creaseAfter < 45.0, $"sharpest crease {creaseBefore:F1} -> {creaseAfter:F1} degrees");
        double volume = SignedVolume(rounded) / 1728.0;
        checks.Check(volume > 0.85 && volume < 1.02, $"the rounded cube keeps its size: {volume:F3} of its volume");
        float reach = MathF.Max(MaxAbs(rounded.BoundsMin), MaxAbs(rounded.BoundsMax));
        checks.Check(reach > 5.4f && reach < 6.3f, $"its faces stay where they were: bounds reach {reach:F3} m of 6");
        float corner = 0f;
        foreach (Vector3 p in rounded.Positions) corner = MathF.Max(corner, p.Length());
        checks.Check(corner < 6f * MathF.Sqrt(3f) - 0.25f, $"its corners are rounded off: farthest vertex {corner:F2} m of {6f * MathF.Sqrt(3f):F2}");
        checks.Check(rounded.Positions.All(MeshMath.IsUsable) && rounded.Normals.All(n => MathF.Abs(n.Length() - 1f) < 1e-3f), "rounded mesh: finite positions, unit normals");
        PlasmaMeshData again = PlasmaMeshBuilder.Build(box.Positions, box.Indices, round);
        checks.Check(again.Positions.AsSpan().SequenceEqual(rounded.Positions), "rounding is deterministic");

        // Panels of a launcher's size: the mesh stands for the hull and is left exactly as it is.
        Mesh small = TestShapes.Box(new Vector3(-0.3f), new Vector3(0.3f));
        PlasmaMeshData smallPlain = PlasmaMeshBuilder.Build(small.Positions, small.Indices, new PlasmaMeshOptions { MaxEdgeLength = 0.25f });
        PlasmaMeshData smallRound = PlasmaMeshBuilder.Build(small.Positions, small.Indices,
            new PlasmaMeshOptions { MaxEdgeLength = 0.25f, RoundFromPanel = 1f, RoundFullPanel = 2.5f });
        checks.Check(smallRound.Rounding == 0f && smallRound.Positions.AsSpan().SequenceEqual(smallPlain.Positions),
            $"0.6 m cube (panel {smallRound.InputPanel:F2} m) is not rounded");

        // In between the two widths the strength is partial and the shape lies between the two.
        Mesh middle = TestShapes.Box(new Vector3(-0.8f), new Vector3(0.8f));
        PlasmaMeshData middleRound = PlasmaMeshBuilder.Build(middle.Positions, middle.Indices,
            new PlasmaMeshOptions { MaxEdgeLength = 0.25f, RoundFromPanel = 1f, RoundFullPanel = 2.5f });
        double middleCrease = SharpestCrease(middleRound);
        checks.Check(middleRound.Rounding > 0.2f && middleRound.Rounding < 0.8f && middleCrease > 30.0 && middleCrease < 89.0,
            $"1.6 m cube (panel {middleRound.InputPanel:F2} m): strength {middleRound.Rounding:F2}, sharpest crease {middleCrease:F1} degrees");

        foreach (float off in new[] { 0f, -1f, float.NaN, float.PositiveInfinity })
        {
            PlasmaMeshData plain = PlasmaMeshBuilder.Build(box.Positions, box.Indices, new PlasmaMeshOptions { MaxEdgeLength = 1f, RoundFromPanel = off });
            checks.Check(plain.Rounding == 0f && plain.Positions.AsSpan().SequenceEqual(faceted.Positions), $"RoundFromPanel {off}: no rounding");
        }

        PlasmaMeshData noPasses = PlasmaMeshBuilder.Build(box.Positions, box.Indices, round with { RoundPasses = 0 });
        checks.Check(noPasses.Rounding == 0f, "no passes: no rounding");
        PlasmaMeshData step = PlasmaMeshBuilder.Build(box.Positions, box.Indices, round with { RoundFullPanel = 0f });
        checks.Check(step.Rounding == 1f, "without a full-strength width every rounded mesh is rounded fully");

        PlasmaMeshOptions chosen = PlasmaMeshOptions.ForBounds(new Vector3(-30f), new Vector3(30f));
        checks.Check(chosen.RoundFromPanel == PlasmaMeshOptions.RoundFrom && chosen.RoundFullPanel == PlasmaMeshOptions.RoundFull,
            "ForBounds turns rounding on between the two panel widths");

        var finnedStage = TestShapes.FinnedStage();
        PlasmaMeshData finned = PlasmaMeshBuilder.Build(finnedStage.Positions, finnedStage.SolidIndices, finnedStage.SheetIndices,
            new PlasmaMeshOptions { MaxEdgeLength = 0.8f, RoundFromPanel = 0.05f });
        checks.Check(finned.Rounding == 1f && IsClosed(finned) && finned.Positions.All(MeshMath.IsUsable), "rounded finned stage (slabs included) is closed and finite");
    }

    /// <summary>The largest angle between the two triangles on either side of an edge, degrees.</summary>
    private static double SharpestCrease(PlasmaMeshData mesh)
    {
        var first = new Dictionary<long, Vector3>();
        double sharpest = 0.0;
        for (int t = 0; t < mesh.Indices.Length; t += 3)
        {
            Vector3 a = mesh.Positions[mesh.Indices[t]], b = mesh.Positions[mesh.Indices[t + 1]], c = mesh.Positions[mesh.Indices[t + 2]];
            Vector3 normal = Vector3.Normalize(Vector3.Cross(b - a, c - a));
            for (int k = 0; k < 3; k++)
            {
                long key = MeshMath.EdgeKey(mesh.Indices[t + k], mesh.Indices[t + (k == 2 ? 0 : k + 1)]);
                if (first.TryGetValue(key, out Vector3 other))
                {
                    sharpest = Math.Max(sharpest, Math.Acos(Math.Clamp(Vector3.Dot(normal, other), -1f, 1f)) * 180.0 / Math.PI);
                }
                else
                {
                    first[key] = normal;
                }
            }
        }

        return sharpest;
    }

    private static float MaxAbs(Vector3 v) => MathF.Max(MathF.Abs(v.X), MathF.Max(MathF.Abs(v.Y), MathF.Abs(v.Z)));

    // ------------------------------------------------------------------ exposure

    private static void SphereExposure(CheckRunner checks)
    {
        PlasmaMeshData mesh = Build(TestShapes.PreviewSphere());
        FlowExposure exposure = FlowExposureBaker.Bake(mesh);
        checks.Check(exposure.Positive.Length == mesh.VertexCount * 3 && exposure.Negative.Length == mesh.VertexCount * 3,
            "exposure has 3 bytes per vertex per sign");
        string[] names = ["X", "Y", "Z"];
        for (int axis = 0; axis < 3; axis++)
        {
            foreach (int sign in new[] { 1, -1 })
            {
                byte[] values = sign > 0 ? exposure.Positive : exposure.Negative;
                float minFacing = 1f, maxAway = 0f;
                int facingCount = 0, awayCount = 0;
                for (int i = 0; i < mesh.VertexCount; i++)
                {
                    float n = sign * Component(mesh.Normals[i], axis);
                    float open = values[3 * i + axis] / 255f;
                    if (n > 0.3f) { minFacing = MathF.Min(minFacing, open); facingCount++; }
                    if (n < -0.3f) { maxAway = MathF.Max(maxAway, open); awayCount++; }
                }

                string direction = (sign > 0 ? "+" : "-") + names[axis];
                checks.Check(facingCount > 0 && minFacing >= Open,
                    $"sphere: vertices facing {direction} are open toward {direction} (min {minFacing:F2} over {facingCount})");
                checks.Check(awayCount > 0 && maxAway <= Closed,
                    $"sphere: vertices facing away from {direction} are closed toward {direction} (max {maxAway:F2} over {awayCount})");
            }
        }

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        bool threw = false;
        try
        {
            FlowExposureBaker.Bake(mesh, 96, cancelled.Token);
        }
        catch (OperationCanceledException)
        {
            threw = true;
        }

        checks.Check(threw, "a cancelled token stops the bake");
    }

    private static void ShieldedStackExposure(CheckRunner checks)
    {
        PlasmaMeshData stack = Build(TestShapes.ShieldedStack());
        PlasmaMeshData lone = Build(TestShapes.ShieldedStack(includeShield: false));
        FlowExposure stackExposure = FlowExposureBaker.Bake(stack);
        FlowExposure loneExposure = FlowExposureBaker.Bake(lone);

        static bool IsWall(Vector3 p, Vector3 n) =>
            MathF.Abs(n.Z) < 0.1f && p.Z > -3.5f && p.Z < 1.2f && new Vector2(p.X, p.Y).Length() < 1.5f;

        Range(stack, stackExposure.Positive, 2, IsWall, out float stackMin, out float stackMax, out int wallCount);
        checks.Check(wallCount > 0 && stackMax <= Closed,
            $"stack: cylinder wall is closed toward +Z, the shield side (max {stackMax:F2} over {wallCount})");
        Range(lone, loneExposure.Positive, 2, IsWall, out float loneMin, out _, out int loneCount);
        checks.Check(loneCount > 0 && loneMin >= Open, $"lone cylinder: edge-on wall is open toward +Z (min {loneMin:F2})");
        Range(lone, loneExposure.Negative, 2, IsWall, out float loneNegMin, out _, out _);
        checks.Check(loneNegMin >= Open, $"lone cylinder: edge-on wall is open toward -Z (min {loneNegMin:F2})");
        Range(stack, stackExposure.Negative, 2, IsWall, out float stackNegMin, out _, out _);
        checks.Check(stackNegMin >= Open, $"stack: wall is open toward -Z, away from the shield (min {stackNegMin:F2})");

        string[] names = ["X", "Y"];
        for (int axis = 0; axis < 2; axis++)
        {
            int a = axis;
            Range(stack, stackExposure.Positive, axis, (p, n) => IsWall(p, n) && Component(n, a) > 0.3f, out float positiveMin, out _, out int pc);
            Range(stack, stackExposure.Negative, axis, (p, n) => IsWall(p, n) && Component(n, a) < -0.3f, out float negativeMin, out _, out int nc);
            checks.Check(pc > 0 && nc > 0 && positiveMin >= Open && negativeMin >= Open,
                $"stack: wall is open toward +-{names[axis]} where it faces them (min {positiveMin:F2} / {negativeMin:F2})");
        }

        Range(stack, stackExposure.Positive, 2, (p, n) => n.Z > 0.9f && p.Z > 2.3f, out float shieldMin, out _, out _);
        checks.Check(shieldMin >= Open, $"stack: shield front face is open toward +Z (min {shieldMin:F2})");
    }

    private static void SlabAndShadowExposure(CheckRunner checks)
    {
        Mesh sheet = TestShapes.Subdivide(TestShapes.Quad(new Vector3(-1f, -1f, 0f), new Vector3(2f, 0f, 0f), new Vector3(0f, 2f, 0f)), 3);
        PlasmaMeshData slab = PlasmaMeshBuilder.Build(sheet.Positions, [], sheet.Indices);
        FlowExposure exposure = FlowExposureBaker.Bake(slab);
        Range(slab, exposure.Positive, 2, (_, n) => n.Z > 0.9f, out float frontOpen, out _, out int frontCount);
        Range(slab, exposure.Negative, 2, (_, n) => n.Z > 0.9f, out _, out float frontClosed, out _);
        Range(slab, exposure.Negative, 2, (_, n) => n.Z < -0.9f, out float backOpen, out _, out int backCount);
        Range(slab, exposure.Positive, 2, (_, n) => n.Z < -0.9f, out _, out float backClosed, out _);
        checks.Check(frontCount > 0 && frontOpen >= Open && frontClosed <= Closed,
            $"slab front face: open toward its side, closed toward the other (min {frontOpen:F2}, max {frontClosed:F2})");
        checks.Check(backCount > 0 && backOpen >= Open && backClosed <= Closed,
            $"slab back face: open toward its side, closed toward the other (min {backOpen:F2}, max {backClosed:F2})");

        // A 2 x 4 box hovering over half of a 4 x 4 x 1 box's top face.
        Mesh scene = TestShapes.Merge(
            TestShapes.Box(new Vector3(-2f, -2f, -0.5f), new Vector3(2f, 2f, 0.5f)),
            TestShapes.Box(new Vector3(-2f, -2f, 1.5f), new Vector3(0f, 2f, 2.5f)));
        PlasmaMeshData coarse = Build(scene);
        int coarseFace = coarse.Positions.Count(p => MathF.Abs(p.Z - 0.5f) < 1e-4f);
        checks.Check(coarseFace == 4, $"unrefined: the large top face has only its {coarseFace} corner vertices");

        PlasmaMeshData refined = PlasmaMeshBuilder.Build(scene.Positions, scene.Indices, new PlasmaMeshOptions { MaxEdgeLength = 0.5f });
        FlowExposure shadow = FlowExposureBaker.Bake(refined);
        int open = 0, closed = 0, wrong = 0;
        for (int i = 0; i < refined.VertexCount; i++)
        {
            Vector3 p = refined.Positions[i];
            if (MathF.Abs(p.Z - 0.5f) > 1e-4f || refined.Normals[i].Z < 0.9f)
            {
                continue;
            }

            float value = shadow.Positive[3 * i + 2] / 255f;
            if (value >= Open) open++;
            if (value <= Closed) closed++;
            if ((p.X < -0.3f && value > Closed) || (p.X > 0.3f && value < Open)) wrong++;
        }

        checks.Check(open > 0 && closed > 0 && wrong == 0,
            $"refined: the large face is partly shadowed toward +Z ({open} open, {closed} closed, {wrong} on the wrong side)");
    }

    // ------------------------------------------------------------------ flow frame and footprint

    private static void FlowFrameChecks(CheckRunner checks)
    {
        var rng = new Rng(3);
        Vector3 minusA = -FlowFrame.ReferenceA;
        float worstUnit = 0f, worstOrtho = 0f, worstHanded = 1f, worstCross = 0f, worstTurn = 0f;
        int continuityCount = 0;
        const float step = 0.5f * MathF.PI / 180f;
        for (int i = 0; i < 400; i++)
        {
            Vector3 f = rng.OnSphere();
            FlowFrame.Compute(f, out Vector3 e1, out Vector3 e2);
            worstUnit = MathF.Max(worstUnit, MathF.Max(MathF.Abs(e1.Length() - 1f), MathF.Abs(e2.Length() - 1f)));
            worstOrtho = MathF.Max(worstOrtho, MathF.Max(MathF.Abs(Vector3.Dot(e1, f)),
                MathF.Max(MathF.Abs(Vector3.Dot(e2, f)), MathF.Abs(Vector3.Dot(e1, e2)))));
            worstHanded = MathF.Min(worstHanded, Vector3.Dot(Vector3.Cross(e1, e2), f));
            worstCross = MathF.Max(worstCross, (Vector3.Cross(f, e1) - e2).Length());

            // Continuity away from -A (outside a 45 degree cone around it).
            if (Vector3.Dot(f, minusA) < MathF.Cos(MathF.PI / 4f))
            {
                Vector3 side = Vector3.Normalize(Vector3.Cross(f, rng.OnSphere()));
                Vector3 g = f * MathF.Cos(step) + side * MathF.Sin(step);
                FlowFrame.Compute(g, out Vector3 g1, out _);
                worstTurn = MathF.Max(worstTurn, MathF.Acos(Math.Clamp(Vector3.Dot(e1, g1), -1f, 1f)) * 180f / MathF.PI);
                continuityCount++;
            }
        }

        checks.Check(worstUnit < 1e-5f, $"frame axes are unit length over 400 directions (worst {worstUnit:E1})");
        checks.Check(worstOrtho < 1e-5f, $"e1, e2 and flow are mutually orthogonal (worst {worstOrtho:E1})");
        checks.Check(worstHanded > 0.9999f && worstCross < 1e-6f, "frame is right-handed: cross(flow, e1) == e2");
        checks.Check(continuityCount > 200 && worstTurn < 2f,
            $"a 0.5 degree flow change turns e1 by < 2 degrees away from -A (worst {worstTurn:F3} over {continuityCount})");

        FlowFrame.Compute(Vector3.UnitZ, out Vector3 z1, out Vector3 z2);
        FlowFrame.Compute(Vector3.Zero, out Vector3 zero1, out Vector3 zero2);
        FlowFrame.Compute(new Vector3(float.NaN, 0f, 1f), out Vector3 nan1, out _);
        FlowFrame.Compute(new Vector3(0f, 0f, 7f), out Vector3 long1, out _);
        checks.Check(zero1 == z1 && zero2 == z2 && nan1 == z1 && (long1 - z1).Length() < 1e-6f,
            "zero / NaN flow falls back to +Z and non-unit flow is normalised");

        // Shader formula reproduced in float for +Z: k = dot(f,B)/max(1+dot(f,A),1e-4), e1 = normalize(B - (A+f)k).
        Vector3 a = FlowFrame.ReferenceA, b = FlowFrame.ReferenceB;
        float k = Vector3.Dot(Vector3.UnitZ, b) / MathF.Max(1f + Vector3.Dot(Vector3.UnitZ, a), 1e-4f);
        Vector3 expected = Vector3.Normalize(b - (a + Vector3.UnitZ) * k);
        checks.Check((expected - z1).Length() < 1e-6f, "matches the sfFlowFrame formula");
        FlowFrame.Compute(minusA, out Vector3 antipode, out _);
        checks.Check(float.IsFinite(antipode.X) && MathF.Abs(antipode.Length() - 1f) < 1e-5f, "flow == -A still yields a finite frame");
    }

    private static void Footprint(CheckRunner checks)
    {
        PlasmaMeshData cylinder = Build(TestShapes.Cylinder(1f, 3f, 40, 6));
        FlowFootprint axial = FlowFootprintCalculator.Compute(cylinder, Vector3.UnitZ);
        checks.Near(axial.FrontExtent, 3.0, 1e-4, "cylinder, flow +Z: front extent");
        checks.Near(axial.BackExtent, 3.0, 1e-4, "cylinder, flow +Z: back extent");
        checks.Near(axial.CrossRadius, 1.0, 1e-4, "cylinder, flow +Z: cross radius");
        checks.Check(MathF.Abs(axial.MajorRadius - 1f) < 0.01f && MathF.Abs(axial.MinorRadius - 1f) < 0.01f,
            $"cylinder, flow +Z: circular cross-section ({axial.MajorRadius:F4} x {axial.MinorRadius:F4})");
        FlowFootprint side = FlowFootprintCalculator.Compute(cylinder, Vector3.UnitX);
        checks.Near(side.FrontExtent, 1.0, 1e-4, "cylinder, flow +X: front extent");
        checks.Near(side.BackExtent, 1.0, 1e-4, "cylinder, flow +X: back extent");
        checks.Near(side.CrossRadius, Math.Sqrt(10.0), 1e-4, "cylinder, flow +X: cross radius");
        checks.Check(FlowFootprintCalculator.Compute(cylinder, new Vector3(0f, 0f, -7f)) == FlowFootprintCalculator.Compute(cylinder, -Vector3.UnitZ),
            "non-unit flow direction is normalised");
        checks.Check(FlowFootprintCalculator.Compute(cylinder, Vector3.Zero) == axial &&
                     FlowFootprintCalculator.Compute(cylinder, new Vector3(float.NaN, 1f, 0f)) == axial,
            "zero / NaN flow direction falls back to +Z");

        // Cone, apex +Z; flow mostly along +Z: the base reaches upstream further than the apex reaches downstream.
        PlasmaMeshData cone = Build(TestShapes.Lathe([(0.0, 0.0), (1.0, 0.0), (0.0, 2.0)], 40));
        FlowFootprint oblique = FlowFootprintCalculator.Compute(cone, new Vector3(0f, 0.6f, 0.8f));
        checks.Near(oblique.FrontExtent, 1.4, 1e-4, "cone, oblique flow: front extent (upstream reach)");
        checks.Near(oblique.BackExtent, 0.8, 1e-4, "cone, oblique flow: back extent (downstream reach)");

        PlasmaMeshData sphere = Build(TestShapes.Sphere(1f, 32, 64));
        Vector3 flow = Vector3.Normalize(new Vector3(0.3f, -0.5f, 0.81f));
        FlowFootprint ball = FlowFootprintCalculator.Compute(sphere, flow);
        checks.Check(MathF.Abs(ball.MajorRadius - 1f) < 0.01f && MathF.Abs(ball.MinorRadius - 1f) < 0.01f && MathF.Abs(ball.CrossRadius - 1f) < 0.01f,
            $"sphere: major = minor = cross radius = r ({ball.MajorRadius:F4}, {ball.MinorRadius:F4}, {ball.CrossRadius:F4})");
        checks.Near(ball.FrontalArea, Math.PI, 0.03 * Math.PI, "sphere: frontal area ~ pi r^2");
        checks.Near(ball.Bluntness, 2.0 / 3.0, 0.03, "sphere: bluntness ~ 2/3");
        checks.Check(ball.WakeStation >= 0f && ball.WakeStation <= 0.45f,
            $"sphere: wake leaves just behind the equator (station {ball.WakeStation:F3} r; the 0.9 r band ends at 0.436 r)");

        Mesh longBox = TestShapes.Box(new Vector3(-0.5f, -1f, -3f), new Vector3(0.5f, 1f, 3f));
        PlasmaMeshData bar = PlasmaMeshBuilder.Build(longBox.Positions, longBox.Indices,
            new PlasmaMeshOptions { MaxEdgeLength = 0.1f, MaxTriangles = 100000 });
        FlowFootprint box = FlowFootprintCalculator.Compute(bar, Vector3.UnitZ);
        FlowFrame.Compute(Vector3.UnitZ, out Vector3 e1, out Vector3 e2);
        Vector3 majorAxis = e1 * MathF.Cos(box.MajorAngle) + e2 * MathF.Sin(box.MajorAngle);
        checks.Check(MathF.Abs(box.MajorRadius - 1f) < 1e-3f && MathF.Abs(box.MinorRadius - 0.5f) < 1e-3f,
            $"1 x 2 x 6 box along its long axis: semi-axes 1.0 and 0.5 ({box.MajorRadius:F4}, {box.MinorRadius:F4})");
        checks.Check(MathF.Abs(Vector3.Dot(majorAxis, Vector3.UnitY)) > 0.999f && box.MajorAngle > -MathF.PI / 2f && box.MajorAngle <= MathF.PI / 2f,
            $"box: major axis lies along the wider cross axis (angle {box.MajorAngle:F4} rad)");
        checks.Check(box.Bluntness > 0.9f, $"box: flat face square to the flow is blunt ({box.Bluntness:F3})");
        // Rim vertices carry 45 degree normals and a share of the side faces: about +1.2 h per metre of rim.
        checks.Near(box.FrontalArea, 2.0, 0.16, "box: frontal area ~ 2 m^2 (refined to 0.1 m)");
        checks.Near(box.WakeStation, 3.0, 1e-3, "box: wake station at the downstream end");
        checks.Check(MathF.Abs(box.WakeSlopeMajor) < 0.02f && MathF.Abs(box.WakeSlopeMinor) < 0.02f && box.WakeRise < 0.05f,
            $"box along its long axis: the wake leaves it square to the flow (slopes {box.WakeSlopeMajor:F4}, {box.WakeSlopeMinor:F4}, rise {box.WakeRise:F4})");

        // The same bar flying at an angle: its sheltered side is on a slant, and so is the wake's start.
        foreach (float tilt in new[] { 30f, 55f, 80f })
        {
            float radians = tilt * MathF.PI / 180f;
            // The flow makes that angle with the bar's long axis (Z), turned toward X (the bar's thin side).
            Vector3 slanted = new(MathF.Sin(radians), 0f, MathF.Cos(radians));
            FlowFootprint leaning = FlowFootprintCalculator.Compute(bar, slanted);
            FlowFrame.Compute(slanted, out Vector3 s1, out Vector3 s2);
            Vector3 leanMajor = s1 * MathF.Cos(leaning.MajorAngle) + s2 * MathF.Sin(leaning.MajorAngle);
            Vector3 leanMinor = s2 * MathF.Cos(leaning.MajorAngle) - s1 * MathF.Sin(leaning.MajorAngle);
            // Across the flow, the direction in which the bar's far end lies: Z less its part along the flow.
            Vector3 lean = Vector3.Normalize(Vector3.UnitZ - slanted * MathF.Cos(radians));
            float slope = leaning.WakeSlopeMajor * Vector3.Dot(leanMajor, lean) + leaning.WakeSlopeMinor * Vector3.Dot(leanMinor, lean);
            float sideways = leaning.WakeSlopeMajor * Vector3.Dot(leanMajor, Vector3.UnitY) + leaning.WakeSlopeMinor * Vector3.Dot(leanMinor, Vector3.UnitY);
            float expected = 1f / MathF.Tan(radians);
            // The bar's downstream end face is part of its sheltered side too, and at a small angle a large part of
            // what the wake sees of it, so the plane through both is a little less steep than the flank alone.
            checks.Check(slope <= expected + 0.02f && slope > 0.8f * expected && MathF.Abs(sideways) < 0.05f,
                $"bar at {tilt:F0} degrees to the flow: the wake's start slopes like its sheltered side ({slope:F3}, cot = {expected:F3}; sideways {sideways:F3})");
            // The plane lies on the sheltered side: of the vertices that face downstream, none reaches far behind
            // the wake's start (the bar is 1 m thick and 6 m long) and on average they are close to it.
            float station = leaning.WakeStation - leaning.WakeRise;
            float worst = float.NegativeInfinity;
            double gap = 0.0;
            int sheltered = 0;
            for (int i = 0; i < bar.Positions.Length; i++)
            {
                Vector3 relative = bar.Positions[i] - bar.Center;
                float plane = station + leaning.WakeSlopeMajor * Vector3.Dot(relative, leanMajor) + leaning.WakeSlopeMinor * Vector3.Dot(relative, leanMinor);
                float behind = Vector3.Dot(relative, slanted) - MathF.Min(plane, leaning.WakeStation);
                worst = MathF.Max(worst, behind);
                if (Vector3.Dot(bar.Normals[i], slanted) > 0.5f)
                {
                    gap += MathF.Abs(behind);
                    sheltered++;
                }
            }

            gap /= Math.Max(sheltered, 1);
            checks.Check(leaning.WakeRise >= 0f && worst < 1.3f && gap < 0.45,
                $"bar at {tilt:F0} degrees: the wake starts on its sheltered side (rise {leaning.WakeRise:F3}; farthest part behind the start {worst:F3} m, mean distance of the sheltered side {gap:F3} m)");
        }

        // A craft whose sheltered side is not flat: a long bar with modules, a boom across it and a truss. As it
        // turns, the wake's start has to follow without a jump (the grid fit this replaced moved it by 8 m in half
        // a degree), and it has to lie in the hollow, so that no part of the craft is left far behind it.
        var crossParts = new List<Mesh>
        {
            TestShapes.Box(new Vector3(-40f, -2f, -2f), new Vector3(40f, 2f, 2f)),
            TestShapes.Box(new Vector3(-2f, -2f, -42f), new Vector3(2f, 2f, -2f)),
            TestShapes.Box(new Vector3(-1f, -15f, -1f), new Vector3(1f, 15f, 1f)),
            TestShapes.Box(new Vector3(-5f, -5f, -30f), new Vector3(5f, 5f, -22f)),
        };
        foreach (float x in new[] { -34f, -18f, 16f, 30f }) crossParts.Add(TestShapes.Box(new Vector3(x - 4f, -4f, -4f), new Vector3(x + 4f, 4f, 4f)));
        Mesh crossShape = TestShapes.Merge(crossParts.ToArray());
        PlasmaMeshData cross = PlasmaMeshBuilder.Build(crossShape.Positions, crossShape.Indices, new PlasmaMeshOptions { MaxEdgeLength = 2f });
        FlowExposure crossExposure = FlowExposureBaker.Bake(cross);
        foreach (float yaw in new[] { 0f, 20f })
        {
            float stepStation = 0f, stepPlane = 0f, stepSlope = 0f, deepest = 0f;
            bool have = false;
            float lastStation = 0f, lastPlane = 0f, last1 = 0f, last2 = 0f;
            for (float pitch = 0f; pitch <= 90.01f; pitch += 0.5f)
            {
                float p = pitch * MathF.PI / 180f, y = yaw * MathF.PI / 180f;
                Vector3 turned = Vector3.Normalize(new Vector3(MathF.Sin(p) * MathF.Cos(y), MathF.Sin(y), -MathF.Cos(p) * MathF.Cos(y)));
                FlowFootprint f = FlowFootprintCalculator.Compute(cross, turned, crossExposure);
                float c = MathF.Cos(f.MajorAngle), s = MathF.Sin(f.MajorAngle);
                // The slope in the flow frame, which does not turn when the two semi-axes change places.
                float slope1 = f.WakeSlopeMajor * c - f.WakeSlopeMinor * s, slope2 = f.WakeSlopeMajor * s + f.WakeSlopeMinor * c;
                float plane = f.WakeStation - f.WakeRise;
                if (have)
                {
                    stepStation = MathF.Max(stepStation, MathF.Abs(f.WakeStation - lastStation));
                    stepPlane = MathF.Max(stepPlane, MathF.Abs(plane - lastPlane));
                    stepSlope = MathF.Max(stepSlope, MathF.Max(MathF.Abs(slope1 - last1), MathF.Abs(slope2 - last2)));
                }

                deepest = MathF.Max(deepest, f.WakeRise / (f.FrontExtent + f.BackExtent));
                (lastStation, lastPlane, last1, last2, have) = (f.WakeStation, plane, slope1, slope2, true);
            }

            checks.Check(stepStation < 1f && stepPlane < 1f && stepSlope < 0.05f,
                $"cross turning in half degrees, yaw {yaw:F0}: largest step of the wake station {stepStation:F3} m, of the start plane {stepPlane:F3} m, of its slope {stepSlope:F4}");
            checks.Check(deepest > 0.15f && deepest < 0.8f, $"cross, yaw {yaw:F0}: the wake starts in the hollow (deepest rise {deepest:F2} of the craft's length along the flow)");
        }

        FlowFootprint ballLeave = FlowFootprintCalculator.Compute(sphere, flow);
        checks.Check(MathF.Abs(ballLeave.WakeSlopeMajor) < 0.05f && MathF.Abs(ballLeave.WakeSlopeMinor) < 0.05f,
            $"sphere: the wake leaves it square to the flow from any direction ({ballLeave.WakeSlopeMajor:F4}, {ballLeave.WakeSlopeMinor:F4})");

        PlasmaMeshData capsule = Build(TestShapes.Capsule());
        FlowFootprint shield = FlowFootprintCalculator.Compute(capsule, Vector3.UnitZ);
        float cz = capsule.Center.Z;
        checks.Check(shield.WakeStation >= -0.5f - cz - 0.05f && shield.WakeStation <= -0.2f - cz + 0.05f,
            $"capsule, flow +Z: wake station at the shoulder ({shield.WakeStation:F3} from the centre; shoulder ring {-0.5f - cz:F3}, far end {2.6f - cz:F3})");

        PlasmaMeshData stack = Build(TestShapes.ShieldedStack());
        FlowExposure exposure = FlowExposureBaker.Bake(stack);
        FlowFootprint shieldedRaw = FlowFootprintCalculator.Compute(stack, -Vector3.UnitZ);
        FlowFootprint shieldedOpen = FlowFootprintCalculator.Compute(stack, -Vector3.UnitZ, exposure);
        checks.Check(shieldedOpen.FrontalArea < 0.95f * shieldedRaw.FrontalArea && shieldedOpen.FrontalArea > 0.8f * MathF.PI * 9f,
            $"shielded stack, flow from the shield side: exposure-weighted frontal area {shieldedOpen.FrontalArea:F2} < unweighted {shieldedRaw.FrontalArea:F2}");
        FlowFootprint tailRaw = FlowFootprintCalculator.Compute(stack, Vector3.UnitZ);
        FlowFootprint tailOpen = FlowFootprintCalculator.Compute(stack, Vector3.UnitZ, exposure);
        float hidden = tailRaw.FrontalArea - tailOpen.FrontalArea;
        checks.Check(hidden > 0.5f * MathF.PI && hidden < 1.5f * MathF.PI,
            $"shielded stack, flow from the open end: only the shield's back face behind the cylinder (~pi m^2) is hidden ({hidden:F2} m^2)");
    }

    // ------------------------------------------------------------------ vertices

    private static void VertexLayout(CheckRunner checks)
    {
        checks.Check(Unsafe.SizeOf<PlasmaVertex>() == 32 && Marshal.SizeOf<PlasmaVertex>() == 32 && PlasmaVertex.SizeInBytes == 32,
            "PlasmaVertex is 32 bytes");
        checks.Check(Offset(nameof(PlasmaVertex.Position)) == 0 && PlasmaVertex.PositionOffset == 0, "Position at offset 0");
        checks.Check(Offset(nameof(PlasmaVertex.Normal)) == 12 && PlasmaVertex.NormalOffset == 12, "Normal at offset 12");
        checks.Check(Offset(nameof(PlasmaVertex.OpenPosX)) == 24 && Offset(nameof(PlasmaVertex.OpenPosY)) == 25 &&
                     Offset(nameof(PlasmaVertex.OpenPosZ)) == 26 && Offset(nameof(PlasmaVertex.Sharpness)) == 27 &&
                     PlasmaVertex.ExposurePositiveOffset == 24,
            "OpenPosX/Y/Z, Sharpness at offsets 24..27");
        checks.Check(Offset(nameof(PlasmaVertex.OpenNegX)) == 28 && Offset(nameof(PlasmaVertex.OpenNegY)) == 29 &&
                     Offset(nameof(PlasmaVertex.OpenNegZ)) == 30 && Offset(nameof(PlasmaVertex.ShellShape)) == 31 &&
                     PlasmaVertex.ExposureNegativeOffset == 28,
            "OpenNegX/Y/Z, ShellShape at offsets 28..31");
    }

    private static void PackRoundTrip(CheckRunner checks)
    {
        PlasmaMeshData mesh = Build(TestShapes.Translate(TestShapes.Capsule(), new Vector3(4f, -2f, 7f)));
        FlowExposure exposure = FlowExposureBaker.Bake(mesh, 48);
        PlasmaVertex[] open = PlasmaVertexPacker.Pack(mesh, null);
        PlasmaVertex[] packed = PlasmaVertexPacker.Pack(mesh, exposure);
        float[] shell = ShellShape.Sharpness(mesh.Sharpness, mesh.Indices);
        float[] spread = ShellShape.Spread(mesh.Normals, mesh.Indices);

        bool geometry = open.Length == mesh.VertexCount, openBytes = true, exposureBytes = true;
        for (int i = 0; i < open.Length; i++)
        {
            PlasmaVertex v = open[i];
            geometry &= v.Position == mesh.Positions[i] - mesh.Center && v.Normal == mesh.Normals[i] &&
                        v.Sharpness == (byte)(Math.Clamp(mesh.Sharpness[i], 0f, 1f) * 255f + 0.5f) &&
                        v.ShellShape == ShellShape.Pack(shell[i], spread[i]) &&
                        packed[i].Sharpness == v.Sharpness && packed[i].ShellShape == v.ShellShape;
            openBytes &= v.OpenPosX == 255 && v.OpenPosY == 255 && v.OpenPosZ == 255 && v.OpenNegX == 255 && v.OpenNegY == 255 && v.OpenNegZ == 255;
            PlasmaVertex p = packed[i];
            exposureBytes &= p.OpenPosX == exposure.Positive[3 * i] && p.OpenPosY == exposure.Positive[3 * i + 1] &&
                             p.OpenPosZ == exposure.Positive[3 * i + 2] && p.OpenNegX == exposure.Negative[3 * i] &&
                             p.OpenNegY == exposure.Negative[3 * i + 1] && p.OpenNegZ == exposure.Negative[3 * i + 2];
        }

        checks.Check(geometry, "pack: positions relative to the centre, normals, sharpness and shell shape bytes, kept by the exposure");
        checks.Check(openBytes, "pack without exposure: fully open (255)");
        checks.Check(exposureBytes, "pack with exposure: bytes copied per axis and sign");
        Vector3 min = new(float.MaxValue), max = new(float.MinValue);
        foreach (PlasmaVertex v in packed)
        {
            min = Vector3.Min(min, v.Position);
            max = Vector3.Max(max, v.Position);
        }

        checks.Check((min + max).Length() < 1e-4f, "packed positions are centred on the body centre");

        PlasmaVertexPacker.ApplyExposure(open, exposure);
        checks.Check(open.AsSpan().SequenceEqual(packed), "ApplyExposure on an open pack equals packing with exposure");

        ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(packed.AsSpan());
        PlasmaVertex first = packed[0];
        checks.Check(bytes.Length == packed.Length * 32 && BitConverter.ToSingle(bytes[..4]) == first.Position.X &&
                     BitConverter.ToSingle(bytes[12..16]) == first.Normal.X && bytes[24] == first.OpenPosX &&
                     bytes[27] == first.Sharpness && bytes[28] == first.OpenNegX && bytes[31] == first.ShellShape,
            "raw bytes follow the documented vertex layout");

        bool threw = false;
        try
        {
            PlasmaVertexPacker.ApplyExposure(open.AsSpan(1), exposure);
        }
        catch (ArgumentException)
        {
            threw = true;
        }

        checks.Check(threw, "ApplyExposure rejects a vertex count mismatch");
    }

    // ------------------------------------------------------------------ spark emitters

    private static void EmitterWeight(CheckRunner checks)
    {
        var flat = new PlasmaVertex { Sharpness = 0, OpenPosX = 255, OpenPosY = 255, OpenPosZ = 255, OpenNegX = 255, OpenNegY = 255, OpenNegZ = 255 };
        checks.Near(SparkEmitters.Weight(flat, 4f), 0.25 * 1.05 * 2.0, 1e-6, "weight of an open flat vertex: 0.25 * 1.05 * sqrt(4)");
        PlasmaVertex sharp = flat with { Sharpness = 255 };
        checks.Near(SparkEmitters.Weight(sharp, 4f), 1.25 * 1.05 * 2.0, 1e-6, "a sharp vertex weighs five times a flat one");
        PlasmaVertex shut = flat with { OpenPosX = 0, OpenPosY = 0, OpenPosZ = 0, OpenNegX = 0, OpenNegY = 0, OpenNegZ = 0 };
        checks.Near(SparkEmitters.Weight(shut, 4f), 0.25 * 0.05 * 2.0, 1e-7, "a fully shadowed vertex keeps a twenty-first of the weight");
        PlasmaVertex half = flat with { OpenNegX = 0, OpenNegY = 0, OpenNegZ = 0 };
        checks.Near(SparkEmitters.Weight(half, 1f), 0.25 * 0.55, 1e-6, "openness is the mean of the six bytes");
        checks.Check(SparkEmitters.Weight(flat, 0f) == 0f && SparkEmitters.Weight(flat, -1f) == 0f && SparkEmitters.Weight(flat, float.NaN) == 0f
                     && SparkEmitters.Weight(flat, float.PositiveInfinity) == 0f, "zero, negative and non-finite areas weigh nothing");
    }

    private static void EmitterSpread(CheckRunner checks)
    {
        // Three separate bodies along X; their vertices come one body after the other.
        Mesh parts = TestShapes.Merge(
            TestShapes.Translate(TestShapes.Sphere(1f, 12, 24), new Vector3(-6f, 0f, 0f)),
            TestShapes.Translate(TestShapes.Sphere(1.5f, 16, 32), Vector3.Zero),
            TestShapes.Translate(TestShapes.Sphere(0.8f, 10, 20), new Vector3(6f, 0f, 0f)));
        PlasmaMeshData mesh = Build(parts);
        PlasmaVertex[] vertices = PlasmaVertexPacker.Pack(mesh, FlowExposureBaker.Bake(mesh, 48));
        int[] chosen = SparkEmitters.Select(vertices, mesh);
        checks.Check(mesh.VertexCount > SparkEmitters.MaxCount && chosen.Length > 200 && chosen.Length <= SparkEmitters.MaxCount,
            $"{mesh.VertexCount} vertices give {chosen.Length} emitters (at most {SparkEmitters.MaxCount})");

        static int Part(Vector3 p) => p.X < -3f ? 0 : p.X > 3f ? 2 : 1;
        var weight = new double[3];
        for (int i = 0; i < mesh.VertexCount; i++)
        {
            weight[Part(mesh.Positions[i])] += SparkEmitters.Weight(vertices[i], mesh.VertexAreas[i]);
        }

        var count = new int[3];
        foreach (int i in chosen) count[Part(mesh.Positions[i])]++;
        double total = weight.Sum();
        bool proportional = true;
        for (int part = 0; part < 3; part++)
        {
            double expected = weight[part] / total * chosen.Length;
            proportional &= Math.Abs(count[part] - expected) <= 0.05 * chosen.Length;
        }

        checks.Check(count.All(c => c > 0) && proportional,
            $"every part gets emitters in proportion to its weight ({string.Join(", ", count)} of {chosen.Length})");

        var firstParts = new HashSet<int>(chosen.Take(24).Select(i => Part(mesh.Positions[i])));
        checks.Check(firstParts.Count == 3, "the first 24 emitters in draw order already reach all three parts");

        // One sphere whose vertices run ring by ring from pole to pole: the draw order must not follow them.
        PlasmaMeshData sphere = Build(TestShapes.Sphere(2f, 60, 64));
        PlasmaVertex[] packed = PlasmaVertexPacker.Pack(sphere, null);
        int[] order = SparkEmitters.Select(packed, sphere);
        static int Octant(Vector3 p) => (p.X >= 0f ? 1 : 0) | (p.Y >= 0f ? 2 : 0) | (p.Z >= 0f ? 4 : 0);
        var octants = new HashSet<int>(order.Take(64).Select(i => Octant(sphere.Positions[i])));
        int upper = order.Take(32).Count(i => sphere.Positions[i].Z > 0f);
        checks.Check(octants.Count == 8, $"the first 64 emitters of a sphere reach all eight octants ({octants.Count})");
        checks.Check(upper is >= 8 and <= 24, $"the first 32 emitters are spread over both hemispheres ({upper} in the upper one)");

        int[] again = SparkEmitters.Select(PlasmaVertexPacker.Pack(sphere, null), sphere);
        PlasmaVertex[] appended = SparkEmitters.Append(packed, sphere, out int start, out int emitters);
        PlasmaVertex[] appendedAgain = SparkEmitters.Append(PlasmaVertexPacker.Pack(sphere, null), sphere, out int start2, out int emitters2);
        checks.Check(order.AsSpan().SequenceEqual(again) && appended.AsSpan().SequenceEqual(appendedAgain) && start == start2 && emitters == emitters2,
            "deterministic: the same mesh gives the same emitters in the same order");
    }

    private static void EmitterCapAndCopies(CheckRunner checks)
    {
        Mesh big = TestShapes.Sphere(1f, 101, 100);
        PlasmaMeshData mesh = Build(big);
        PlasmaVertex[] vertices = PlasmaVertexPacker.Pack(mesh, null);
        PlasmaVertex[] original = (PlasmaVertex[])vertices.Clone();
        int[] sources = SparkEmitters.Select(vertices, mesh);
        PlasmaVertex[] result = SparkEmitters.Append(vertices, mesh, out int start, out int count);
        checks.Check(count == SparkEmitters.MaxCount && sources.Length == count,
            $"{mesh.VertexCount} vertices of similar weight give exactly {SparkEmitters.MaxCount} emitters (got {count})");
        checks.Check(start == mesh.VertexCount && result.Length == start + count, "start is the original vertex count, the copies end the array");
        checks.Check(result.AsSpan(0, start).SequenceEqual(original) && vertices.AsSpan().SequenceEqual(original),
            "the mesh's own vertices are unchanged, in the result and in the input");
        bool copies = true;
        for (int k = 0; k < count; k++)
        {
            copies &= result[start + k].Equals(vertices[sources[k]]);
        }

        checks.Check(copies, "every appended copy equals its source vertex, in draw order");
        checks.Check(sources.Distinct().Count() == sources.Length && sources.All(i => (uint)i < (uint)mesh.VertexCount),
            "no vertex is an emitter twice; every source is a mesh vertex");

        int[] few = SparkEmitters.Select(vertices, mesh, 10);
        checks.Check(few.Length == 10, "a smaller cap is respected");

        // Fewer vertices than the cap: all of them.
        PlasmaMeshData cube = PlasmaMeshBuilder.Build(TestShapes.Box(new Vector3(-1f), new Vector3(1f)).Positions, TestShapes.Box(new Vector3(-1f), new Vector3(1f)).Indices);
        PlasmaVertex[] cubeVertices = PlasmaVertexPacker.Pack(cube, null);
        int[] corners = SparkEmitters.Select(cubeVertices, cube);
        checks.Check(corners.Length == 8 && corners.OrderBy(i => i).SequenceEqual(Enumerable.Range(0, 8)),
            "a mesh with fewer vertices than the cap: every vertex is an emitter");

        // A vertex heavier than the sampling step is picked more than once and kept once.
        Vector3[] positions = new Vector3[400];
        Vector3[] normals = new Vector3[400];
        float[] sharpness = new float[400];
        float[] areas = new float[400];
        for (int i = 0; i < positions.Length; i++)
        {
            positions[i] = new Vector3(i * 0.01f, 0f, 0f);
            normals[i] = Vector3.UnitZ;
            areas[i] = i == 7 ? 1.0e4f : 1f;
        }

        var heavy = new PlasmaMeshData(positions, normals, sharpness, areas, []);
        int[] picked = SparkEmitters.Select(PlasmaVertexPacker.Pack(heavy, null), heavy);
        checks.Check(picked.Contains(7) && picked.Distinct().Count() == picked.Length && picked.Length < SparkEmitters.MaxCount,
            $"a dominant vertex is one emitter, so fewer than the cap remain ({picked.Length})");
    }

    private static void EmitterPreference(CheckRunner checks)
    {
        PlasmaMeshData sphere = Build(TestShapes.Sphere(2f, 60, 64));
        PlasmaVertex[] shaded = PlasmaVertexPacker.Pack(sphere, null);
        for (int i = 0; i < shaded.Length; i++)
        {
            if (sphere.Positions[i].X < 0f)
            {
                shaded[i].OpenPosX = shaded[i].OpenPosY = shaded[i].OpenPosZ = 0;
                shaded[i].OpenNegX = shaded[i].OpenNegY = shaded[i].OpenNegZ = 0;
            }
        }

        int[] chosen = SparkEmitters.Select(shaded, sphere);
        float shadowed = chosen.Count(i => sphere.Positions[i].X < 0f) / (float)chosen.Length;
        checks.Check(shadowed < 0.1f, $"a shadowed half gets few emitters ({shadowed:P0}; its weight is a twenty-first)");

        PlasmaVertex[] edged = PlasmaVertexPacker.Pack(sphere, null);
        for (int i = 0; i < edged.Length; i++)
        {
            edged[i].Sharpness = sphere.Positions[i].Z > 0f ? (byte)255 : (byte)0;
        }

        chosen = SparkEmitters.Select(edged, sphere);
        float sharp = chosen.Count(i => sphere.Positions[i].Z > 0f) / (float)chosen.Length;
        checks.Check(sharp > 0.75f, $"a sharp half gets most emitters ({sharp:P0}; its weight is five times)");
    }

    private static void StreamerRootSpread(CheckRunner checks)
    {
        // A long box of two triangles a face: 4 x 1 x 1 m, so 16 of its 18 square metres are on the four long faces.
        Mesh box = TestShapes.Box(new Vector3(-2f, -0.5f, -0.5f), new Vector3(2f, 0.5f, 0.5f));
        PlasmaMeshData mesh = PlasmaMeshBuilder.Build(box.Positions, box.Indices);
        PlasmaVertex[] packed = PlasmaVertexPacker.Pack(mesh, null);
        PlasmaVertex[] roots = StreamerRoots.Place(packed, mesh, out float spacing);
        checks.Check(roots.Length == StreamerRoots.MinCount, $"18 square metres get the least count, {StreamerRoots.MinCount} roots (got {roots.Length})");
        checks.Near(spacing, Math.Sqrt(18.0 / StreamerRoots.MinCount), 1e-4, "spacing is the root of the area per root");

        int onSurface = 0;
        int flat = 0;
        int ends = 0;
        foreach (PlasmaVertex root in roots)
        {
            Vector3 p = root.Position;
            Vector3 n = root.Normal;
            bool endFace = MathF.Abs(MathF.Abs(p.X) - 2f) < 1e-4f;
            bool sideFace = MathF.Abs(MathF.Abs(p.Y) - 0.5f) < 1e-4f || MathF.Abs(MathF.Abs(p.Z) - 0.5f) < 1e-4f;
            if ((endFace || sideFace) && MathF.Abs(p.X) <= 2.0001f && MathF.Abs(p.Y) <= 0.5001f && MathF.Abs(p.Z) <= 0.5001f) onSurface++;
            // The flat normal of the face, not the diagonal one of the box's corners.
            if (MathF.Abs(MathF.Abs(n.X) + MathF.Abs(n.Y) + MathF.Abs(n.Z) - 1f) < 1e-4f && Vector3.Dot(n, p) > 0f) flat++;
            if (MathF.Abs(n.X) > 0.5f) ends++;
        }

        checks.Check(onSurface == roots.Length, $"every root lies on a face of the box ({onSurface} of {roots.Length})");
        checks.Check(flat == roots.Length, $"every root carries its face's own outward normal ({flat} of {roots.Length})");
        checks.Check(ends >= 3 && ends <= 12, $"the two end faces, a ninth of the area, hold about a ninth of the roots ({ends} of {roots.Length})");

        // Spread: the first quarter of the list already covers every long face and both halves of the box.
        int quarter = roots.Length / 4;
        var faces = new HashSet<int>();
        int left = 0;
        for (int k = 0; k < quarter; k++)
        {
            Vector3 n = roots[k].Normal;
            faces.Add(MathF.Abs(n.Y) > 0.5f ? (n.Y > 0f ? 0 : 1) : MathF.Abs(n.Z) > 0.5f ? (n.Z > 0f ? 2 : 3) : 4);
            if (roots[k].Position.X < 0f) left++;
        }

        checks.Check(faces.Contains(0) && faces.Contains(1) && faces.Contains(2) && faces.Contains(3) && left >= quarter / 4 && left <= 3 * quarter / 4,
            $"the first {quarter} roots reach all four long faces and both halves ({left} on the -X half)");

        // A shut-in surface gets next to none: close one long face in every direction.
        PlasmaVertex[] shut = (PlasmaVertex[])packed.Clone();
        for (int i = 0; i < shut.Length; i++)
        {
            if (shut[i].Position.Y > 0f)
            {
                shut[i].OpenPosX = shut[i].OpenPosY = shut[i].OpenPosZ = 0;
                shut[i].OpenNegX = shut[i].OpenNegY = shut[i].OpenNegZ = 0;
            }
        }

        PlasmaVertex[] fewer = StreamerRoots.Place(shut, mesh, out _);
        int onShut = fewer.Count(root => root.Normal.Y > 0.5f);
        checks.Check(onShut <= 1, $"a face closed in every direction holds next to no roots ({onShut} of {fewer.Length})");
        int blended = fewer.Count(root => root.Normal.Y < -0.5f && root.OpenPosX == 255 && root.OpenNegZ == 255);
        checks.Check(blended == fewer.Count(root => root.Normal.Y < -0.5f), "a root's openness is that of its triangle's corners, blended");
    }

    private static void StreamerRootWalls(CheckRunner checks)
    {
        // A capsule's afterbody: 1.25 m wide at z = 0, tapering over 1.8 m to a flat end 0.6 m wide, so its wall
        // leans 20 degrees away from a flow along +Z. Refined, so there are vertices all along the wall.
        const float length = 1.8f;
        Mesh cone = TestShapes.Lathe([(0.0, 0.0), (1.25, 0.0), (0.6, length), (0.0, length)], 24);
        PlasmaMeshData mesh = PlasmaMeshBuilder.Build(cone.Positions, cone.Indices, new PlasmaMeshOptions { MaxEdgeLength = 0.25f });
        PlasmaVertex[] packed = PlasmaVertexPacker.Pack(mesh, null);
        PlasmaVertex[] roots = StreamerRoots.Place(packed, mesh, out float spacing, out int walled);

        // The mesh is centred on its bounds, so the end is where the vertices stop.
        float endZ = packed.Max(vertex => vertex.Position.Z);
        var wall = roots.Where(root => root.Normal.Z > 0.2f && root.Normal.Z < 0.5f).ToArray();
        var along = wall.Where(root => endZ - root.Position.Z > (StreamerRoots.CarriesOnFull + 0.1f) * spacing).ToArray();
        var atEnd = wall.Where(root => endZ - root.Position.Z < (StreamerRoots.CarriesOnFrom - 0.1f) * spacing).ToArray();
        var end = roots.Where(root => root.Normal.Z > 0.9f).ToArray();
        var front = roots.Where(root => root.Normal.Z < -0.9f).ToArray();
        checks.Check(wall.Length > 30 && along.Length > 15 && atEnd.Length > 0 && end.Length > 0 && front.Length > 5,
            $"roots on the wall ({wall.Length}: {along.Length} along it, {atEnd.Length} at its end), the end ({end.Length}) and the front ({front.Length})");
        checks.Check(along.All(root => root.OpenPosZ == 0),
            $"a root on the leaning wall is shut toward the flow the wall carries on in (most open {along.Max(root => root.OpenPosZ)} of 255)");
        checks.Check(atEnd.All(root => root.OpenPosZ == 255), "within half a spacing of the wall's end it sheds: the trailing edge");
        checks.Check(end.All(root => root.OpenPosZ == 255), "the flat end, a base, sheds");
        checks.Check(wall.All(root => root.OpenNegZ == 255) && front.All(root => root.OpenNegZ == 255 && root.OpenPosZ == 255),
            "nothing is shut toward a direction the surface faces away from, and the front face is a base for a flow the other way");
        int changed = roots.Count(root => root.OpenPosX != 255 || root.OpenNegX != 255 || root.OpenPosY != 255 || root.OpenNegY != 255
            || root.OpenPosZ != 255 || root.OpenNegZ != 255);
        checks.Check(walled == changed && walled >= along.Length && walled < roots.Length, $"{walled} of {roots.Length} roots are counted as shut");

        // A box: its faces lie along the axes or square to them, so it has sides and bases and no leaning wall.
        Mesh box = TestShapes.Box(new Vector3(-2f, -0.5f, -0.5f), new Vector3(2f, 0.5f, 0.5f));
        PlasmaMeshData boxMesh = PlasmaMeshBuilder.Build(box.Positions, box.Indices, new PlasmaMeshOptions { MaxEdgeLength = 0.25f });
        PlasmaVertex[] boxRoots = StreamerRoots.Place(PlasmaVertexPacker.Pack(boxMesh, null), boxMesh, out _, out int boxWalled);
        checks.Check(boxWalled == 0 && boxRoots.All(root => root.OpenPosX == 255 && root.OpenNegX == 255 && root.OpenPosY == 255
            && root.OpenNegY == 255 && root.OpenPosZ == 255 && root.OpenNegZ == 255), "a box has no leaning wall: nothing is shut");

        // A ball much larger than the spacing of its roots: its flank is such a wall, its rear cap a base.
        Mesh ball = TestShapes.Sphere(10f, 24, 48);
        PlasmaMeshData sphere = PlasmaMeshBuilder.Build(ball.Positions, ball.Indices);
        PlasmaVertex[] ballRoots = StreamerRoots.Place(PlasmaVertexPacker.Pack(sphere, null), sphere, out float ballSpacing, out _);
        var flank = ballRoots.Where(root => root.Normal.Z > 0.2f && root.Normal.Z < 0.45f).ToArray();
        var cap = ballRoots.Where(root => root.Normal.Z > 0.85f).ToArray();
        checks.Check(flank.Length > 20 && flank.All(root => root.OpenPosZ == 0),
            $"the flank of a 10 m ball with roots {ballSpacing:F2} m apart is shut ({flank.Length} roots, most open {flank.Max(root => root.OpenPosZ)})");
        checks.Check(cap.Length > 10 && cap.All(root => root.OpenPosZ == 255), $"its rear cap, a base, sheds ({cap.Length} roots)");

        // The openness the bake found is reduced, never raised: a root that was closed stays closed.
        PlasmaVertex[] closed = (PlasmaVertex[])packed.Clone();
        for (int i = 0; i < closed.Length; i++)
        {
            closed[i].OpenPosZ = 100;
        }

        PlasmaVertex[] dim = StreamerRoots.Place(closed, mesh, out _);
        checks.Check(dim.All(root => root.OpenPosZ <= 100) && dim.Any(root => root.OpenPosZ == 100) && dim.Any(root => root.OpenPosZ == 0),
            "the wall's share is taken off the baked openness");
    }

    private static void StreamerRootCount(CheckRunner checks)
    {
        // A sphere of radius 10 m has far more area than the most roots can cover at the target spacing.
        Mesh ball = TestShapes.Sphere(10f, 24, 48);
        PlasmaMeshData sphere = PlasmaMeshBuilder.Build(ball.Positions, ball.Indices);
        PlasmaVertex[] packed = PlasmaVertexPacker.Pack(sphere, null);
        PlasmaVertex[] roots = StreamerRoots.Place(packed, sphere, out float spacing);
        double area = sphere.VertexAreas.Sum(a => (double)a);
        checks.Check(roots.Length == StreamerRoots.MaxCount, $"{area:F0} square metres get the most count, {StreamerRoots.MaxCount} roots (got {roots.Length})");
        checks.Near(spacing, Math.Sqrt(area / StreamerRoots.MaxCount), 1e-3, $"spacing {spacing:F3} m is the root of the area per root");
        float worstRadius = roots.Max(root => MathF.Abs(root.Position.Length() - 10f));
        float worstNormal = roots.Min(root => Vector3.Dot(root.Normal, Vector3.Normalize(root.Position)));
        checks.Check(worstRadius < 0.12f && worstNormal > 0.98f, $"roots lie on the sphere's facets, facing out (radius off by {worstRadius:F3} m, cosine {worstNormal:F4})");
        int north = roots.Count(root => root.Position.Y > 0f);
        checks.Check(Math.Abs(north - roots.Length / 2) < roots.Length / 10, $"half the roots on either hemisphere ({north} of {roots.Length})");

        // In between, the count follows the area: a sphere of 4 m radius, 201 square metres.
        Mesh middle = TestShapes.Sphere(4f, 24, 48);
        PlasmaMeshData medium = PlasmaMeshBuilder.Build(middle.Positions, middle.Indices);
        PlasmaVertex[] mediumRoots = StreamerRoots.Place(PlasmaVertexPacker.Pack(medium, null), medium, out float mediumSpacing);
        checks.Check(mediumRoots.Length > 200 && mediumRoots.Length < 300 && MathF.Abs(mediumSpacing - StreamerRoots.TargetSpacing) < 0.02f,
            $"a 4 m sphere gets a root every {StreamerRoots.TargetSpacing} m ({mediumRoots.Length} roots, spacing {mediumSpacing:F3} m)");

        PlasmaVertex[] again = StreamerRoots.Place(PlasmaVertexPacker.Pack(sphere, null), sphere, out _);
        checks.Check(roots.AsSpan().SequenceEqual(again), "the same mesh gives the same roots in the same order");
        checks.Check(StreamerRoots.Place(packed, sphere, out _, 10).Length == 10 && StreamerRoots.Place(packed, sphere, out float none, 0).Length == 0 && none == 0f,
            "a cap of 10 gives 10 roots, a cap of 0 none and no spacing");

        // Appended after whatever follows the mesh's own vertices (the spark emitters).
        PlasmaVertex[] withEmitters = SparkEmitters.Append(packed, sphere, out int emitterStart, out int emitterCount);
        PlasmaVertex[] all = StreamerRoots.Append(withEmitters, sphere, out int start, out int count, out float appendedSpacing);
        checks.Check(start == emitterStart + emitterCount && count == roots.Length && all.Length == start + count && appendedSpacing == spacing,
            $"roots follow the {emitterCount} emitters: start {start}, count {count}");
        checks.Check(all.AsSpan(0, withEmitters.Length).SequenceEqual(withEmitters) && all.AsSpan(start).SequenceEqual(roots),
            "the vertices and emitters before them are unchanged, and the roots are the placed ones");

        // The bake appends both in one array: the bytes of the two appends one after the other.
        checks.Check(AppendedOnce(packed, sphere, out string sphereCounts), $"emitters and roots appended at once: the same bytes and counts ({sphereCounts})");
        Vector3[] line = [Vector3.Zero, Vector3.UnitX, Vector3.UnitX * 2f];
        var noArea = new PlasmaMeshData(line, [Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ], [0f, 0f, 0f], [1f, 1f, 1f], [0, 1, 2]);
        var noEmitters = new PlasmaMeshData(sphere.Positions, sphere.Normals, sphere.Sharpness, new float[sphere.VertexCount], sphere.Indices);
        var neither = new PlasmaMeshData(line, [Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ], [0f, 0f, 0f], [0f, 0f, 0f], [0, 1, 2]);
        bool noAreaSame = AppendedOnce(PlasmaVertexPacker.Pack(noArea, null), noArea, out string noAreaCounts);
        bool noEmittersSame = AppendedOnce(PlasmaVertexPacker.Pack(noEmitters, null), noEmitters, out string noEmitterCounts);
        bool neitherSame = AppendedOnce(PlasmaVertexPacker.Pack(neither, null), neither, out string neitherCounts);
        checks.Check(noAreaSame && noEmittersSame && neitherSame,
            $"and so with emitters and no roots ({noAreaCounts}), roots and no emitters ({noEmitterCounts}) and neither ({neitherCounts})");

        PlasmaMeshData empty = PlasmaMeshBuilder.Build([], []);
        PlasmaVertex[] nothing = PlasmaVertexPacker.Pack(empty, null);
        PlasmaVertex[] same = StreamerRoots.Append(nothing, empty, out start, out count, out appendedSpacing);
        checks.Check(ReferenceEquals(same, nothing) && start == 0 && count == 0 && appendedSpacing == 0f, "an empty mesh: no roots, array unchanged");

        Vector3[] positions = [Vector3.Zero, Vector3.UnitX, Vector3.UnitX * 2f];
        Vector3[] normals = [Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ];
        var sliver = new PlasmaMeshData(positions, normals, [0f, 0f, 0f], [0f, 0f, 0f], [0, 1, 2]);
        PlasmaVertex[] sliverVertices = PlasmaVertexPacker.Pack(sliver, null);
        same = StreamerRoots.Append(sliverVertices, sliver, out start, out count, out _);
        checks.Check(ReferenceEquals(same, sliverVertices) && start == 3 && count == 0, "a mesh with no area: no roots, array unchanged");

        bool threw = false;
        try
        {
            StreamerRoots.Place(packed.AsSpan(1), sphere, out _);
        }
        catch (ArgumentException)
        {
            threw = true;
        }

        checks.Check(threw, "fewer vertices than the mesh has are rejected");
    }

    private static void EmitterDegenerate(CheckRunner checks)
    {
        PlasmaMeshData empty = PlasmaMeshBuilder.Build([], []);
        PlasmaVertex[] none = PlasmaVertexPacker.Pack(empty, null);
        PlasmaVertex[] same = SparkEmitters.Append(none, empty, out int start, out int count);
        checks.Check(ReferenceEquals(same, none) && start == 0 && count == 0, "an empty mesh: no emitters, array unchanged");

        Vector3[] positions = [Vector3.Zero, Vector3.UnitX, Vector3.UnitY];
        Vector3[] normals = [Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ];
        var flat = new PlasmaMeshData(positions, normals, [0f, 0f, 0f], [0f, -1f, float.NaN], [0, 1, 2]);
        PlasmaVertex[] vertices = PlasmaVertexPacker.Pack(flat, null);
        same = SparkEmitters.Append(vertices, flat, out start, out count);
        checks.Check(ReferenceEquals(same, vertices) && start == 3 && count == 0, "zero total weight (zero, negative, NaN areas): no emitters, array unchanged");

        var one = new PlasmaMeshData(positions, normals, [0f, 0f, 0f], [0f, 2f, float.PositiveInfinity], [0, 1, 2]);
        int[] only = SparkEmitters.Select(PlasmaVertexPacker.Pack(one, null), one);
        checks.Check(only.SequenceEqual([1]), "only vertices of positive, finite weight become emitters");
        checks.Check(SparkEmitters.Select(vertices, flat, 0).Length == 0, "a cap of 0 gives no emitters");

        bool threw = false;
        try
        {
            SparkEmitters.Append(vertices.AsSpan(1).ToArray(), flat, out _, out _);
        }
        catch (ArgumentException)
        {
            threw = true;
        }

        checks.Check(threw, "vertices not packed from the mesh (count mismatch) are rejected");
    }

    /// <summary>
    /// <see cref="StreamerRoots.Append(PlasmaVertex[], ReadOnlySpan{int}, PlasmaMeshData, out int, out int, out float, out int)"/>
    /// against <see cref="SparkEmitters.Append"/> followed by the other append: the same bytes, counts and spacing, and
    /// the input itself back when the two give it back.
    /// </summary>
    private static bool AppendedOnce(PlasmaVertex[] packed, PlasmaMeshData mesh, out string counts)
    {
        PlasmaVertex[] withEmitters = SparkEmitters.Append(packed, mesh, out int emitterStart, out int emitterCount);
        PlasmaVertex[] twice = StreamerRoots.Append(withEmitters, mesh, out int start, out int count, out float spacing, out int walled);
        int[] emitters = SparkEmitters.Select(packed, mesh);
        PlasmaVertex[] once = StreamerRoots.Append(packed, emitters, mesh, out int onceStart, out int onceCount, out float onceSpacing, out int onceWalled);
        counts = $"{emitterCount} emitters, {count} roots";
        return SameBytes(once, twice) && emitterStart == packed.Length && emitters.Length == emitterCount && onceStart == start
            && onceCount == count && onceSpacing == spacing && onceWalled == walled && ReferenceEquals(once, packed) == ReferenceEquals(twice, packed);
    }

    /// <summary>
    /// <see cref="StreamerRoots.ShutWalls"/>, which passes over runs of triangles whose joint box misses a root's cube,
    /// against <see cref="OriginalStreamerRoots.ShutWalls"/>, which tests every triangle: on the same roots they must
    /// leave the same bytes and count the same roots. The roots are those <see cref="StreamerRoots.Place"/> gives
    /// (already shut once, which is input like any other), the hull's own vertices, points scattered in and around
    /// its bounds with random normals and openness, and points that are not finite, each at the spacing the roots
    /// were placed at and at a smaller and a larger one.
    /// </summary>
    private static void StreamerWallSearch(CheckRunner checks)
    {
        var cases = new List<(string Name, PlasmaMeshData Mesh, PlasmaVertex[] Packed)>();
        void Add(string name, PlasmaMeshData mesh) => cases.Add((name, mesh, PlasmaVertexPacker.Pack(mesh, FlowExposureBaker.Bake(mesh, 48))));
        PlasmaMeshData Refined(Mesh shape, float edge) => PlasmaMeshBuilder.Build(shape.Positions, shape.Indices, new PlasmaMeshOptions { MaxEdgeLength = edge });

        // The shapes of the other streamer checks.
        Mesh longBox = TestShapes.Box(new Vector3(-2f, -0.5f, -0.5f), new Vector3(2f, 0.5f, 0.5f));
        Add("long box", Build(longBox));
        Add("long box refined to 0.25 m", Refined(longBox, 0.25f));
        Add("afterbody refined to 0.25 m", Refined(TestShapes.Lathe([(0.0, 0.0), (1.25, 0.0), (0.6, 1.8), (0.0, 1.8)], 24), 0.25f));
        Add("10 m ball", Build(TestShapes.Sphere(10f, 24, 48)));
        Add("4 m ball", Build(TestShapes.Sphere(4f, 24, 48)));

        // The large shapes.
        var finned = TestShapes.FinnedStage();
        Add("finned stage refined to 0.8 m", PlasmaMeshBuilder.Build(finned.Positions, finned.SolidIndices, finned.SheetIndices,
            new PlasmaMeshOptions { MaxEdgeLength = 0.8f }));
        Add("subdivided 10 m sphere", Build(TestShapes.Subdivide(TestShapes.Sphere(10f, 32, 80), 1)));
        Add("shielded stack", Build(TestShapes.ShieldedStack()));
        Add("glider", Build(TestShapes.Glider()));
        Add("capsule", Build(TestShapes.Capsule()));

        // Odd input: triangles with no area, a mesh in one plane (with no extent across it), one leaning in a plane,
        // and hulls with a vertex that is not finite, which Place lets through to the wall search.
        PlasmaMeshData box = Refined(longBox, 0.25f);
        int v = box.VertexCount;
        Vector3 middle = (box.Positions[0] + box.Positions[1]) * 0.5f;
        var degenerate = new PlasmaMeshData([.. box.Positions, middle], [.. box.Normals, box.Normals[0]], [.. box.Sharpness, 0f],
            [.. box.VertexAreas, 0f], [.. box.Indices, 0, v, 1, 2, 2, 3, 4, 4, 4]);
        Add("box with triangles of no area", degenerate);
        Add("flat plane", Build(TestShapes.Subdivide(TestShapes.Quad(new Vector3(-3f, -3f, 0f), new Vector3(6f, 0f, 0f), new Vector3(0f, 6f, 0f)), 4)));
        Add("leaning plane", Build(TestShapes.Subdivide(TestShapes.Quad(new Vector3(-3f, -3f, 0f), new Vector3(6f, 0f, 0f), new Vector3(0f, 5.7f, 1.85f)), 4)));
        Add("sliver of no area", new PlasmaMeshData([Vector3.Zero, Vector3.UnitX, Vector3.UnitX * 2f], [Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ],
            [0f, 0f, 0f], [1f, 1f, 1f], [0, 1, 2]));
        PlasmaMeshData capsule = Build(TestShapes.Capsule());
        foreach (float bad in new[] { float.NaN, float.PositiveInfinity })
        {
            PlasmaVertex[] packed = PlasmaVertexPacker.Pack(capsule, FlowExposureBaker.Bake(capsule, 48));
            packed[capsule.VertexCount / 2].Position = new Vector3(bad, 0.5f, 0.5f);
            packed[capsule.VertexCount / 3].Position = new Vector3(bad);
            cases.Add(($"capsule with vertices at {(float.IsNaN(bad) ? "NaN" : "infinity")}", capsule, packed));
        }

        var rng = new Rng(29);
        foreach ((string name, PlasmaMeshData mesh, PlasmaVertex[] packed) in cases)
        {
            ReadOnlySpan<PlasmaVertex> hull = packed.AsSpan(0, mesh.VertexCount);
            PlasmaVertex[] placed = StreamerRoots.Place(packed, mesh, out float spacing);
            if (!(spacing > 0f))
            {
                spacing = 0.5f;
            }

            int stride = mesh.VertexCount / 600 + 1;
            var own = new List<PlasmaVertex>();
            for (int i = 0; i < mesh.VertexCount; i += stride) own.Add(packed[i]);

            Vector3 extent = mesh.BoundsMax - mesh.BoundsMin;
            var scattered = new PlasmaVertex[200];
            for (int i = 0; i < scattered.Length; i++)
            {
                Vector3 unit = new(rng.Next(), rng.Next(), rng.Next());
                scattered[i] = new PlasmaVertex
                {
                    Position = mesh.BoundsMin - mesh.Center - 0.2f * extent + 1.4f * extent * unit,
                    Normal = rng.OnSphere(),
                    OpenPosX = (byte)(rng.Next() * 256f), OpenPosY = (byte)(rng.Next() * 256f), OpenPosZ = (byte)(rng.Next() * 256f),
                    OpenNegX = (byte)(rng.Next() * 256f), OpenNegY = (byte)(rng.Next() * 256f), OpenNegZ = 255, ShellShape = 255,
                };
            }

            Vector3 leaning = Vector3.Normalize(new Vector3(0.95f, 0.1f, 0.3f));
            PlasmaVertex[] unbounded =
            [
                new() { Position = new Vector3(float.NaN), Normal = leaning, OpenPosZ = 255, OpenNegX = 255 },
                new() { Position = new Vector3(float.PositiveInfinity, 0f, 0f), Normal = leaning, OpenPosZ = 255, OpenNegX = 255 },
                new() { Position = new Vector3(0f, float.NegativeInfinity, 0f), Normal = leaning, OpenPosZ = 255, OpenNegX = 255 },
                new() { Position = new Vector3(0f, 0f, float.NaN), Normal = leaning, OpenPosZ = 255, OpenNegX = 255 },
            ];

            bool same = true;
            int tested = 0, shut = 0;
            foreach ((PlasmaVertex[] roots, bool everySpacing) in new[] { (placed, true), (own.ToArray(), false), (scattered, true), (unbounded, false) })
            {
                foreach (float scale in everySpacing ? new[] { 1f, 0.4f, 2.5f } : [1f])
                {
                    PlasmaVertex[] searched = (PlasmaVertex[])roots.Clone(), scanned = (PlasmaVertex[])roots.Clone();
                    int searchedCount = StreamerRoots.ShutWalls(searched, hull, mesh.Indices, spacing * scale);
                    int scannedCount = OriginalStreamerRoots.ShutWalls(scanned, hull, mesh.Indices, spacing * scale);
                    same &= SameBytes(searched, scanned) && searchedCount == scannedCount;
                    tested += roots.Length;
                    shut += scannedCount;
                }
            }

            checks.Check(same, $"{name}: {mesh.TriangleCount} triangles, {tested} roots, {shut} shut; the same bytes and count as a test of every triangle");
        }
    }

    /// <summary>
    /// <see cref="FlowFootprintCalculator.Compute"/> against the routine it replaced
    /// (<see cref="OriginalFlowFootprintCalculator"/>): every number of the footprint the same to the bit. The flows
    /// lie along the axes, between them, a hair off them and at random, with the baked exposure and without it; the
    /// shapes have a sheltered side on a slant, parts in each other's lee, sheets, triangles of no area and vertices
    /// that are not finite.
    /// </summary>
    private static void FootprintReference(CheckRunner checks)
    {
        var finned = TestShapes.FinnedStage();
        PlasmaMeshData capsule = Build(TestShapes.Capsule());
        var shapes = new List<(string Name, PlasmaMeshData Mesh)>
        {
            ("finned stage refined to 0.8 m", PlasmaMeshBuilder.Build(finned.Positions, finned.SolidIndices, finned.SheetIndices,
                new PlasmaMeshOptions { MaxEdgeLength = 0.8f })),
            ("subdivided 10 m sphere", Build(TestShapes.Subdivide(TestShapes.Sphere(10f, 32, 80), 1))),
            ("shielded stack", Build(TestShapes.ShieldedStack())),
            ("glider", Build(TestShapes.Glider())),
            ("capsule", capsule),
            ("bar", Build(TestShapes.Box(new Vector3(-0.5f, -1f, -3f), new Vector3(0.5f, 1f, 3f)))),
            ("flat plane", Build(TestShapes.Subdivide(TestShapes.Quad(new Vector3(-3f, -3f, 0f), new Vector3(6f, 0f, 0f), new Vector3(0f, 6f, 0f)), 4))),
            ("sliver of no area", new PlasmaMeshData([Vector3.Zero, Vector3.UnitX, Vector3.UnitX * 2f], [Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ],
                [0f, 0f, 0f], [1f, 1f, 1f], [0, 1, 2])),
        };
        foreach (float bad in new[] { float.NaN, float.PositiveInfinity })
        {
            Vector3[] positions = (Vector3[])capsule.Positions.Clone(), normals = (Vector3[])capsule.Normals.Clone();
            positions[capsule.VertexCount / 2] = new Vector3(bad, 0.5f, 0.5f);
            positions[capsule.VertexCount / 3] = new Vector3(bad);
            normals[capsule.VertexCount / 5] = new Vector3(0f, bad, 0f);
            shapes.Add(($"capsule with vertices at {(float.IsNaN(bad) ? "NaN" : "infinity")}",
                new PlasmaMeshData(positions, normals, capsule.Sharpness, capsule.VertexAreas, capsule.Indices)));
        }

        var rng = new Rng(41);
        foreach ((string name, PlasmaMeshData mesh) in shapes)
        {
            FlowExposure exposure = FlowExposureBaker.Bake(mesh, 48);
            var flows = new List<Vector3>
            {
                Vector3.UnitX, -Vector3.UnitX, Vector3.UnitY, -Vector3.UnitY, Vector3.UnitZ, -Vector3.UnitZ, Vector3.Zero,
                new(float.NaN, 1f, 0f), new(0f, 0f, -7f), new(1f, 1f, 1f), new(-1f, 1f, 0f), new(1f, 1.0e-20f, 0f), new(0f, -1.0e-7f, 1f),
                new(1.0e-4f, 1f, -1.0e-4f),
            };
            for (int i = 0; i < 200; i++)
            {
                flows.Add(rng.OnSphere());
            }

            bool same = true;
            foreach (Vector3 flow in flows)
            {
                foreach (FlowExposure? open in new[] { null, exposure })
                {
                    FlowFootprint kept = FlowFootprintCalculator.Compute(mesh, flow, open);
                    FlowFootprint separate = OriginalFlowFootprintCalculator.Compute(mesh, flow, open);
                    same &= SameBytes([kept], [separate]);
                }
            }

            checks.Check(same, $"{name}: {mesh.VertexCount} vertices, {flows.Count} flows with the exposure and without; every number the same to the bit");
        }

        // What a craft of many parts pays each time it has turned half a degree to the flow.
        PlasmaMeshData large = Build(TestShapes.Subdivide(TestShapes.Sphere(10f, 32, 80), 2));
        FlowExposure largeExposure = FlowExposureBaker.Bake(large, 48);
        var turns = new Vector3[64];
        for (int i = 0; i < turns.Length; i++)
        {
            turns[i] = rng.OnSphere();
        }

        double Each(Func<Vector3, FlowFootprint> compute) => Median(() =>
        {
            float sum = 0f;
            foreach (Vector3 flow in turns)
            {
                sum += compute(flow).FrontalArea;
            }

            return sum;
        }, 15) / turns.Length;
        double keptTime = Each(flow => FlowFootprintCalculator.Compute(large, flow, largeExposure));
        double separateTime = Each(flow => OriginalFlowFootprintCalculator.Compute(large, flow, largeExposure));
        checks.Info($"footprint of {large.VertexCount} vertices: {keptTime:F3} ms, the routine it replaced {separateTime:F3} ms");
    }

    /// <summary>
    /// <see cref="PlasmaMeshBuilder.Refine"/> and <see cref="PlasmaMeshBuilder.Round"/> against the routines they replaced
    /// (<see cref="OriginalPlasmaMeshBuilder"/>), on the mesh a build hands them: the mesh built with neither, since
    /// everything before them does not depend on either option. Then the whole build against what the replaced
    /// routines make of it: its positions, triangles and the normals of those. Its sharpness, vertex areas and bounds
    /// follow from these by code neither change touches.
    /// </summary>
    private static void BuilderReferences(CheckRunner checks)
    {
        var finned = TestShapes.FinnedStage();
        Mesh stage = TestShapes.Stage();
        Mesh bigCube = TestShapes.Box(new Vector3(-6f), new Vector3(6f));
        Mesh middleCube = TestShapes.Box(new Vector3(-0.8f), new Vector3(0.8f));
        Mesh longBox = TestShapes.Box(new Vector3(-0.5f, -1f, -3f), new Vector3(0.5f, 1f, 3f));
        Mesh stack = TestShapes.ShieldedStack();
        Mesh glider = TestShapes.Glider();
        Mesh capsule = TestShapes.Capsule();
        Mesh sheet = TestShapes.Subdivide(TestShapes.Quad(new Vector3(-1f, -1f, 0f), new Vector3(2f, 0f, 0f), new Vector3(0f, 2f, 0f)), 3);
        var crossParts = new List<Mesh>
        {
            TestShapes.Box(new Vector3(-40f, -2f, -2f), new Vector3(40f, 2f, 2f)),
            TestShapes.Box(new Vector3(-2f, -2f, -42f), new Vector3(2f, 2f, -2f)),
            TestShapes.Box(new Vector3(-1f, -15f, -1f), new Vector3(1f, 15f, 1f)),
        };
        Mesh cross = TestShapes.Merge(crossParts.ToArray());
        var none = Array.Empty<int>();
        var cases = new (string Name, Vector3[] Positions, int[] Solid, int[] Sheet, PlasmaMeshOptions Options)[]
        {
            ("finned stage, 0.8 m", finned.Positions, finned.SolidIndices, finned.SheetIndices, new PlasmaMeshOptions { MaxEdgeLength = 0.8f }),
            ("finned stage, 0.8 m, rounded", finned.Positions, finned.SolidIndices, finned.SheetIndices,
                new PlasmaMeshOptions { MaxEdgeLength = 0.8f, RoundFromPanel = 0.05f }),
            ("finned stage, 0.4 m, partly rounded", finned.Positions, finned.SolidIndices, finned.SheetIndices,
                new PlasmaMeshOptions { MaxEdgeLength = 0.4f, RoundFromPanel = 0.5f, RoundFullPanel = 4f }),
            ("stage, 0.5 m", stage.Positions, stage.Indices, none, new PlasmaMeshOptions { MaxEdgeLength = 0.5f }),
            ("12 m cube, 1 m, rounded", bigCube.Positions, bigCube.Indices, none,
                new PlasmaMeshOptions { MaxEdgeLength = 1f, RoundFromPanel = 1f, RoundFullPanel = 2.5f }),
            ("12 m cube, rounded without refinement", bigCube.Positions, bigCube.Indices, none, new PlasmaMeshOptions { RoundFromPanel = 1f }),
            ("1.6 m cube, 0.25 m, partly rounded", middleCube.Positions, middleCube.Indices, none,
                new PlasmaMeshOptions { MaxEdgeLength = 0.25f, RoundFromPanel = 1f, RoundFullPanel = 2.5f }),
            ("bar, 0.1 m, stopped at 5000 triangles", longBox.Positions, longBox.Indices, none, new PlasmaMeshOptions { MaxEdgeLength = 0.1f, MaxTriangles = 5000 }),
            ("shielded stack, 0.25 m", stack.Positions, stack.Indices, none, new PlasmaMeshOptions { MaxEdgeLength = 0.25f }),
            ("glider, 0.5 m, rounded", glider.Positions, glider.Indices, none, new PlasmaMeshOptions { MaxEdgeLength = 0.5f, RoundFromPanel = 0.05f }),
            ("capsule, 0.3 m", capsule.Positions, capsule.Indices, none, new PlasmaMeshOptions { MaxEdgeLength = 0.3f }),
            ("sheet slab, 0.3 m", sheet.Positions, none, sheet.Indices, new PlasmaMeshOptions { MaxEdgeLength = 0.3f }),
            ("cross, options for its bounds", cross.Positions, cross.Indices, none,
                PlasmaMeshOptions.ForBounds(new Vector3(-40f, -15f, -42f), new Vector3(40f, 15f, 2f))),
        };

        foreach ((string name, Vector3[] positions, int[] solid, int[] sheetIndices, PlasmaMeshOptions options) in cases)
        {
            PlasmaMeshData built = PlasmaMeshBuilder.Build(positions, solid, sheetIndices, options);
            PlasmaMeshData coarse = PlasmaMeshBuilder.Build(positions, solid, sheetIndices, options with { MaxEdgeLength = 0f, RoundFromPanel = 0f });
            Vector3[] oldPositions = (Vector3[])coarse.Positions.Clone(), newPositions = (Vector3[])coarse.Positions.Clone();
            int[] oldIndices = (int[])coarse.Indices.Clone(), newIndices = (int[])coarse.Indices.Clone();
            bool refined = options.MaxEdgeLength > 0f;
            if (refined)
            {
                OriginalPlasmaMeshBuilder.Refine(ref oldPositions, ref oldIndices, options.MaxEdgeLength, options.MaxTriangles);
                PlasmaMeshBuilder.Refine(ref newPositions, ref newIndices, options.MaxEdgeLength, options.MaxTriangles);
            }

            bool refineSame = SameBytes(oldPositions, newPositions) && SameBytes(oldIndices, newIndices);
            bool rounded = built.Rounding > 0f;
            if (rounded)
            {
                OriginalPlasmaMeshBuilder.Round(oldPositions, oldIndices, built.Rounding, options.RoundPasses);
                PlasmaMeshBuilder.Round(newPositions, newIndices, built.Rounding, options.RoundPasses);
            }

            bool roundSame = SameBytes(oldPositions, newPositions);
            bool whole = SameBytes(built.Positions, oldPositions) && SameBytes(built.Indices, oldIndices)
                && SameBytes(built.Normals, MeshMath.AngleWeightedNormals(oldPositions, oldIndices));
            string what = refined && rounded ? "refinement and rounding" : refined ? "refinement" : "rounding";
            checks.Check(refined || rounded, $"{name}: refined or rounded at all");
            checks.Check(refineSame && roundSame && whole,
                $"{name}: {built.VertexCount} vertices / {built.TriangleCount} triangles, rounding {built.Rounding:F2}; {what} and the whole build give the bytes the replaced routines gave");
        }
    }

    // ------------------------------------------------------------------ timing

    private static void Timing(CheckRunner checks)
    {
        Mesh warm = TestShapes.Sphere(1f, 12, 24);
        FlowExposureBaker.Bake(PlasmaMeshBuilder.Build(warm.Positions, warm.Indices, new PlasmaMeshOptions { MaxEdgeLength = 0.3f }));

        Mesh sphere = TestShapes.Sphere(1f, 101, 100);
        Mesh soup = TestShapes.Unindex(sphere);
        double buildIndexed = Median(() => PlasmaMeshBuilder.Build(sphere.Positions, sphere.Indices));
        double buildSoup = Median(() => PlasmaMeshBuilder.Build(soup.Positions, soup.Indices));
        PlasmaMeshData mesh = PlasmaMeshBuilder.Build(sphere.Positions, sphere.Indices);
        double bake = Median(() => FlowExposureBaker.Bake(mesh, 96));
        checks.Info($"{mesh.TriangleCount} triangles: Build indexed {buildIndexed:F2} ms, Build soup ({soup.Positions.Length} vertices) {buildSoup:F2} ms, Bake(96) {bake:F2} ms");
        checks.Check(buildIndexed < 200.0 && buildSoup < 200.0, "Build of ~20k triangles within 10x the 20 ms target");
        checks.Check(bake < 400.0, "Bake(96) of ~20k triangles within 10x the 40 ms target");

        var finned = TestShapes.FinnedStage();
        var refine = new PlasmaMeshOptions { MaxEdgeLength = 0.8f };
        double refinedBuild = Median(() => PlasmaMeshBuilder.Build(finned.Positions, finned.SolidIndices, finned.SheetIndices, refine));
        PlasmaMeshData refinedMesh = PlasmaMeshBuilder.Build(finned.Positions, finned.SolidIndices, finned.SheetIndices, refine);
        double refinedBake = Median(() => FlowExposureBaker.Bake(refinedMesh, 96));
        checks.Info($"finned stage, refined to 0.8 m: {refinedMesh.VertexCount} vertices / {refinedMesh.TriangleCount} triangles, Build {refinedBuild:F2} ms, Bake(96) {refinedBake:F2} ms");
        checks.Check(refinedBuild < 200.0 && refinedBake < 400.0, "refined finned stage within 10x the targets");
        var rounded = refine with { RoundFromPanel = 0.05f };
        double roundedBuild = Median(() => PlasmaMeshBuilder.Build(finned.Positions, finned.SolidIndices, finned.SheetIndices, rounded));
        checks.Info($"finned stage, refined to 0.8 m and rounded: Build {roundedBuild:F2} ms");

        // Streamer roots on the two largest shapes; most of the time is in sampling the hull near the roots on walls.
        PlasmaVertex[] finnedVertices = PlasmaVertexPacker.Pack(refinedMesh, FlowExposureBaker.Bake(refinedMesh, 96));
        PlasmaMeshData ball = Build(TestShapes.Subdivide(TestShapes.Sphere(10f, 32, 80), 1));
        PlasmaVertex[] ballVertices = PlasmaVertexPacker.Pack(ball, FlowExposureBaker.Bake(ball, 96));
        double finnedRoots = Median(() => StreamerRoots.Place(finnedVertices, refinedMesh, out _));
        double ballRoots = Median(() => StreamerRoots.Place(ballVertices, ball, out _));
        checks.Info($"StreamerRoots.Place: finned stage refined to 0.8 m {finnedRoots:F2} ms, subdivided 10 m sphere ({ball.VertexCount} vertices / {ball.TriangleCount} triangles) {ballRoots:F2} ms");
        foreach ((string name, PlasmaMeshData shape, PlasmaVertex[] vertices) in new[] { ("finned stage", refinedMesh, finnedVertices), ("sphere", ball, ballVertices) })
        {
            PlasmaVertex[] roots = StreamerRoots.Place(vertices, shape, out float spacing);
            double searched = Median(() => StreamerRoots.ShutWalls((PlasmaVertex[])roots.Clone(), vertices.AsSpan(0, shape.VertexCount), shape.Indices, spacing));
            double scanned = Median(() => OriginalStreamerRoots.ShutWalls((PlasmaVertex[])roots.Clone(), vertices.AsSpan(0, shape.VertexCount), shape.Indices, spacing));
            checks.Info($"{name}: ShutWalls on {roots.Length} roots {searched:F2} ms, the test of every triangle it replaced {scanned:F2} ms");
        }
    }

    // ------------------------------------------------------------------ helpers

    private static PlasmaMeshData Build(Mesh mesh) => PlasmaMeshBuilder.Build(mesh.Positions, mesh.Indices);

    private static double Median(Func<object> action, int runs = 7)
    {
        var times = new double[runs];
        for (int i = 0; i < runs; i++)
        {
            long start = Stopwatch.GetTimestamp();
            GC.KeepAlive(action());
            times[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }

        Array.Sort(times);
        return times[runs / 2];
    }

    /// <summary>Equal to the byte, so a NaN equals the same NaN and 0 differs from -0.</summary>
    private static bool SameBytes<T>(T[] a, T[] b) where T : unmanaged =>
        MemoryMarshal.AsBytes(a.AsSpan()).SequenceEqual(MemoryMarshal.AsBytes(b.AsSpan()));

    private static int Offset(string field) => (int)Marshal.OffsetOf<PlasmaVertex>(field);

    private static float Component(Vector3 v, int axis) => axis == 0 ? v.X : axis == 1 ? v.Y : v.Z;

    private static void Range(PlasmaMeshData mesh, byte[] values, int axis, Func<Vector3, Vector3, bool> select,
        out float min, out float max, out int count)
    {
        min = 1f;
        max = 0f;
        count = 0;
        for (int i = 0; i < mesh.VertexCount; i++)
        {
            if (!select(mesh.Positions[i], mesh.Normals[i]))
            {
                continue;
            }

            float value = values[3 * i + axis] / 255f;
            min = MathF.Min(min, value);
            max = MathF.Max(max, value);
            count++;
        }
    }

    private static bool AllUnit(Vector3[] normals) => normals.All(n => MathF.Abs(n.Length() - 1f) < 1e-5f);

    private static float MinRadialDot(PlasmaMeshData mesh, Func<Vector3, Vector3> center)
    {
        float worst = 1f;
        for (int i = 0; i < mesh.VertexCount; i++)
        {
            Vector3 p = mesh.Positions[i];
            worst = MathF.Min(worst, Vector3.Dot(mesh.Normals[i], Vector3.Normalize(p - center(p))));
        }

        return worst;
    }

    private static float MaxRadialDot(PlasmaMeshData mesh, Func<Vector3, Vector3> center)
    {
        float worst = -1f;
        for (int i = 0; i < mesh.VertexCount; i++)
        {
            Vector3 p = mesh.Positions[i];
            worst = MathF.Max(worst, Vector3.Dot(mesh.Normals[i], Vector3.Normalize(p - center(p))));
        }

        return worst;
    }

    /// <summary>Every undirected edge used by exactly two triangles, each directed edge exactly once.</summary>
    private static bool IsClosed(PlasmaMeshData mesh)
    {
        var undirected = new Dictionary<(int, int), int>();
        var directed = new HashSet<(int, int)>();
        int[] idx = mesh.Indices;
        for (int t = 0; t < idx.Length; t += 3)
        {
            for (int k = 0; k < 3; k++)
            {
                int a = idx[t + k], b = idx[t + (k + 1) % 3];
                if (!directed.Add((a, b)))
                {
                    return false;
                }

                (int, int) key = a < b ? (a, b) : (b, a);
                undirected[key] = undirected.GetValueOrDefault(key) + 1;
            }
        }

        return idx.Length > 0 && undirected.Values.All(count => count == 2);
    }

    private static double SignedVolume(PlasmaMeshData mesh)
    {
        double sum = 0.0;
        int[] idx = mesh.Indices;
        for (int t = 0; t < idx.Length; t += 3)
        {
            Vector3 a = mesh.Positions[idx[t]], b = mesh.Positions[idx[t + 1]], c = mesh.Positions[idx[t + 2]];
            sum += Vector3.Dot(a, Vector3.Cross(b, c));
        }

        return sum / 6.0;
    }

    private static float LongestEdge(PlasmaMeshData mesh)
    {
        float longest = 0f;
        int[] idx = mesh.Indices;
        for (int t = 0; t < idx.Length; t += 3)
        {
            for (int k = 0; k < 3; k++)
            {
                longest = MathF.Max(longest, Vector3.Distance(mesh.Positions[idx[t + k]], mesh.Positions[idx[t + (k + 1) % 3]]));
            }
        }

        return longest;
    }

    /// <summary>Slab of a sheet in the z = 0 plane: face normals are +Z above and -Z below.</summary>
    private static bool FaceNormalsOpposite(PlasmaMeshData mesh)
    {
        int front = 0, back = 0;
        int[] idx = mesh.Indices;
        for (int t = 0; t < idx.Length; t += 3)
        {
            Vector3 a = mesh.Positions[idx[t]], b = mesh.Positions[idx[t + 1]], c = mesh.Positions[idx[t + 2]];
            Vector3 n = Vector3.Normalize(Vector3.Cross(b - a, c - a));
            if (a.Z > 0f && b.Z > 0f && c.Z > 0f) front += n.Z > 0.99999f ? 1 : -1000;
            if (a.Z < 0f && b.Z < 0f && c.Z < 0f) back += n.Z < -0.99999f ? 1 : -1000;
        }

        return front > 0 && back > 0;
    }

    /// <summary>Small deterministic generator (xorshift32) so checks are reproducible across runtimes.</summary>
    private sealed class Rng(uint seed)
    {
        private uint state = seed == 0 ? 1u : seed;

        public float Next()
        {
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            return (state >> 8) * (1f / 16777216f);
        }

        /// <summary>Uniform in [-h, h]^3.</summary>
        public Vector3 InCube(float half) => new((Next() * 2f - 1f) * half, (Next() * 2f - 1f) * half, (Next() * 2f - 1f) * half);

        public Vector3 OnSphere()
        {
            while (true)
            {
                Vector3 v = InCube(1f);
                float lengthSq = v.LengthSquared();
                if (lengthSq > 1e-4f && lengthSq <= 1f)
                {
                    return v / MathF.Sqrt(lengthSq);
                }
            }
        }
    }

    /// <summary>A disc of glass as a fan of triangles about <paramref name="center"/> in the plane of
    /// <paramref name="u"/> and <paramref name="v"/>, semi-axes <paramref name="a"/> and <paramref name="b"/>.</summary>
    private static void AddDisc(List<Vector3> triangles, Vector3 center, Vector3 u, Vector3 v, float a, float b, int segments, bool flip = false)
    {
        for (int i = 0; i < segments; i++)
        {
            float t0 = 2f * MathF.PI * i / segments, t1 = 2f * MathF.PI * (i + 1) / segments;
            Vector3 p0 = center + u * (a * MathF.Cos(t0)) + v * (b * MathF.Sin(t0));
            Vector3 p1 = center + u * (a * MathF.Cos(t1)) + v * (b * MathF.Sin(t1));
            triangles.Add(center);
            triangles.Add(flip ? p1 : p0);
            triangles.Add(flip ? p0 : p1);
        }
    }

    private static void Windows(CheckRunner checks)
    {
        // Two windows in one mesh, as a capsule's glass part holds them: a round one with an inner pane 2 cm behind
        // its outer one (wound the other way), and an oval one tilted 30 degrees, 0.9 m from it.
        var glass = new List<Vector3>();
        Vector3 roundAt = new(0.1f, 0.45f, -0.6f);
        AddDisc(glass, roundAt, Vector3.UnitX, Vector3.UnitY, 0.25f, 0.25f, 64);
        AddDisc(glass, roundAt + new Vector3(0f, 0f, 0.02f), Vector3.UnitX, Vector3.UnitY, 0.25f, 0.25f, 64, flip: true);
        Vector3 ovalAt = new(0.1f, -0.45f, -0.6f);
        Vector3 tiltU = Vector3.Normalize(new Vector3(1f, 0f, MathF.Tan(MathF.PI / 6f)));
        AddDisc(glass, ovalAt, tiltU, Vector3.UnitY, 0.3f, 0.15f, 48);
        // A speck of glass (a gauge's cover) is not a window, and junk triangles are left out.
        AddDisc(glass, new Vector3(1f, 1f, 1f), Vector3.UnitX, Vector3.UnitY, 0.01f, 0.01f, 8);
        glass.AddRange([new Vector3(float.NaN, 0f, 0f), Vector3.Zero, Vector3.UnitX, Vector3.One, Vector3.One, Vector3.One]);

        WindowShape[] windows = WindowShapes.Find(glass.ToArray());
        checks.Check(windows.Length == 2, $"two windows ({windows.Length}): the panes of one are one, the speck and the junk are none");
        if (windows.Length != 2)
        {
            return;
        }

        WindowShape round = windows.OrderBy(w => w.Center.Y).Last(), oval = windows.OrderBy(w => w.Center.Y).First();
        checks.Check(Vector3.Distance(round.Center, roundAt + new Vector3(0f, 0f, 0.01f)) < 1e-3f
                     && MathF.Abs(MathF.Abs(round.Normal.Z) - 1f) < 1e-4f,
            $"the round window's middle is between its panes ({round.Center}) and its normal along z ({round.Normal})");
        // A 64-sided polygon lets through a little less than its circle: its area over pi.
        float polygon = 0.5f * 64f * 0.25f * 0.25f * MathF.Sin(2f * MathF.PI / 64f) / MathF.PI;
        checks.Check(MathF.Abs(round.RadiusSquared - polygon) < 0.02f * polygon,
            $"two panes count once: r^2 {round.RadiusSquared:F4}, a pane's area over pi {polygon:F4}");
        Vector3 tiltN = Vector3.Cross(tiltU, Vector3.UnitY);
        float ellipse = 0.5f * 48f * 0.3f * 0.15f * MathF.Sin(2f * MathF.PI / 48f) / MathF.PI;
        checks.Check(Vector3.Distance(oval.Center, ovalAt) < 1e-3f && MathF.Abs(MathF.Abs(Vector3.Dot(oval.Normal, tiltN)) - 1f) < 1e-4f
                     && MathF.Abs(oval.RadiusSquared - ellipse) < 0.02f * ellipse,
            $"the tilted oval: middle {oval.Center}, normal {oval.Normal} along {tiltN}, r^2 {oval.RadiusSquared:F4} (a * b about {ellipse:F4})");

        // A window of two triangles (a quad 1 m by 0.5 m): a uniform rectangle's spread is w*h/3 against w*h/pi.
        var quad = new Vector3[]
        {
            new(0f, 0f, 0f), new(1f, 0f, 0f), new(1f, 0.5f, 0f),
            new(0f, 0f, 0f), new(1f, 0.5f, 0f), new(0f, 0.5f, 0f),
        };
        WindowShape[] one = WindowShapes.Find(quad);
        checks.Check(one.Length == 1 && MathF.Abs(one[0].RadiusSquared - 0.5f / 3f) < 1e-3f && MathF.Abs(one[0].Area - 0.5f) < 1e-5f,
            $"a quad is one window: r^2 {(one.Length > 0 ? one[0].RadiusSquared : float.NaN):F4} (w h / 3 = {0.5f / 3f:F4}), area {(one.Length > 0 ? one[0].Area : float.NaN):F4}");
        checks.Check(WindowShapes.Find([]).Length == 0 && WindowShapes.Find([Vector3.One, Vector3.One]).Length == 0,
            "no triangles, no windows");
    }
}
