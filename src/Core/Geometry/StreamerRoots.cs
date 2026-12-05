using System.Numerics;

namespace SkyFawkes.Geometry;

/// <summary>
/// The roots of the streamer draw (DESIGN 2): points spread evenly over the hull's surface, by area and not by
/// vertex, so a coarse box gets as many per square metre as a finely modelled tank. Each root is one vertex appended
/// to the packed vertex array after the spark emitters; the streamer draw binds that array at instance rate and
/// starts at the first root. A root carries its place on the surface, the flat normal of the triangle it lies on
/// (the smooth vertex normals lean over at every edge, and the stage has to know which way the surface really
/// faces) and the openness of the triangle's corners, blended, less what <see cref="ShutWalls"/> takes off for a
/// root on a wall that the hull carries on beside. Deterministic: the same packed mesh always gives the same roots
/// in the same order.
/// </summary>
public static class StreamerRoots
{
    /// <summary>Fewest and most roots per mesh.</summary>
    public const int MinCount = 64;

    public const int MaxCount = 384;

    /// <summary>The spacing aimed for, m: the count is the surface area over its square, within the limits.</summary>
    public const float TargetSpacing = 0.9f;

    /// <summary>Weight of a surface closed in every direction, relative to an open one: next to none.</summary>
    public const float ShutWeight = 0.04f;

    /// <summary>
    /// A wall, for a flow along one of the mesh's axes: a surface that faces downstream by more than
    /// <see cref="WallFrom"/> (the cosine between its normal and the flow; in full from <see cref="WallFull"/>, as
    /// SF_STREAMER_FACE_MIN and SF_STREAMER_FACE_FULL in PlasmaStreamers.glsl, below which a root sheds nothing
    /// anyway) and by less than <see cref="BaseFrom"/>. From <see cref="BaseFull"/> on it is a base, and a base
    /// always sheds. See <see cref="ShutWalls"/>.
    /// </summary>
    public const float WallFrom = 0.04f;

    public const float WallFull = 0.2f;

    public const float BaseFrom = 0.5f;

    public const float BaseFull = 0.8f;

    /// <summary>How far to the side of a root the hull is looked for, in root spacings.</summary>
    public const float BesideRadius = 1f;

    /// <summary>
    /// How far downstream of a root the hull has to reach, within <see cref="BesideRadius"/> of it, for the root to
    /// shed less (<see cref="CarriesOnFrom"/>) and nothing (<see cref="CarriesOnFull"/>), in root spacings; hull
    /// farther downstream than <see cref="CarriesOnMost"/> is another part, not this wall.
    /// </summary>
    public const float CarriesOnFrom = 0.5f;

    public const float CarriesOnFull = 1f;

    public const float CarriesOnMost = 4f;

    /// <summary>The hull is looked for at points no farther apart than this share of <see cref="BesideRadius"/>: a
    /// triangle with longer edges is sampled inside as well, in at most <see cref="MostSampleSteps"/> steps an edge.</summary>
    private const float SampleSpacing = 0.5f;

    private const float MostSampleSteps = 8f;

    /// <summary>Triangles per run in <see cref="ShutWalls"/>: neighbours in the triangle list mostly lie side by side
    /// on the hull (refinement writes a triangle's pieces one after another), so most runs lie wholly inside a root's
    /// cube or wholly outside it. A list in no such order costs one run test per this many triangles more.</summary>
    private const int RunLength = 32;

    private const uint ShuffleSalt = 0x3C6EF372u;
    private const uint PlaceSalt = 0x9E3779B9u;

    /// <summary>
    /// Appends the roots to <paramref name="vertices"/>. Returns a new array holding the input unchanged, then the
    /// roots in draw order; with nothing to place roots on (no triangles, no area) it returns the input itself.
    /// </summary>
    /// <param name="vertices">The packed vertices: the mesh's own, one per mesh vertex, first; anything after them
    /// (the spark emitters) is kept.</param>
    /// <param name="mesh">The mesh they were packed from.</param>
    /// <param name="start">Index of the first root: the input length.</param>
    /// <param name="count">Roots appended, 0 or <see cref="MinCount"/>..<see cref="MaxCount"/>.</param>
    /// <param name="spacing">The mean distance between neighbouring roots, m: sqrt(weighted area / count); 0 with
    /// no roots.</param>
    /// <exception cref="ArgumentException">Fewer vertices than the mesh has.</exception>
    public static PlasmaVertex[] Append(PlasmaVertex[] vertices, PlasmaMeshData mesh, out int start, out int count, out float spacing) =>
        Append(vertices, mesh, out start, out count, out spacing, out _);

