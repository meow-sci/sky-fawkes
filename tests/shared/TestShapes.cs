using System.Numerics;
using Mesh = (System.Numerics.Vector3[] Positions, int[] Indices);

namespace FallingStar.TestSupport;

/// <summary>
/// Procedural test and preview shapes. Every generator returns outward-facing, counter-clockwise triangles.
/// The named preview shapes match the WebGL look-dev harness (tools/preview/preview_template.html).
/// </summary>
public static class TestShapes
{
    /// <summary>UV sphere centred at the origin: <paramref name="rings"/> bands from pole to pole.</summary>
    public static Mesh Sphere(float radius, int rings, int segments)
    {
        rings = Math.Max(rings, 2);
        var profile = new (double Radius, double Z)[rings + 1];
        for (int i = 0; i <= rings; i++)
        {
            double a = (double)i / rings * Math.PI;
            double r = i == 0 || i == rings ? 0.0 : Math.Sin(a) * radius;
            profile[rings - i] = (r, Math.Cos(a) * radius);
        }

        return Lathe(profile, segments);
    }

    /// <summary>
    /// Surface of revolution around +Z from (radius, z) profile points with z ascending (non-decreasing).
    /// A point with radius 0 is a single pole vertex; other points become rings of <paramref name="segments"/>.
    /// </summary>
    public static Mesh Lathe(ReadOnlySpan<(double Radius, double Z)> profile, int segments)
    {
        segments = Math.Max(segments, 3);
        var positions = new List<Vector3>();
        var indices = new List<int>();
        var start = new int[profile.Length];
        var pole = new bool[profile.Length];
        for (int k = 0; k < profile.Length; k++)
        {
            (double r, double z) = profile[k];
            start[k] = positions.Count;
            if (r <= 1.0e-6)
            {
                pole[k] = true;
                positions.Add(new Vector3(0f, 0f, (float)z));
                continue;
            }

            for (int i = 0; i < segments; i++)
            {
                double a = (double)i / segments * Math.PI * 2.0;
                positions.Add(new Vector3((float)(Math.Cos(a) * r), (float)(Math.Sin(a) * r), (float)z));
            }
        }

        for (int k = 0; k + 1 < profile.Length; k++)
        {
            int a = start[k], b = start[k + 1];
            for (int i = 0; i < segments; i++)
            {
                int j = (i + 1) % segments;
                if (pole[k] && !pole[k + 1])
                {
                    indices.AddRange([a, b + j, b + i]);
                }
                else if (!pole[k] && pole[k + 1])
                {
                    indices.AddRange([a + i, a + j, b]);
                }
                else if (!pole[k] && !pole[k + 1])
                {
                    indices.AddRange([a + i, a + j, b + j]);
                    indices.AddRange([a + i, b + j, b + i]);
                }
            }
        }

        return (positions.ToArray(), indices.ToArray());
    }

    /// <summary>Axis-aligned box with 8 shared corners and 12 triangles.</summary>
    public static Mesh Box(Vector3 min, Vector3 max)
    {
        Vector3[] positions =
        [
            new(min.X, min.Y, min.Z), new(max.X, min.Y, min.Z), new(max.X, max.Y, min.Z), new(min.X, max.Y, min.Z),
            new(min.X, min.Y, max.Z), new(max.X, min.Y, max.Z), new(max.X, max.Y, max.Z), new(min.X, max.Y, max.Z),
        ];
        int[] indices =
        [
            0, 2, 1, 0, 3, 2, 4, 5, 6, 4, 6, 7, 0, 1, 5, 0, 5, 4,
            2, 3, 7, 2, 7, 6, 1, 2, 6, 1, 6, 5, 3, 0, 4, 3, 4, 7,
        ];
        return (positions, indices);
    }

    /// <summary>Splits every triangle into four, <paramref name="levels"/> times (shared edge midpoints).</summary>
    public static Mesh Subdivide(Mesh mesh, int levels)
    {
        var positions = new List<Vector3>(mesh.Positions);
        int[] indices = mesh.Indices;
        for (int level = 0; level < levels; level++)
        {
            var cache = new Dictionary<(int, int), int>();
            var output = new int[indices.Length * 4];
            int o = 0;
            for (int t = 0; t + 2 < indices.Length; t += 3)
            {
                int a = indices[t], b = indices[t + 1], c = indices[t + 2];
                int ab = Midpoint(positions, cache, a, b), bc = Midpoint(positions, cache, b, c), ca = Midpoint(positions, cache, c, a);
                ReadOnlySpan<int> split = [a, ab, ca, ab, b, bc, ca, bc, c, ab, bc, ca];
                split.CopyTo(output.AsSpan(o));
                o += split.Length;
            }

            indices = output;
        }

        return (positions.ToArray(), indices);
    }

