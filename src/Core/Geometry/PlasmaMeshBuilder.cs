using System.Numerics;

namespace SkyFawkes.Geometry;

/// <summary>
/// Turns a raw hull triangle list (indexed or an unindexed soup) into a welded, outward-oriented mesh with smooth
/// normals and per-vertex sharpness, so displaced plasma shells stay watertight.
/// </summary>
/// <remarks>
/// Pipeline: drop triangles with out-of-range indices or non-finite positions; weld referenced positions with
/// <see cref="VertexWelder"/> (first occurrence keeps its position, nearest representative within
/// <see cref="PlasmaMeshOptions.WeldDistance"/> wins); drop triangles that collapse or have near-zero area;
/// compact unreferenced vertices; optionally flip every connected component with negative signed volume;
/// optionally split edges longer than <see cref="PlasmaMeshOptions.MaxEdgeLength"/>; optionally round a mesh of
/// wide panels (<see cref="PlasmaMeshOptions.RoundFromPanel"/>); then angle-weighted smooth normals, sharpness
/// (mean normal change per unit length over incident edges) and vertex areas.
/// The output is deterministic for a given input and never throws on odd but finite input.
/// </remarks>
public static class PlasmaMeshBuilder
{
    private const int Unreferenced = -1;
    private const int Pending = -2;
    private const float SheetWeldFraction = 0.2f;
    private const float MinSheetThickness = 1.0e-4f;
    private const float MaxSheetThickness = 1.0e3f;
    private const float DefaultSheetThickness = 0.04f;

    /// <summary>
    /// Builds a plasma mesh treating every triangle as part of a solid (closed, outward) shell.
    /// </summary>
    /// <param name="positions">Vertex positions, metres.</param>
    /// <param name="indices">Triangle list; empty means <paramref name="positions"/> is an unindexed triangle list.
    /// A trailing partial triangle is ignored.</param>
    /// <param name="options">Weld, orientation and refinement settings; null for defaults.</param>
    public static PlasmaMeshData Build(ReadOnlySpan<Vector3> positions, ReadOnlySpan<int> indices, PlasmaMeshOptions? options = null)
    {
        options ??= new PlasmaMeshOptions();
        return BuildCore(positions, indices, SanitizeWeld(options.WeldDistance), options);
    }

    /// <summary>
    /// Builds a plasma mesh from solid shell triangles plus two-sided sheet triangles sharing one vertex array.
    /// Each connected sheet surface is first turned into a closed slab <see cref="PlasmaMeshOptions.SheetThickness"/>
    /// thick (new vertices; a solid vertex shared at a sheet root is never reused), then everything goes through
    /// the normal pipeline.
    /// </summary>
    /// <param name="positions">Shared vertex positions, metres.</param>
    /// <param name="solidIndices">Outward counter-clockwise triangles of closed shells. When
    /// <paramref name="sheetIndices"/> holds at least one triangle, empty means "no solids"; otherwise this overload
    /// behaves exactly like <see cref="Build(ReadOnlySpan{Vector3}, ReadOnlySpan{int}, PlasmaMeshOptions?)"/>.</param>
    /// <param name="sheetIndices">Zero-thickness open surfaces, any winding.</param>
    /// <param name="options">Weld, orientation and sheet settings; null for defaults.</param>
    public static PlasmaMeshData Build(
        ReadOnlySpan<Vector3> positions,
        ReadOnlySpan<int> solidIndices,
        ReadOnlySpan<int> sheetIndices,
        PlasmaMeshOptions? options = null)
    {
        options ??= new PlasmaMeshOptions();
        if (sheetIndices.Length < 3)
        {
            return Build(positions, solidIndices, options);
        }

        float thickness = float.IsNaN(options.SheetThickness)
            ? DefaultSheetThickness
            : Math.Clamp(options.SheetThickness, MinSheetThickness, MaxSheetThickness);
        float weld = MathF.Min(SanitizeWeld(options.WeldDistance), SheetWeldFraction * thickness);

        SheetSlabBuilder.Build(positions, sheetIndices, thickness, weld, out Vector3[] slabPositions, out int[] slabIndices);

        int solidLength = solidIndices.Length / 3 * 3;
        if (slabIndices.Length == 0)
        {
            return solidLength == 0
                ? PlasmaMeshData.CreateEmpty()
                : BuildCore(positions, solidIndices[..solidLength], weld, options);
        }

        var combinedPositions = new Vector3[positions.Length + slabPositions.Length];
        positions.CopyTo(combinedPositions);
        slabPositions.CopyTo(combinedPositions.AsSpan(positions.Length));

        var combinedIndices = new int[solidLength + slabIndices.Length];
        solidIndices[..solidLength].CopyTo(combinedIndices);
        int offset = positions.Length;
        for (int i = 0; i < slabIndices.Length; i++)
        {
            combinedIndices[solidLength + i] = slabIndices[i] + offset;
        }

        return BuildCore(combinedPositions, combinedIndices, weld, options);
    }