    /// <param name="walled">How many of the roots <see cref="ShutWalls"/> shut toward at least one direction.</param>
    /// <inheritdoc cref="Append(PlasmaVertex[], PlasmaMeshData, out int, out int, out float)"/>
    public static PlasmaVertex[] Append(PlasmaVertex[] vertices, PlasmaMeshData mesh, out int start, out int count, out float spacing,
        out int walled)
    {
        ArgumentNullException.ThrowIfNull(vertices);
        PlasmaVertex[] roots = Place(vertices, mesh, out spacing, out walled);
        start = vertices.Length;
        count = roots.Length;
        if (roots.Length == 0)
        {
            return vertices;
        }

        var result = new PlasmaVertex[vertices.Length + roots.Length];
        vertices.CopyTo(result, 0);
        roots.CopyTo(result, vertices.Length);
        return result;
    }

    /// <summary>
    /// Appends copies of the spark emitters and then the roots to the mesh's own packed vertices, in one new array:
    /// the array that <see cref="SparkEmitters.Append"/> and then
    /// <see cref="Append(PlasmaVertex[], PlasmaMeshData, out int, out int, out float, out int)"/> give, without the
    /// array in between (the roots are placed on the mesh's own vertices only, so the emitters after them change
    /// nothing). With no emitters and no roots it returns <paramref name="vertices"/> itself.
    /// </summary>
    /// <param name="vertices">The packed vertices of <paramref name="mesh"/>, one per mesh vertex.</param>
    /// <param name="emitters">The source vertex of each emitter, in draw order (<see cref="SparkEmitters.Select"/>).</param>
    /// <param name="mesh">The mesh the vertices were packed from.</param>
    /// <param name="start">Index of the first root: the vertex count plus the emitter count.</param>
    /// <param name="count">Roots appended, 0 or <see cref="MinCount"/>..<see cref="MaxCount"/>.</param>
    /// <param name="spacing">The mean distance between neighbouring roots, m; 0 with no roots.</param>
    /// <param name="walled">How many of the roots <see cref="ShutWalls"/> shut toward at least one direction.</param>
    /// <exception cref="ArgumentException">Fewer vertices than the mesh has.</exception>
    public static PlasmaVertex[] Append(PlasmaVertex[] vertices, ReadOnlySpan<int> emitters, PlasmaMeshData mesh, out int start, out int count,
        out float spacing, out int walled)
    {
        ArgumentNullException.ThrowIfNull(vertices);
        PlasmaVertex[] roots = Place(vertices, mesh, out spacing, out walled);
        start = vertices.Length + emitters.Length;
        count = roots.Length;
        if (emitters.IsEmpty && roots.Length == 0)
        {
            return vertices;
        }

        var result = new PlasmaVertex[start + roots.Length];
        vertices.CopyTo(result, 0);
        for (int k = 0; k < emitters.Length; k++)
        {
            result[vertices.Length + k] = vertices[emitters[k]];
        }

        roots.CopyTo(result, start);
        return result;
    }

    /// <summary>
    /// The roots, in draw order. Every triangle weighs its area times (<see cref="ShutWeight"/> + the openness of
    /// its most open direction, at most 1); root k of N lies at (k + 0.5) / N of the cumulative weight along the triangle
    /// order, at a place inside that triangle fixed by an integer hash. Roots on walls are then shut toward the
    /// directions the hull carries on in (<see cref="ShutWalls"/>), and the list is shuffled by a hash, so its first
    /// n roots are still spread over the whole hull (a view may draw fewer than all).
    /// </summary>
    /// <param name="maxCount">Upper limit on the count, for tests; never above <see cref="MaxCount"/>.</param>
    /// <exception cref="ArgumentException">Fewer vertices than the mesh has.</exception>
    public static PlasmaVertex[] Place(ReadOnlySpan<PlasmaVertex> vertices, PlasmaMeshData mesh, out float spacing, int maxCount = MaxCount) =>
        Place(vertices, mesh, out spacing, out _, maxCount);