    /// <summary>Concatenates meshes (no welding).</summary>
    public static Mesh Merge(params Mesh[] meshes)
    {
        var positions = new List<Vector3>();
        var indices = new List<int>();
        foreach (Mesh mesh in meshes)
        {
            int offset = positions.Count;
            positions.AddRange(mesh.Positions);
            foreach (int index in mesh.Indices)
            {
                indices.Add(index + offset);
            }
        }

        return (positions.ToArray(), indices.ToArray());
    }

    /// <summary>Expands a mesh into a hard-edged soup: 3 positions per triangle and an EMPTY index array
    /// (an unindexed triangle list).</summary>
    public static Mesh Unindex(Mesh mesh)
    {
        var positions = new Vector3[mesh.Indices.Length];
        for (int i = 0; i < positions.Length; i++)
        {
            positions[i] = mesh.Positions[mesh.Indices[i]];
        }

        return (positions, []);
    }

    /// <summary>Moves every position by <paramref name="offset"/>.</summary>
    public static Mesh Translate(Mesh mesh, Vector3 offset)
    {
        var positions = new Vector3[mesh.Positions.Length];
        for (int i = 0; i < positions.Length; i++)
        {
            positions[i] = mesh.Positions[i] + offset;
        }

        return (positions, (int[])mesh.Indices.Clone());
    }

    /// <summary>Reverses the winding of every triangle (normals point inward).</summary>
    public static Mesh Invert(Mesh mesh)
    {
        int[] indices = (int[])mesh.Indices.Clone();
        for (int t = 0; t + 2 < indices.Length; t += 3)
        {
            (indices[t + 1], indices[t + 2]) = (indices[t + 2], indices[t + 1]);
        }

        return ((Vector3[])mesh.Positions.Clone(), indices);
    }

    /// <summary>Closed cylinder around Z with flat caps and <paramref name="rings"/> wall bands.</summary>
    public static Mesh Cylinder(float radius, float halfLength, int segments = 40, int rings = 6)
    {
        rings = Math.Max(rings, 1);
        var profile = new List<(double Radius, double Z)> { (0.0, -halfLength) };
        for (int i = 0; i <= rings; i++)
        {
            profile.Add((radius, -halfLength + 2.0 * halfLength * i / rings));
        }

        profile.Add((0.0, halfLength));
        return Lathe(profile.ToArray(), segments);
    }

    /// <summary>Flat quad (two triangles, counter-clockwise seen from the cross(u, v) side), corner at
    /// <paramref name="origin"/>, spanning <paramref name="u"/> and <paramref name="v"/>.</summary>
    public static Mesh Quad(Vector3 origin, Vector3 u, Vector3 v) =>
        ([origin, origin + u, origin + u + v, origin + v], [0, 1, 2, 0, 2, 3]);

    /// <summary>Look-dev sphere: radius 1.5, 20 rings, 36 segments.</summary>
    public static Mesh PreviewSphere() => Sphere(1.5f, 20, 36);

    /// <summary>Blunt capsule, heat shield toward -Z.</summary>
    public static Mesh Capsule()
    {
        var profile = new List<(double Radius, double Z)> { (0.0, -1.05) };
        for (int i = 1; i <= 6; i++)
        {
            double a = i / 6.0 * 0.42;
            profile.Add((Math.Sin(a) * 4.9, -1.05 + (1.0 - Math.Cos(a)) * 4.9));
        }

        profile.AddRange([(2.05, -0.5), (1.9, -0.2), (1.45, 0.7), (1.0, 1.6), (0.62, 2.3), (0.55, 2.55), (0.0, 2.6)]);
        return Lathe(profile.ToArray(), 40);
    }

    /// <summary>Slender stage, nose toward +Z, engines toward -Z.</summary>
    public static Mesh Stage() => Lathe(
        [
            (0.0, -9.2), (0.9, -9.2), (1.25, -8.2), (1.85, -8.0), (1.85, -4.0), (1.85, 0.0), (1.85, 4.0),
            (1.85, 6.5), (1.7, 7.6), (1.3, 8.7), (0.75, 9.6), (0.25, 10.1), (0.0, 10.2),
        ],
        36);