    private static float SanitizeWeld(float weld) => weld >= 0f ? MathF.Min(weld, MeshMath.MaxCoordinate) : 0f;

    private static PlasmaMeshData BuildCore(ReadOnlySpan<Vector3> positions, ReadOnlySpan<int> indices, float weld, PlasmaMeshOptions settings)
    {
        bool indexed = !indices.IsEmpty;
        int inputCount = positions.Length;
        int sourceTriangles = indexed ? indices.Length / 3 : inputCount / 3;
        if (inputCount == 0 || sourceTriangles == 0)
        {
            return PlasmaMeshData.CreateEmpty();
        }

        // 1. Candidate triangles: in-range indices and usable (finite, sane) positions.
        var vertexState = new int[inputCount];
        Array.Fill(vertexState, Unreferenced);
        var corners = new int[sourceTriangles * 3];
        int candidateCount = 0;
        for (int t = 0; t < sourceTriangles; t++)
        {
            int a, b, c;
            if (indexed)
            {
                a = indices[3 * t];
                b = indices[3 * t + 1];
                c = indices[3 * t + 2];
            }
            else
            {
                a = 3 * t;
                b = a + 1;
                c = a + 2;
            }

            if ((uint)a >= (uint)inputCount || (uint)b >= (uint)inputCount || (uint)c >= (uint)inputCount)
            {
                continue;
            }

            if (!MeshMath.IsUsable(positions[a]) || !MeshMath.IsUsable(positions[b]) || !MeshMath.IsUsable(positions[c]))
            {
                continue;
            }

            int o = candidateCount * 3;
            corners[o] = a;
            corners[o + 1] = b;
            corners[o + 2] = c;
            vertexState[a] = Pending;
            vertexState[b] = Pending;
            vertexState[c] = Pending;
            candidateCount++;
        }

        if (candidateCount == 0)
        {
            return PlasmaMeshData.CreateEmpty();
        }

        // 2. Weld referenced vertices in input order (deterministic; first occurrence keeps its position).
        var welder = new VertexWelder(Math.Min(inputCount, candidateCount * 3), weld);
        for (int i = 0; i < inputCount; i++)
        {
            if (vertexState[i] == Pending)
            {
                vertexState[i] = welder.Add(positions[i]);
            }
        }

        // 3. Drop triangles collapsed by welding or with near-zero area.
        Vector3[] welded = welder.Positions;
        var triangles = new int[candidateCount * 3];
        int triangleCount = 0;
        for (int t = 0; t < candidateCount; t++)
        {
            int a = vertexState[corners[3 * t]];
            int b = vertexState[corners[3 * t + 1]];
            int c = vertexState[corners[3 * t + 2]];
            if (a == b || b == c || a == c || MeshMath.IsDegenerate(welded[a], welded[b], welded[c]))
            {
                continue;
            }

            int o = triangleCount * 3;
            triangles[o] = a;
            triangles[o + 1] = b;
            triangles[o + 2] = c;
            triangleCount++;
        }

        if (triangleCount == 0)
        {
            return PlasmaMeshData.CreateEmpty();
        }

        // 4. Compact: keep only representatives used by surviving triangles, in creation order.
        var remap = new int[welder.Count];
        Array.Fill(remap, -1);
        int indexCount = triangleCount * 3;
        for (int k = 0; k < indexCount; k++)
        {
            remap[triangles[k]] = 0;
        }

        int vertexCount = 0;
        for (int r = 0; r < remap.Length; r++)
        {
            if (remap[r] == 0)
            {
                remap[r] = vertexCount++;
            }
        }

        var outPositions = new Vector3[vertexCount];
        for (int r = 0; r < remap.Length; r++)
        {
            if (remap[r] >= 0)
            {
                outPositions[remap[r]] = welded[r];
            }
        }

        var outIndices = new int[indexCount];
        for (int k = 0; k < indexCount; k++)
        {
            outIndices[k] = remap[triangles[k]];
        }

        PlasmaMeshData.ComputeBounds(outPositions, out Vector3 min, out Vector3 max);

        // 5. Orientation, per connected component (the mesh is a union of independent shells).
        if (settings.FixOrientation)
        {
            OrientComponents(outPositions, outIndices, (min + max) * 0.5f);
        }

        // 6. How wide the input's panels are, before refinement hides it.
        float panel = PanelWidth(outPositions, outIndices);
        float rounding = RoundingStrength(panel, settings);

        // 7. Optional refinement of long edges (winding preserved, watertight).
        if (settings.MaxEdgeLength > 0f && float.IsFinite(settings.MaxEdgeLength))
        {
            Refine(ref outPositions, ref outIndices, settings.MaxEdgeLength, settings.MaxTriangles);
        }

        // 8. Optional rounding of a mesh of wide panels.
        if (rounding > 0f)
        {
            Round(outPositions, outIndices, rounding, settings.RoundPasses);
        }

        PlasmaMeshData.ComputeBounds(outPositions, out min, out max);

        // 9. Smooth normals, sharpness and vertex areas on the final mesh.
        float boundRadius = 0.5f * Vector3.Distance(min, max);
        Vector3[] normals = MeshMath.AngleWeightedNormals(outPositions, outIndices);
        float[] sharpness = ComputeSharpness(outPositions, normals, outIndices, boundRadius);
        float[] areas = ComputeVertexAreas(outPositions, outIndices);
        return new PlasmaMeshData(outPositions, normals, sharpness, areas, outIndices) { InputPanel = panel, Rounding = rounding };
    }