    /// <param name="walled">How many of the roots <see cref="ShutWalls"/> shut toward at least one direction.</param>
    /// <inheritdoc cref="Place(ReadOnlySpan{PlasmaVertex}, PlasmaMeshData, out float, int)"/>
    public static PlasmaVertex[] Place(ReadOnlySpan<PlasmaVertex> vertices, PlasmaMeshData mesh, out float spacing, out int walled,
        int maxCount = MaxCount)
    {
        ArgumentNullException.ThrowIfNull(mesh);
        spacing = 0f;
        walled = 0;
        if (vertices.Length < mesh.VertexCount)
        {
            throw new ArgumentException(
                $"{vertices.Length} vertices were not packed from this mesh of {mesh.VertexCount}.", nameof(vertices));
        }

        int[] indices = mesh.Indices;
        int triangles = indices.Length / 3;
        maxCount = Math.Min(maxCount, MaxCount);
        if (triangles == 0 || maxCount <= 0)
        {
            return [];
        }

        var weights = new double[triangles];
        double total = 0.0;
        for (int t = 0; t < triangles; t++)
        {
            ref readonly PlasmaVertex a = ref vertices[indices[3 * t]];
            ref readonly PlasmaVertex b = ref vertices[indices[3 * t + 1]];
            ref readonly PlasmaVertex c = ref vertices[indices[3 * t + 2]];
            float area = 0.5f * Vector3.Cross(b.Position - a.Position, c.Position - a.Position).Length();
            float weight = area * MathF.Min(1f, ShutWeight + MostOpen(in a, in b, in c));
            weights[t] = float.IsFinite(weight) && weight > 0f ? weight : 0.0;
            total += weights[t];
        }

        if (!(total > 0.0) || !double.IsFinite(total))
        {
            return [];
        }

        int count = (int)Math.Clamp(Math.Round(total / (TargetSpacing * TargetSpacing)), Math.Min(MinCount, maxCount), maxCount);
        var roots = new PlasmaVertex[count];
        double step = total / count;
        double cumulative = 0.0;
        int k = 0;
        for (int t = 0; t < triangles && k < count; t++)
        {
            cumulative += weights[t];
            while (k < count && (k + 0.5) * step < cumulative)
            {
                roots[k] = Root(in vertices[indices[3 * t]], in vertices[indices[3 * t + 1]], in vertices[indices[3 * t + 2]], (uint)k);
                k++;
            }
        }

        // Rounding at the very end of the cumulative sum can leave the last root unplaced.
        if (k < count)
        {
            Array.Resize(ref roots, k);
            if (k == 0)
            {
                return [];
            }
        }

        spacing = (float)Math.Sqrt(total / roots.Length);
        walled = ShutWalls(roots, vertices[..mesh.VertexCount], indices, spacing);
        Shuffle(roots);
        return roots;
    }

