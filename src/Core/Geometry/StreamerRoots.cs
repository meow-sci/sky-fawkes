using System.Numerics;

namespace FallingStar.Geometry;

/// <summary>
/// The roots of the streamer draw (DESIGN 2): points spread evenly over the hull's surface, by area and not by
/// vertex, so a coarse box gets as many per square metre as a finely modelled tank. Each root is one vertex appended
/// to the packed vertex array after the spark emitters; the streamer draw binds that array at instance rate and
/// starts at the first root. A root carries its place on the surface, the flat normal of the triangle it lies on
/// (the smooth vertex normals lean over at every edge, and the stage has to know which way the surface really
/// faces) and the openness of the triangle's corners, blended. Deterministic: the same packed mesh always gives the
/// same roots in the same order.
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
    public static PlasmaVertex[] Append(PlasmaVertex[] vertices, PlasmaMeshData mesh, out int start, out int count, out float spacing)
    {
        ArgumentNullException.ThrowIfNull(vertices);
        PlasmaVertex[] roots = Place(vertices, mesh, out spacing);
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
    /// The roots, in draw order. Every triangle weighs its area times (<see cref="ShutWeight"/> + the openness of
    /// its most open direction, at most 1); root k of N lies at (k + 0.5) / N of the cumulative weight along the triangle
    /// order, at a place inside that triangle fixed by an integer hash. The list is then shuffled by a hash, so its
    /// first n roots are still spread over the whole hull (a view may draw fewer than all).
    /// </summary>
    /// <param name="maxCount">Upper limit on the count, for tests; never above <see cref="MaxCount"/>.</param>
    /// <exception cref="ArgumentException">Fewer vertices than the mesh has.</exception>
    public static PlasmaVertex[] Place(ReadOnlySpan<PlasmaVertex> vertices, PlasmaMeshData mesh, out float spacing, int maxCount = MaxCount)
    {
        ArgumentNullException.ThrowIfNull(mesh);
        spacing = 0f;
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

        Shuffle(roots);
        spacing = (float)Math.Sqrt(total / roots.Length);
        return roots;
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
            Reserved = byte.MaxValue,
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