    /// <summary>The mean edge length of the triangles, weighted by their area: the width of the panels that make
    /// up most of the surface. 0 without area.</summary>
    private static float PanelWidth(Vector3[] positions, int[] indices)
    {
        double weighted = 0.0, total = 0.0;
        for (int t = 0; t < indices.Length; t += 3)
        {
            Vector3 a = positions[indices[t]], b = positions[indices[t + 1]], c = positions[indices[t + 2]];
            double area = 0.5 * Vector3.Cross(b - a, c - a).Length();
            double edge = (Vector3.Distance(a, b) + Vector3.Distance(b, c) + Vector3.Distance(c, a)) / 3.0;
            if (double.IsFinite(area) && double.IsFinite(edge))
            {
                weighted += area * edge;
                total += area;
            }
        }

        return total > 0.0 ? (float)(weighted / total) : 0f;
    }

    private static float RoundingStrength(float panel, PlasmaMeshOptions settings)
    {
        float from = settings.RoundFromPanel;
        if (!(from > 0f) || !float.IsFinite(from) || !(panel > from) || settings.RoundPasses <= 0)
        {
            return 0f;
        }

        float full = settings.RoundFullPanel;
        if (!(full > from) || !float.IsFinite(full))
        {
            return 1f;
        }

        float t = Math.Clamp((panel - from) / (full - from), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    // One pass moves every vertex toward the mean of its neighbours by RoundShrink of the way, then away from the
    // mean of the moved neighbours by RoundInflate (Taubin's pair). The second step undoes the shrinkage of the
    // first for shapes much larger than an edge and not for creases, so panels round off and the body keeps its
    // size. 1 / RoundShrink - 1 / RoundInflate, here 0.1, is the spatial frequency left untouched.
    private const float RoundShrink = 0.5f;
    private const float RoundInflate = 0.5263158f;

    /// <summary>
    /// Rounds the creases of the mesh in place; the triangles stay as they are. <paramref name="strength"/> (0..1)
    /// blends between the mesh as it came and the smoothed one.
    /// </summary>
    internal static void Round(Vector3[] positions, int[] indices, float strength, int passes)
    {
        int count = positions.Length;
        if (count == 0 || passes <= 0)
        {
            return;
        }

        // Neighbours across an edge, each once and in ascending order, vertex after vertex: each vertex's list is
        // filled with the far end of every edge from it, then sorted and its repeats dropped. These are the lists a
        // sort of all the directed edges gives, in the same order, so the sums below add the same terms in turn; only
        // each short list is sorted on its own, which costs far less than sorting all the edges together.
        var start = new int[count + 1];
        for (int i = 0; i < indices.Length; i++)
        {
            // A corner of a triangle has two of its edges.
            start[indices[i] + 1] += 2;
        }

        for (int v = 1; v <= count; v++)
        {
            start[v] += start[v - 1];
        }

        var neighbours = new int[start[count]];
        for (int t = 0; t < indices.Length; t += 3)
        {
            for (int k = 0; k < 3; k++)
            {
                int a = indices[t + k], b = indices[t + (k == 2 ? 0 : k + 1)];
                neighbours[start[a]++] = b;
                neighbours[start[b]++] = a;
            }
        }

        // Filling moved each vertex's start to the end of its list. Each list is sorted and written, without its
        // repeats, from where the one before ended; that is never past where it lies.
        int n = 0;
        for (int v = 0, first = 0; v < count; v++)
        {
            int end = start[v];
            SortAscending(neighbours.AsSpan(first, end - first));
            start[v] = n;
            int previous = -1;
            for (int i = first; i < end; i++)
            {
                if (neighbours[i] != previous)
                {
                    previous = neighbours[i];
                    neighbours[n++] = previous;
                }
            }

            first = end;
        }

        start[count] = n;

        var current = (Vector3[])positions.Clone();
        var next = new Vector3[count];
        for (int pass = 0; pass < passes * 2; pass++)
        {
            float step = (pass & 1) == 0 ? RoundShrink : -RoundInflate;
            for (int i = 0; i < count; i++)
            {
                int first = start[i], end = start[i + 1];
                if (end == first)
                {
                    next[i] = current[i];
                    continue;
                }

                Vector3 sum = Vector3.Zero;
                for (int k = first; k < end; k++)
                {
                    sum += current[neighbours[k]];
                }

                next[i] = current[i] + (sum / (end - first) - current[i]) * step;
            }

            (current, next) = (next, current);
        }

        for (int i = 0; i < count; i++)
        {
            Vector3 rounded = Vector3.Lerp(positions[i], current[i], strength);
            if (MeshMath.IsUsable(rounded))
            {
                positions[i] = rounded;
            }
        }
    }

    /// <summary>Sorts a vertex's list of neighbours: by insertion when it is short, as nearly every one is (twice
    /// the triangles at the vertex, mostly about twelve).</summary>
    private static void SortAscending(Span<int> items)
    {
        if (items.Length > 32)
        {
            items.Sort();
            return;
        }

        for (int i = 1; i < items.Length; i++)
        {
            int item = items[i];
            int j = i - 1;
            while (j >= 0 && items[j] > item)
            {
                items[j + 1] = items[j];
                j--;
            }

            items[j + 1] = item;
        }
    }

    /// <summary>
    /// Splits every edge longer than <paramref name="maxEdge"/> at its midpoint (one shared midpoint per edge),
    /// pass after pass. A triangle with 1, 2 or 3 split edges becomes 2, 3 or 4 triangles with the original
    /// winding. A pass that would exceed <paramref name="maxTriangles"/> is not started.
    /// </summary>
    internal static void Refine(ref Vector3[] positions, ref int[] indices, float maxEdge, int maxTriangles)
    {
        float limitSq = maxEdge * maxEdge;
        var points = new List<Vector3>(positions);
        int[] current = indices;
        var midpoints = new Dictionary<long, int>();
        // Which edges of each triangle are split, bit k for the edge from its corner k, noted as the edges are
        // measured. An edge is split when it is too long in any triangle, and it is equally long in every triangle
        // that has it (the same two points, either way round), so these are the edges the dictionary holds for it.
        byte[] masks = [];
        while (true)
        {
            midpoints.Clear();
            if (masks.Length < current.Length / 3)
            {
                masks = new byte[Math.Max(current.Length / 3, 2 * masks.Length)];
            }

            for (int t = 0, triangle = 0; t < current.Length; t += 3, triangle++)
            {
                int mask = 0;
                for (int k = 0; k < 3; k++)
                {
                    int a = current[t + k], b = current[t + (k == 2 ? 0 : k + 1)];
                    if (Vector3.DistanceSquared(points[a], points[b]) > limitSq)
                    {
                        midpoints.TryAdd(MeshMath.EdgeKey(a, b), -1);
                        mask |= 1 << k;
                    }
                }

                masks[triangle] = (byte)mask;
            }

            if (midpoints.Count == 0)
            {
                break;
            }

            long resulting = 0;
            for (int triangle = 0; triangle < current.Length / 3; triangle++)
            {
                resulting += 1 + BitCount(masks[triangle]);
            }

            if (resulting > maxTriangles)
            {
                break;
            }

            var next = new int[resulting * 3];
            int o = 0;
            for (int t = 0, triangle = 0; t < current.Length; t += 3, triangle++)
            {
                int mask = masks[triangle];
                int v0 = current[t], v1 = current[t + 1], v2 = current[t + 2];
                switch (BitCount(mask))
                {
                    case 0:
                        Emit(next, ref o, v0, v1, v2);
                        break;
                    case 1:
                    {
                        // Rotate so the split edge is x -> y.
                        int k = mask == 1 ? 0 : mask == 2 ? 1 : 2;
                        Rotate(v0, v1, v2, k, out int x, out int y, out int z);
                        int m = Midpoint(midpoints, points, x, y);
                        Emit(next, ref o, x, m, z);
                        Emit(next, ref o, m, y, z);
                        break;
                    }
                    case 2:
                    {
                        // Rotate so the unsplit edge is z -> x; x -> y and y -> z are split.
                        int unsplit = (~mask & 7) == 1 ? 0 : (~mask & 7) == 2 ? 1 : 2;
                        Rotate(v0, v1, v2, unsplit, out int z, out int x, out int y);
                        int mxy = Midpoint(midpoints, points, x, y);
                        int myz = Midpoint(midpoints, points, y, z);
                        Emit(next, ref o, mxy, y, myz);
                        if (Vector3.DistanceSquared(points[x], points[myz]) <= Vector3.DistanceSquared(points[mxy], points[z]))
                        {
                            Emit(next, ref o, x, mxy, myz);
                            Emit(next, ref o, x, myz, z);
                        }
                        else
                        {
                            Emit(next, ref o, x, mxy, z);
                            Emit(next, ref o, mxy, myz, z);
                        }

                        break;
                    }
                    default:
                    {
                        int m01 = Midpoint(midpoints, points, v0, v1);
                        int m12 = Midpoint(midpoints, points, v1, v2);
                        int m20 = Midpoint(midpoints, points, v2, v0);
                        Emit(next, ref o, v0, m01, m20);
                        Emit(next, ref o, m01, v1, m12);
                        Emit(next, ref o, m20, m12, v2);
                        Emit(next, ref o, m01, m12, m20);
                        break;
                    }
                }
            }

            current = next;
        }

        positions = points.ToArray();
        indices = current;
    }

    private static int BitCount(int mask) => (mask & 1) + ((mask >> 1) & 1) + ((mask >> 2) & 1);

    /// <summary>Cyclic rotation of (v0, v1, v2) starting at corner <paramref name="start"/>.</summary>
    private static void Rotate(int v0, int v1, int v2, int start, out int a, out int b, out int c)
    {
        (a, b, c) = start switch
        {
            0 => (v0, v1, v2),
            1 => (v1, v2, v0),
            _ => (v2, v0, v1),
        };
    }

    private static int Midpoint(Dictionary<long, int> midpoints, List<Vector3> points, int a, int b)
    {
        long key = MeshMath.EdgeKey(a, b);
        int index = midpoints[key];
        if (index < 0)
        {
            index = points.Count;
            points.Add((points[a] + points[b]) * 0.5f);
            midpoints[key] = index;
        }

        return index;
    }

    private static void Emit(int[] target, ref int offset, int a, int b, int c)
    {
        target[offset] = a;
        target[offset + 1] = b;
        target[offset + 2] = c;
        offset += 3;
    }

    private static float[] ComputeVertexAreas(Vector3[] positions, int[] indices)
    {
        var areas = new float[positions.Length];
        for (int t = 0; t < indices.Length; t += 3)
        {
            Vector3 p0 = positions[indices[t]];
            float third = Vector3.Cross(positions[indices[t + 1]] - p0, positions[indices[t + 2]] - p0).Length() / 6f;
            areas[indices[t]] += third;
            areas[indices[t + 1]] += third;
            areas[indices[t + 2]] += third;
        }

        return areas;
    }

    private static void OrientComponents(Vector3[] positions, int[] indices, Vector3 reference)
    {
        int vertexCount = positions.Length;
        var parent = new int[vertexCount];
        for (int i = 0; i < vertexCount; i++)
        {
            parent[i] = i;
        }

        for (int t = 0; t < indices.Length; t += 3)
        {
            MeshMath.Union(parent, indices[t], indices[t + 1]);
            MeshMath.Union(parent, indices[t], indices[t + 2]);
        }

        // Six times the signed volume of each component, relative to the bounds centre. For closed shells the
        // reference point does not matter; for open pieces it orients them to face away from the centre.
        var volume = new double[vertexCount];
        bool anyNegative = false;
        for (int t = 0; t < indices.Length; t += 3)
        {
            Vector3 a = positions[indices[t]] - reference;
            Vector3 b = positions[indices[t + 1]] - reference;
            Vector3 c = positions[indices[t + 2]] - reference;
            double det =
                a.X * ((double)b.Y * c.Z - (double)b.Z * c.Y) +
                a.Y * ((double)b.Z * c.X - (double)b.X * c.Z) +
                a.Z * ((double)b.X * c.Y - (double)b.Y * c.X);
            volume[MeshMath.FindRoot(parent, indices[t])] += det;
        }

        for (int i = 0; i < vertexCount; i++)
        {
            anyNegative |= volume[i] < 0.0;
        }

        if (!anyNegative)
        {
            return;
        }

        for (int t = 0; t < indices.Length; t += 3)
        {
            if (volume[MeshMath.FindRoot(parent, indices[t])] < 0.0)
            {
                (indices[t + 1], indices[t + 2]) = (indices[t + 2], indices[t + 1]);
            }
        }
    }

    /// <summary>
    /// kappa = mean over incident triangle edges of |n_i - n_j| / max(|p_i - p_j|, 0.05 * boundRadius) (1/m);
    /// sharpness = clamp(0.5 * sqrt(kappa * boundRadius), 0, 1). The distance floor keeps the value independent
    /// of tessellation density (refinement). Interior edges are visited once from each side, which leaves the mean
    /// unchanged on closed meshes.
    /// </summary>
    private static float[] ComputeSharpness(Vector3[] positions, Vector3[] normals, int[] indices, float boundRadius)
    {
        int vertexCount = positions.Length;
        var kappaSum = new float[vertexCount];
        var edgeCount = new int[vertexCount];
        float minDistance = 0.05f * boundRadius;
        for (int t = 0; t < indices.Length; t += 3)
        {
            for (int k = 0; k < 3; k++)
            {
                int a = indices[t + k];
                int b = indices[t + (k == 2 ? 0 : k + 1)];
                float distance = MathF.Max(Vector3.Distance(positions[a], positions[b]), minDistance);
                if (!(distance > 0f))
                {
                    continue;
                }

                float kappa = Vector3.Distance(normals[a], normals[b]) / distance;
                kappaSum[a] += kappa;
                kappaSum[b] += kappa;
                edgeCount[a]++;
                edgeCount[b]++;
            }
        }

        var sharpness = new float[vertexCount];
        for (int v = 0; v < vertexCount; v++)
        {
            if (edgeCount[v] == 0)
            {
                continue;
            }

            float value = 0.5f * MathF.Sqrt(kappaSum[v] / edgeCount[v] * boundRadius);
            sharpness[v] = float.IsFinite(value) ? Math.Clamp(value, 0f, 1f) : 1f;
        }

        return sharpness;
    }
}