    /// <summary>
    /// Shuts the roots that lie on a wall the hull carries on beside. The gas that comes round a body leaves it
    /// where the body ends: at a base, at a trailing edge, behind a part standing across the flow. Along a wall that
    /// leans away from the flow by a few degrees (the side of a capsule behind its heat shield, a nose cone at the
    /// trailing end, the flank of a large tank) it streams on past the wall. A root there would start a streamer of
    /// its own in the middle of the wall, and since roots lie all along the wall the side of the craft showed a row
    /// of ribbons, each starting afresh with a bright edge across the flow.
    /// </summary>
    /// <remarks>
    /// For each of the six directions along the mesh's axes, taken as the downstream direction: if the root's
    /// surface is a wall for that direction (<see cref="WallFrom"/>..<see cref="BaseFull"/>) and the hull, within
    /// <see cref="BesideRadius"/> spacings to the side of the root, reaches more than <see cref="CarriesOnFrom"/>
    /// spacings farther downstream than the root, the root's openness toward that direction is reduced, to nothing
    /// from <see cref="CarriesOnFull"/> spacings on. The streamer stage reads that openness for the downstream
    /// direction, so such a root sheds nothing in a flow along that axis and comes back in as the craft turns
    /// broadside. The last half spacing of a wall still sheds: that is its trailing edge. A part smaller than a
    /// spacing has no wall that long and is not changed, and neither is a surface that lies along an axis (the
    /// side of a tank), which sheds nothing in a flow along that axis anyway.
    /// <para>
    /// A root passes over whole runs of <see cref="RunLength"/> triangles whose joint box misses its cube, and tests
    /// the triangles of every other run in their own order, each once. So it samples exactly the triangles, and in
    /// exactly the order, that a test of every triangle would, and its result is that scan's to the bit.
    /// </para>
    /// </remarks>
    /// <returns>How many roots were shut, by any amount, toward at least one direction.</returns>
    internal static int ShutWalls(PlasmaVertex[] roots, ReadOnlySpan<PlasmaVertex> hull, int[] indices, float spacing)
    {
        int triangles = indices.Length / 3;
        if (!(spacing > 0f) || !float.IsFinite(spacing) || triangles == 0)
        {
            return 0;
        }

        float beside = BesideRadius * spacing;
        float besideSq = beside * beside;
        float from = CarriesOnFrom * spacing;
        float full = CarriesOnFull * spacing;
        float most = MathF.Max(CarriesOnMost * spacing, beside);

        // The hull is sampled at its triangles' corners, and inside a triangle too large for that to find it within
        // the radius. A root is near few triangles, so each is first ruled out by its box.
        var low = new Vector3[triangles];
        var high = new Vector3[triangles];
        var steps = new byte[triangles];
        for (int t = 0; t < triangles; t++)
        {
            Vector3 a = hull[indices[3 * t]].Position, b = hull[indices[3 * t + 1]].Position, c = hull[indices[3 * t + 2]].Position;
            low[t] = Vector3.Min(a, Vector3.Min(b, c));
            high[t] = Vector3.Max(a, Vector3.Max(b, c));
            float longest = MathF.Sqrt(MathF.Max((b - a).LengthSquared(), MathF.Max((c - b).LengthSquared(), (a - c).LengthSquared())));
            float wanted = MathF.Ceiling(longest / (SampleSpacing * beside));
            steps[t] = (byte)(wanted >= 1f && float.IsFinite(wanted) ? MathF.Min(wanted, MostSampleSteps) : 1f);
        }

        // The triangles in runs of RunLength, in their own order, each run with the box of its triangles' boxes.
        // A triangle whose box passes a root's cube test lies in its run's box, so that box passes too: a run whose box
        // fails holds no triangle the root samples and is passed over whole. A run holding a box that is not finite
        // (whose comparisons can all be false) gets the whole of space as its box, so it is never passed over.
        int runs = (triangles + RunLength - 1) / RunLength;
        var runLow = new Vector3[runs];
        var runHigh = new Vector3[runs];
        for (int r = 0; r < runs; r++)
        {
            int first = r * RunLength, end = Math.Min(first + RunLength, triangles);
            Vector3 l = low[first], h = high[first];
            bool finite = IsFinite(l) && IsFinite(h);
            for (int t = first + 1; t < end; t++)
            {
                l = Vector3.Min(l, low[t]);
                h = Vector3.Max(h, high[t]);
                finite &= IsFinite(low[t]) && IsFinite(high[t]);
            }

            runLow[r] = finite ? l : new Vector3(float.NegativeInfinity);
            runHigh[r] = finite ? h : new Vector3(float.PositiveInfinity);
        }

        int walled = 0;
        var reach = new Reach(besideSq, most);
        for (int k = 0; k < roots.Length; k++)
        {
            ref PlasmaVertex root = ref roots[k];
            Vector3 normal = root.Normal;
            float wallPosX = Wall(normal.X), wallNegX = Wall(-normal.X);
            float wallPosY = Wall(normal.Y), wallNegY = Wall(-normal.Y);
            float wallPosZ = Wall(normal.Z), wallNegZ = Wall(-normal.Z);
            if (wallPosX + wallNegX + wallPosY + wallNegY + wallPosZ + wallNegZ <= 0f)
            {
                continue;
            }

            // How far the hull reaches beyond the root along each axis, within the radius to the side of it.
            Vector3 place = root.Position;
            Vector3 nearLow = place - new Vector3(most), nearHigh = place + new Vector3(most);
            reach.Clear();
            for (int r = 0; r < runs; r++)
            {
                Vector3 runL = runLow[r], runH = runHigh[r];
                if (runL.X > nearHigh.X || runH.X < nearLow.X || runL.Y > nearHigh.Y || runH.Y < nearLow.Y || runL.Z > nearHigh.Z
                    || runH.Z < nearLow.Z)
                {
                    continue;
                }

                for (int t = r * RunLength, end = Math.Min(t + RunLength, triangles); t < end; t++)
                {
                    Vector3 l = low[t], h = high[t];
                    if (l.X > nearHigh.X || h.X < nearLow.X || l.Y > nearHigh.Y || h.Y < nearLow.Y || l.Z > nearHigh.Z || h.Z < nearLow.Z)
                    {
                        continue;
                    }

                    Vector3 a = hull[indices[3 * t]].Position - place;
                    Vector3 ab = hull[indices[3 * t + 1]].Position - place - a;
                    Vector3 ac = hull[indices[3 * t + 2]].Position - place - a;
                    int n = steps[t];
                    float step = 1f / n;
                    for (int i = 0; i <= n; i++)
                    {
                        for (int j = 0; i + j <= n; j++)
                        {
                            reach.Add(a + ab * (i * step) + ac * (j * step));
                        }
                    }
                }
            }

            PlasmaVertex before = root;
            root.OpenPosX = Shut(root.OpenPosX, wallPosX, reach.PosX, from, full);
            root.OpenNegX = Shut(root.OpenNegX, wallNegX, reach.NegX, from, full);
            root.OpenPosY = Shut(root.OpenPosY, wallPosY, reach.PosY, from, full);
            root.OpenNegY = Shut(root.OpenNegY, wallNegY, reach.NegY, from, full);
            root.OpenPosZ = Shut(root.OpenPosZ, wallPosZ, reach.PosZ, from, full);
            root.OpenNegZ = Shut(root.OpenNegZ, wallNegZ, reach.NegZ, from, full);
            if (root.OpenPosX != before.OpenPosX || root.OpenNegX != before.OpenNegX || root.OpenPosY != before.OpenPosY
                || root.OpenNegY != before.OpenNegY || root.OpenPosZ != before.OpenPosZ || root.OpenNegZ != before.OpenNegZ)
            {
                walled++;
            }
        }

        return walled;
    }

