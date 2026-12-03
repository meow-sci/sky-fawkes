using System.Numerics;

namespace FallingStar.Geometry;

/// <summary>
/// Converts two-sided, zero-thickness sheet triangles (fins, thin plates) into thin closed slabs, so every
/// vertex has one well-defined outward normal and shells can be inflated around the sheet from both sides.
/// </summary>
/// <remarks>
/// <list type="number">
/// <item>Sheet vertices are welded among themselves (connectivity does not rely on shared indices), and
/// collapsed, degenerate and duplicate triangles are dropped.</item>
/// <item>Triangles are grouped into components across edges used by exactly two sheet triangles, and the winding
/// is propagated across those edges so one side is consistently the front. A non-orientable component is split
/// into individual triangles.</item>
/// <item>Per (component, vertex) angle-weighted normals n give a front vertex p + n t/2 (original winding) and a
/// back vertex p - n t/2 (reversed winding).</item>
/// <item>Every component edge not shared with another triangle of the same component gets an outward side quad
/// joining front and back, so each slab is a closed, outward-facing shell.</item>
/// </list>
/// Slab vertices are always new: a solid vertex shared at a fin root is never reused.
/// </remarks>
internal static class SheetSlabBuilder
{
    private const int Unreferenced = -1;
    private const int Pending = -2;

    private struct EdgeRecord
    {
        public int Count;
        public int First;
        public int Second;
    }