    /// <summary>Winged glider, nose toward +Z, belly toward -Y.</summary>
    public static Mesh Glider() => Merge(
        Lathe([(0.0, -7.5), (1.1, -7.5), (1.45, -6.8), (1.5, -2.0), (1.5, 2.0), (1.4, 4.2), (1.05, 5.8), (0.55, 6.9), (0.0, 7.3)], 28),
        Subdivide(Box(new(-6.2f, -1.35f, -6.8f), new(-1.0f, -1.0f, -0.5f)), 3),
        Subdivide(Box(new(1.0f, -1.35f, -6.8f), new(6.2f, -1.0f, -0.5f)), 3),
        Subdivide(Box(new(-0.15f, 1.0f, -7.2f), new(0.15f, 3.6f, -4.2f)), 2));

    /// <summary>
    /// <see cref="Stage"/> plus four fins near the engine end, given as two-sided sheet triangles: each a 2 m x 2 m
    /// flat quad (subdivided twice) in a plane containing the Z axis at 0, 90, 180 and 270 degrees, rooted on the
    /// hull (radius 1.85, z -8 .. -6). Each fin's lower root corner reuses the hull's vertex index there.
    /// Sheet triangles alternate their winding on purpose (sheets have no meaningful winding).
    /// </summary>
    public static (Vector3[] Positions, int[] SolidIndices, int[] SheetIndices) FinnedStage()
    {
        Mesh stage = Stage();
        var positions = new List<Vector3>(stage.Positions);
        var sheet = new List<int>();
        for (int f = 0; f < 4; f++)
        {
            double angle = f * Math.PI / 2.0;
            var radial = new Vector3((float)Math.Cos(angle), (float)Math.Sin(angle), 0f);
            Vector3 root = radial * 1.85f + new Vector3(0f, 0f, -8f);
            Mesh fin = Subdivide(Quad(root, radial * 2f, new Vector3(0f, 0f, 2f)), 2);
            int shared = Nearest(stage.Positions, root);
            var map = new int[fin.Positions.Length];
            for (int i = 0; i < map.Length; i++)
            {
                if (i == 0)
                {
                    map[i] = shared;
                    continue;
                }

                map[i] = positions.Count;
                positions.Add(fin.Positions[i]);
            }

            for (int t = 0; t + 2 < fin.Indices.Length; t += 3)
            {
                int a = map[fin.Indices[t]], b = map[fin.Indices[t + 1]], c = map[fin.Indices[t + 2]];
                if ((t / 3) % 2 == 0) sheet.AddRange([a, b, c]);
                else sheet.AddRange([a, c, b]);
            }
        }

        return (positions.ToArray(), (int[])stage.Indices.Clone(), sheet.ToArray());
    }

    /// <summary>
    /// A wide disc (radius 3, z 2.0 .. 2.4) in front of a narrower cylinder (radius 1, z -4 .. 1.8) along +Z.
    /// With <paramref name="includeShield"/> false only the identical cylinder is returned.
    /// </summary>
    public static Mesh ShieldedStack(bool includeShield = true)
    {
        Mesh cylinder = Lathe(
            [(0.0, -4.0), (1.0, -4.0), (1.0, -3.0), (1.0, -2.0), (1.0, -1.0), (1.0, 0.0), (1.0, 1.0), (1.0, 1.8), (0.0, 1.8)],
            40);
        if (!includeShield)
        {
            return cylinder;
        }

        Mesh shield = Lathe(
            [(0.0, 2.0), (1.0, 2.0), (2.0, 2.0), (3.0, 2.0), (3.0, 2.4), (2.0, 2.4), (1.0, 2.4), (0.0, 2.4)],
            40);
        return Merge(cylinder, shield);
    }

    private static int Midpoint(List<Vector3> positions, Dictionary<(int, int), int> cache, int a, int b)
    {
        (int, int) key = a < b ? (a, b) : (b, a);
        if (!cache.TryGetValue(key, out int index))
        {
            index = positions.Count;
            positions.Add((positions[a] + positions[b]) * 0.5f);
            cache.Add(key, index);
        }

        return index;
    }

    private static int Nearest(Vector3[] positions, Vector3 target)
    {
        int best = 0;
        float bestDistance = float.PositiveInfinity;
        for (int i = 0; i < positions.Length; i++)
        {
            float d = Vector3.DistanceSquared(positions[i], target);
            if (d < bestDistance)
            {
                best = i;
                bestDistance = d;
            }
        }

        return best;
    }
}