    /// <summary>The farthest the hull reaches from a root along each signed axis, among the points given that lie
    /// within the radius to the side of that axis and no farther along it than the most.</summary>
    private struct Reach(float besideSq, float most)
    {
        public float PosX, NegX, PosY, NegY, PosZ, NegZ;

        public void Clear() => PosX = NegX = PosY = NegY = PosZ = NegZ = 0f;

        /// <param name="d">A point of the hull, relative to the root.</param>
        public void Add(Vector3 d)
        {
            float xx = d.X * d.X, yy = d.Y * d.Y, zz = d.Z * d.Z;
            if (yy + zz <= besideSq && MathF.Abs(d.X) <= most)
            {
                if (d.X > PosX) PosX = d.X;
                else if (-d.X > NegX) NegX = -d.X;
            }

            if (zz + xx <= besideSq && MathF.Abs(d.Y) <= most)
            {
                if (d.Y > PosY) PosY = d.Y;
                else if (-d.Y > NegY) NegY = -d.Y;
            }

            if (xx + yy <= besideSq && MathF.Abs(d.Z) <= most)
            {
                if (d.Z > PosZ) PosZ = d.Z;
                else if (-d.Z > NegZ) NegZ = -d.Z;
            }
        }
    }

    /// <summary>How much of a wall a surface is (0..1) for a flow it faces downstream of by <paramref name="facing"/>.</summary>
    private static float Wall(float facing) =>
        float.IsFinite(facing) ? SmoothStep(WallFrom, WallFull, facing) * (1f - SmoothStep(BaseFrom, BaseFull, facing)) : 0f;

    private static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private static byte Shut(byte open, float wall, float reach, float from, float full) =>
        wall > 0f ? (byte)Math.Clamp(open * (1f - wall * SmoothStep(from, full, reach)) + 0.5f, 0f, 255f) : open;