    /// <param name="positions">Shared input positions.</param>
    /// <param name="sheetIndices">Sheet triangle list into <paramref name="positions"/>.</param>
    /// <param name="thickness">Slab thickness, metres (&gt; 0).</param>
    /// <param name="weld">Weld distance used to connect sheet triangles (&lt; thickness / 4).</param>
    /// <param name="slabPositions">New slab vertices (front and back interleaved).</param>
    /// <param name="slabIndices">Outward triangle list into <paramref name="slabPositions"/>.</param>
    public static void Build(
        ReadOnlySpan<Vector3> positions,
        ReadOnlySpan<int> sheetIndices,
        float thickness,
        float weld,
        out Vector3[] slabPositions,
        out int[] slabIndices)
    {
        slabPositions = [];
        slabIndices = [];
        int inputCount = positions.Length;
        int sourceTriangles = sheetIndices.Length / 3;
        if (inputCount == 0 || sourceTriangles == 0)
        {
            return;
        }

        // 1. Candidate triangles and sheet-local welding.
        var vertexState = new int[inputCount];
        Array.Fill(vertexState, Unreferenced);
        var corners = new List<int>(sourceTriangles * 3);
        for (int t = 0; t < sourceTriangles; t++)
        {
            int a = sheetIndices[3 * t], b = sheetIndices[3 * t + 1], c = sheetIndices[3 * t + 2];
            if ((uint)a >= (uint)inputCount || (uint)b >= (uint)inputCount || (uint)c >= (uint)inputCount)
            {
                continue;
            }

            if (!MeshMath.IsUsable(positions[a]) || !MeshMath.IsUsable(positions[b]) || !MeshMath.IsUsable(positions[c]))
            {
                continue;
            }

            corners.Add(a);
            corners.Add(b);
            corners.Add(c);
            vertexState[a] = Pending;
            vertexState[b] = Pending;
            vertexState[c] = Pending;
        }

        if (corners.Count == 0)
        {
            return;
        }

        var welder = new VertexWelder(Math.Min(inputCount, corners.Count), weld);
        for (int i = 0; i < inputCount; i++)
        {
            if (vertexState[i] == Pending)
            {
                vertexState[i] = welder.Add(positions[i]);
            }
        }

        Vector3[] sheetPositions = welder.Positions;
        var triangles = new List<int>(corners.Count);
        var seen = new HashSet<(int, int, int)>();
        for (int k = 0; k < corners.Count; k += 3)
        {
            int a = vertexState[corners[k]], b = vertexState[corners[k + 1]], c = vertexState[corners[k + 2]];
            if (a == b || b == c || a == c || MeshMath.IsDegenerate(sheetPositions[a], sheetPositions[b], sheetPositions[c]))
            {
                continue;
            }

            if (!seen.Add(Sorted(a, b, c)))
            {
                continue;
            }

            triangles.Add(a);
            triangles.Add(b);
            triangles.Add(c);
        }

        int triangleCount = triangles.Count / 3;
        if (triangleCount == 0)
        {
            return;
        }

        // 2. Edge usage.
        var edges = new Dictionary<long, EdgeRecord>(triangleCount * 2);
        for (int t = 0; t < triangleCount; t++)
        {
            for (int k = 0; k < 3; k++)
            {
                long key = MeshMath.EdgeKey(triangles[3 * t + k], triangles[3 * t + (k + 1) % 3]);
                edges.TryGetValue(key, out EdgeRecord record);
                if (record.Count == 0) record.First = t;
                else if (record.Count == 1) record.Second = t;
                record.Count++;
                edges[key] = record;
            }
        }

        // 3. Components across manifold edges, with winding propagation.
        var component = new int[triangleCount];
        Array.Fill(component, -1);
        var flip = new bool[triangleCount];
        var orientable = new List<bool>();
        var stack = new Stack<int>();
        for (int seed = 0; seed < triangleCount; seed++)
        {
            if (component[seed] >= 0)
            {
                continue;
            }

            int id = orientable.Count;
            bool consistent = true;
            component[seed] = id;
            stack.Push(seed);
            while (stack.Count > 0)
            {
                int t = stack.Pop();
                for (int k = 0; k < 3; k++)
                {
                    int x = triangles[3 * t + k], y = triangles[3 * t + (k + 1) % 3];
                    EdgeRecord record = edges[MeshMath.EdgeKey(x, y)];
                    if (record.Count != 2)
                    {
                        continue;
                    }

                    int u = record.First == t ? record.Second : record.First;
                    // Consistent neighbours traverse a shared edge in opposite directions.
                    bool wanted = Traverses(triangles, u, x, y) ? !flip[t] : flip[t];
                    if (component[u] < 0)
                    {
                        component[u] = id;
                        flip[u] = wanted;
                        stack.Push(u);
                    }
                    else if (flip[u] != wanted)
                    {
                        consistent = false;
                    }
                }
            }

            orientable.Add(consistent);
        }

        int componentCount = orientable.Count;
        for (int t = 0; t < triangleCount; t++)
        {
            if (!orientable[component[t]])
            {
                component[t] = componentCount++;
                flip[t] = false;
            }
        }

        // 4. Oriented triangles over (component, vertex) slab vertices.
        var slabVertex = new Dictionary<long, int>();
        var basePositions = new List<Vector3>();
        var oriented = new int[triangleCount * 3];
        var orientedSheet = new int[triangleCount * 3];
        for (int t = 0; t < triangleCount; t++)
        {
            int a = triangles[3 * t], b = triangles[3 * t + 1], c = triangles[3 * t + 2];
            if (flip[t])
            {
                (b, c) = (c, b);
            }

            orientedSheet[3 * t] = a;
            orientedSheet[3 * t + 1] = b;
            orientedSheet[3 * t + 2] = c;
            oriented[3 * t] = SlabVertex(slabVertex, basePositions, sheetPositions, component[t], a);
            oriented[3 * t + 1] = SlabVertex(slabVertex, basePositions, sheetPositions, component[t], b);
            oriented[3 * t + 2] = SlabVertex(slabVertex, basePositions, sheetPositions, component[t], c);
        }

        Vector3[] basis = basePositions.ToArray();
        Vector3[] normals = MeshMath.AngleWeightedNormals(basis, oriented);

        // 5. Emit front (even) and back (odd) vertices, faces and rim quads.
        float half = 0.5f * thickness;
        slabPositions = new Vector3[basis.Length * 2];
        for (int v = 0; v < basis.Length; v++)
        {
            slabPositions[2 * v] = basis[v] + normals[v] * half;
            slabPositions[2 * v + 1] = basis[v] - normals[v] * half;
        }

        var output = new List<int>(triangleCount * 12);
        for (int t = 0; t < triangleCount; t++)
        {
            int a = oriented[3 * t], b = oriented[3 * t + 1], c = oriented[3 * t + 2];
            output.Add(2 * a);
            output.Add(2 * b);
            output.Add(2 * c);
            output.Add(2 * a + 1);
            output.Add(2 * c + 1);
            output.Add(2 * b + 1);

            for (int k = 0; k < 3; k++)
            {
                int x = orientedSheet[3 * t + k], y = orientedSheet[3 * t + (k + 1) % 3];
                EdgeRecord record = edges[MeshMath.EdgeKey(x, y)];
                int other = record.Count == 2 ? (record.First == t ? record.Second : record.First) : -1;
                if (other >= 0 && component[other] == component[t])
                {
                    continue;
                }

                // Rim edge x -> y (front winding): the side quad runs y -> x on the front and x -> y on the back.
                int fx = 2 * oriented[3 * t + k], fy = 2 * oriented[3 * t + (k + 1) % 3];
                int bx = fx + 1, by = fy + 1;
                output.Add(fy);
                output.Add(fx);
                output.Add(bx);
                output.Add(fy);
                output.Add(bx);
                output.Add(by);
            }
        }

        slabIndices = output.ToArray();
    }

    private static int SlabVertex(Dictionary<long, int> map, List<Vector3> basePositions, Vector3[] sheetPositions, int component, int vertex)
    {
        long key = ((long)component << 32) | (uint)vertex;
        if (!map.TryGetValue(key, out int id))
        {
            id = basePositions.Count;
            basePositions.Add(sheetPositions[vertex]);
            map.Add(key, id);
        }

        return id;
    }

    /// <summary>True when triangle <paramref name="t"/> (as listed) runs along the directed edge x -> y.</summary>
    private static bool Traverses(List<int> triangles, int t, int x, int y)
    {
        for (int k = 0; k < 3; k++)
        {
            if (triangles[3 * t + k] == x)
            {
                return triangles[3 * t + (k + 1) % 3] == y;
            }
        }

        return false;
    }

    private static (int, int, int) Sorted(int a, int b, int c)
    {
        if (a > b) (a, b) = (b, a);
        if (b > c) (b, c) = (c, b);
        if (a > b) (a, b) = (b, a);
        return (a, b, c);
    }
}
