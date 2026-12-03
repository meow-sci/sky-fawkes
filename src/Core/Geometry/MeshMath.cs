using System.Numerics;

namespace FallingStar.Geometry;

/// <summary>Small shared geometry helpers for the mesh preparation code.</summary>
internal static class MeshMath
{
    /// <summary>Coordinates beyond this magnitude (metres) are treated like non-finite input.</summary>
    public const float MaxCoordinate = 1.0e12f;

    /// <summary>A triangle is degenerate when twice its area is below this fraction of its longest edge squared.</summary>
    private const double RelativeAreaEpsilon = 1.0e-4;

    /// <summary>Absolute floor for twice the triangle area (square metres).</summary>
    private const double MinDoubleArea = 1.0e-12;

    /// <summary>An angle-weighted normal sum shorter than this falls back to an incident face normal.</summary>
    private const float DegenerateNormalSum = 1.0e-6f;

    /// <summary>Unit vector along <paramref name="direction"/>; +Z for a zero or non-finite input.</summary>
    public static Vector3 NormalizeOrUnitZ(Vector3 direction)
    {
        double x = direction.X, y = direction.Y, z = direction.Z;
        double length = Math.Sqrt(x * x + y * y + z * z);
        if (!(length > 1.0e-12) || !double.IsFinite(length))
        {
            return Vector3.UnitZ;
        }

        return new Vector3((float)(x / length), (float)(y / length), (float)(z / length));
    }

    public static bool IsUsable(Vector3 p) =>
        MathF.Abs(p.X) <= MaxCoordinate && MathF.Abs(p.Y) <= MaxCoordinate && MathF.Abs(p.Z) <= MaxCoordinate;

    /// <summary>True for (near) zero-area or collinear triangles. Evaluated in double precision.</summary>
    public static bool IsDegenerate(Vector3 a, Vector3 b, Vector3 c)
    {
        double e1x = (double)b.X - a.X, e1y = (double)b.Y - a.Y, e1z = (double)b.Z - a.Z;
        double e2x = (double)c.X - a.X, e2y = (double)c.Y - a.Y, e2z = (double)c.Z - a.Z;
        double e3x = e2x - e1x, e3y = e2y - e1y, e3z = e2z - e1z;
        double cx = e1y * e2z - e1z * e2y;
        double cy = e1z * e2x - e1x * e2z;
        double cz = e1x * e2y - e1y * e2x;
        double crossSq = cx * cx + cy * cy + cz * cz;
        double longestSq = Math.Max(e1x * e1x + e1y * e1y + e1z * e1z,
            Math.Max(e2x * e2x + e2y * e2y + e2z * e2z, e3x * e3x + e3y * e3y + e3z * e3z));
        double relative = RelativeAreaEpsilon * longestSq;
        return !(crossSq > relative * relative) || !(crossSq > MinDoubleArea * MinDoubleArea);
    }

    /// <summary>
    /// Angle-weighted vertex normals: each incident face normal is weighted by the triangle's interior angle at
    /// the vertex. A vertex whose sum degenerates (opposing faces cancel) takes its first incident face normal.
    /// </summary>
    public static Vector3[] AngleWeightedNormals(ReadOnlySpan<Vector3> positions, ReadOnlySpan<int> triangles)
    {
        int vertexCount = positions.Length;
        var sum = new Vector3[vertexCount];
        var fallback = new Vector3[vertexCount];
        for (int t = 0; t + 2 < triangles.Length; t += 3)
        {
            int i0 = triangles[t], i1 = triangles[t + 1], i2 = triangles[t + 2];
            Vector3 p0 = positions[i0], p1 = positions[i1], p2 = positions[i2];
            Vector3 u01 = Direction(p1 - p0), u12 = Direction(p2 - p1), u20 = Direction(p0 - p2);
            Vector3 face = Vector3.Cross(u01, -u20);
            float faceLength = face.Length();
            if (!(faceLength > 0f) || !float.IsFinite(faceLength))
            {
                continue;
            }

            face /= faceLength;
            sum[i0] += face * Angle(u01, -u20);
            sum[i1] += face * Angle(u12, -u01);
            sum[i2] += face * Angle(u20, -u12);
            if (fallback[i0] == Vector3.Zero) fallback[i0] = face;
            if (fallback[i1] == Vector3.Zero) fallback[i1] = face;
            if (fallback[i2] == Vector3.Zero) fallback[i2] = face;
        }

        var normals = new Vector3[vertexCount];
        for (int v = 0; v < vertexCount; v++)
        {
            float length = sum[v].Length();
            if (length >= DegenerateNormalSum && float.IsFinite(length))
            {
                normals[v] = sum[v] / length;
            }
            else
            {
                normals[v] = fallback[v] == Vector3.Zero ? Vector3.UnitZ : fallback[v];
            }
        }

        return normals;
    }

    private static Vector3 Direction(Vector3 v)
    {
        float length = v.Length();
        return length > 0f ? v / length : Vector3.Zero;
    }

    private static float Angle(Vector3 a, Vector3 b) => MathF.Acos(Math.Clamp(Vector3.Dot(a, b), -1f, 1f));

    /// <summary>Union-find root with path halving.</summary>
    public static int FindRoot(int[] parent, int i)
    {
        while (parent[i] != i)
        {
            parent[i] = parent[parent[i]];
            i = parent[i];
        }

        return i;
    }

    /// <summary>Joins two sets; the smaller root index wins so the result is deterministic.</summary>
    public static void Union(int[] parent, int a, int b)
    {
        int ra = FindRoot(parent, a);
        int rb = FindRoot(parent, b);
        if (ra < rb) parent[rb] = ra;
        else if (rb < ra) parent[ra] = rb;
    }

    /// <summary>Key for the undirected edge (a, b).</summary>
    public static long EdgeKey(int a, int b) =>
        a < b ? ((long)a << 32) | (uint)b : ((long)b << 32) | (uint)a;
}