    private static float SmoothStep(float edge0, float edge1, float x)
    {
        float t = Math.Clamp((x - edge0) / (edge1 - edge0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    /// <summary>Openness (0..1) of the triangle's most open direction: the largest of the six corner means.</summary>
    private static float MostOpen(in PlasmaVertex a, in PlasmaVertex b, in PlasmaVertex c)
    {
        int most = Math.Max(
            Math.Max(a.OpenPosX + b.OpenPosX + c.OpenPosX, Math.Max(a.OpenPosY + b.OpenPosY + c.OpenPosY, a.OpenPosZ + b.OpenPosZ + c.OpenPosZ)),
            Math.Max(a.OpenNegX + b.OpenNegX + c.OpenNegX, Math.Max(a.OpenNegY + b.OpenNegY + c.OpenNegY, a.OpenNegZ + b.OpenNegZ + c.OpenNegZ)));
        return most / (3f * 255f);
    }

    /// <summary>One root inside the triangle: uniform by area, at a place fixed by <paramref name="salt"/>.</summary>
    private static PlasmaVertex Root(in PlasmaVertex a, in PlasmaVertex b, in PlasmaVertex c, uint salt)
    {
        float u = Unit(Hash(salt * 2u + 1u ^ PlaceSalt));
        float v = Unit(Hash(salt * 2u + 2u ^ PlaceSalt));
        // Fold the unit square onto the triangle.
        if (u + v > 1f)
        {
            u = 1f - u;
            v = 1f - v;
        }

        float w = 1f - u - v;
        Vector3 flat = Vector3.Cross(b.Position - a.Position, c.Position - a.Position);
        float length = flat.Length();
        Vector3 smooth = a.Normal * w + b.Normal * u + c.Normal * v;
        // A triangle too thin to have a direction of its own takes the blended one.
        Vector3 normal = length > 1e-12f && float.IsFinite(length) ? flat / length : Vector3.Normalize(smooth);
        if (!float.IsFinite(normal.X + normal.Y + normal.Z))
        {
            normal = Vector3.UnitZ;
        }

        return new PlasmaVertex
        {
            Position = a.Position * w + b.Position * u + c.Position * v,
            Normal = normal,
            OpenPosX = Blend(a.OpenPosX, b.OpenPosX, c.OpenPosX, w, u, v),
            OpenPosY = Blend(a.OpenPosY, b.OpenPosY, c.OpenPosY, w, u, v),
            OpenPosZ = Blend(a.OpenPosZ, b.OpenPosZ, c.OpenPosZ, w, u, v),
            Sharpness = Blend(a.Sharpness, b.Sharpness, c.Sharpness, w, u, v),
            OpenNegX = Blend(a.OpenNegX, b.OpenNegX, c.OpenNegX, w, u, v),
            OpenNegY = Blend(a.OpenNegY, b.OpenNegY, c.OpenNegY, w, u, v),
            OpenNegZ = Blend(a.OpenNegZ, b.OpenNegZ, c.OpenNegZ, w, u, v),
            // Two numbers in one byte do not blend: the nearest corner's.
            ShellShape = w >= u && w >= v ? a.ShellShape : u >= v ? b.ShellShape : c.ShellShape,
        };
    }

    private static byte Blend(byte a, byte b, byte c, float wa, float wb, float wc) =>
        (byte)Math.Clamp(a * wa + b * wb + c * wc + 0.5f, 0f, 255f);

    /// <summary>Fisher-Yates with an integer hash in place of a random generator: the same order on every machine.</summary>
    private static void Shuffle(PlasmaVertex[] items)
    {
        for (int i = items.Length - 1; i > 0; i--)
        {
            int j = (int)(Hash((uint)i ^ ShuffleSalt) % (uint)(i + 1));
            (items[i], items[j]) = (items[j], items[i]);
        }
    }

    private static float Unit(uint h) => (h >> 8) * (1f / 16777216f);

    private static uint Hash(uint x)
    {
        x ^= x >> 16;
        x *= 0x7FEB352Du;
        x ^= x >> 15;
        x *= 0x846CA68Bu;
        x ^= x >> 16;
        return x;
    }
}
