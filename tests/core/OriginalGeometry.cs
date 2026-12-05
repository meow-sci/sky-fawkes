using System.Numerics;
using SkyFawkes.Geometry;

namespace SkyFawkes.CoreChecks;

// The routines below are the ones in src/Core as they were before they were made faster, word for word but for the
// class they are in, their access and the names of the constants they share with it. The checks in GeometryChecks run
// the old and the new one on the same input and want the same bytes out. A change to what one of the new routines
// does (not only how fast) is made to its copy here as well, or its check is retired with it.

/// <summary>
/// <see cref="StreamerRoots.ShutWalls"/> as it was when every root tested the box of every triangle against its cube.
/// </summary>
internal static class OriginalStreamerRoots
{
    // Private in StreamerRoots; the same values.
    private const float SampleSpacing = 0.5f;

    private const float MostSampleSteps = 8f;

    internal static int ShutWalls(PlasmaVertex[] roots, ReadOnlySpan<PlasmaVertex> hull, int[] indices, float spacing)
    {
        int triangles = indices.Length / 3;
        if (!(spacing > 0f) || !float.IsFinite(spacing) || triangles == 0)
        {
            return 0;
        }

        float beside = StreamerRoots.BesideRadius * spacing;
        float besideSq = beside * beside;
        float from = StreamerRoots.CarriesOnFrom * spacing;
        float full = StreamerRoots.CarriesOnFull * spacing;
        float most = MathF.Max(StreamerRoots.CarriesOnMost * spacing, beside);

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
            for (int t = 0; t < triangles; t++)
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
        float.IsFinite(facing)
            ? SmoothStep(StreamerRoots.WallFrom, StreamerRoots.WallFull, facing) * (1f - SmoothStep(StreamerRoots.BaseFrom, StreamerRoots.BaseFull, facing))
            : 0f;

    private static byte Shut(byte open, float wall, float reach, float from, float full) =>
        wall > 0f ? (byte)Math.Clamp(open * (1f - wall * SmoothStep(from, full, reach)) + 0.5f, 0f, 255f) : open;

    private static float SmoothStep(float edge0, float edge1, float x)
    {
        float t = Math.Clamp((x - edge0) / (edge1 - edge0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }
}

/// <summary>
/// <see cref="PlasmaMeshBuilder.Round"/> as it was when it sorted all the directed edges, and
/// <see cref="PlasmaMeshBuilder.Refine"/> as it was when it looked each triangle's edges up in the dictionary again.
/// </summary>
internal static class OriginalPlasmaMeshBuilder
{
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

        // Neighbours across an edge, each once: sorted directed edges, duplicates skipped.
        var edges = new long[indices.Length * 2];
        int e = 0;
        for (int t = 0; t < indices.Length; t += 3)
        {
            for (int k = 0; k < 3; k++)
            {
                long a = indices[t + k], b = indices[t + (k == 2 ? 0 : k + 1)];
                edges[e++] = (a << 32) | b;
                edges[e++] = (b << 32) | a;
            }
        }

        Array.Sort(edges);
        var start = new int[count + 1];
        var neighbours = new int[edges.Length];
        int n = 0;
        long last = -1;
        int vertex = 0;
        for (int i = 0; i < edges.Length; i++)
        {
            if (edges[i] == last)
            {
                continue;
            }

            last = edges[i];
            int from = (int)(last >> 32);
            while (vertex < from)
            {
                start[++vertex] = n;
            }

            neighbours[n++] = (int)(last & 0xffffffffL);
        }

        while (vertex < count)
        {
            start[++vertex] = n;
        }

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
        while (true)
        {
            midpoints.Clear();
            for (int t = 0; t < current.Length; t += 3)
            {
                for (int k = 0; k < 3; k++)
                {
                    int a = current[t + k], b = current[t + (k == 2 ? 0 : k + 1)];
                    if (Vector3.DistanceSquared(points[a], points[b]) > limitSq)
                    {
                        midpoints.TryAdd(MeshMath.EdgeKey(a, b), -1);
                    }
                }
            }

            if (midpoints.Count == 0)
            {
                break;
            }

            long resulting = 0;
            for (int t = 0; t < current.Length; t += 3)
            {
                resulting += 1 + BitCount(SplitMask(midpoints, current, t));
            }

            if (resulting > maxTriangles)
            {
                break;
            }

            var next = new int[resulting * 3];
            int o = 0;
            for (int t = 0; t < current.Length; t += 3)
            {
                int mask = SplitMask(midpoints, current, t);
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

    private static int SplitMask(Dictionary<long, int> midpoints, int[] triangles, int t)
    {
        int mask = 0;
        if (midpoints.ContainsKey(MeshMath.EdgeKey(triangles[t], triangles[t + 1]))) mask |= 1;
        if (midpoints.ContainsKey(MeshMath.EdgeKey(triangles[t + 1], triangles[t + 2]))) mask |= 2;
        if (midpoints.ContainsKey(MeshMath.EdgeKey(triangles[t + 2], triangles[t]))) mask |= 4;
        return mask;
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
}

/// <summary>
/// <see cref="FlowFootprintCalculator.Compute"/> as it was when each of its three passes worked out afresh where a
/// vertex lies in the flow's frame, and how a surface faces upstream apart from how it faces downstream.
/// </summary>
internal static class OriginalFlowFootprintCalculator
{
    private const float MinRadius = 1.0e-3f;
    private const float WakeRadiusFraction = 0.9f;

    /// <summary>The share of the wake's rim (<see cref="WakeRadiusFraction"/> of its cross-section) inside which a
    /// vertex has no say in where the wake station is.</summary>
    private const float WakeRimInner = 0.6f;

    /// <summary>How far upstream of the plane fitted to the sheltered surfaces the wake starts, in spreads (standard
    /// deviations) of those surfaces about that plane.</summary>
    private const float LeeDepth = 1f;

    /// <summary>Pull of the sheltered side's slope toward level, as a spread of that fraction of the major radius:
    /// a body with no width in one direction has no slope in it.</summary>
    private const float LeeRidge = 0.05f;

    internal static FlowFootprint Compute(PlasmaMeshData mesh, Vector3 flowDirection, FlowExposure? exposure = null)
    {
        ArgumentNullException.ThrowIfNull(mesh);
        if (exposure is not null &&
            (exposure.Positive.Length != mesh.VertexCount * 3 || exposure.Negative.Length != mesh.VertexCount * 3))
        {
            throw new ArgumentException(
                $"Exposure holds {exposure.VertexCount} vertices but the mesh has {mesh.VertexCount}.", nameof(exposure));
        }

        Vector3 flow = MeshMath.NormalizeOrUnitZ(flowDirection);
        FlowFrame.Compute(flow, out Vector3 e1, out Vector3 e2);
        Vector3 upstream = -flow;
        Vector3 center = mesh.Center;
        Vector3[] positions = mesh.Positions;
        Vector3[] normals = mesh.Normals;
        float[] areas = mesh.VertexAreas;

        // Exposure blend weights, as sfExposure: squared upstream components pick +axis or -axis bytes.
        Vector3 square = upstream * upstream;
        bool pickX = upstream.X >= 0f, pickY = upstream.Y >= 0f, pickZ = upstream.Z >= 0f;

        float front = 0f, back = 0f, crossSq = 0f;
        double sxx = 0.0, syy = 0.0, sxy = 0.0;
        double facing = 0.0, facingSq = 0.0;
        // Sums over the sheltered surfaces (those that face downstream), for the plane through them.
        double lee = 0.0, leeX = 0.0, leeY = 0.0, leeA = 0.0;
        double leeXX = 0.0, leeYY = 0.0, leeXY = 0.0, leeXA = 0.0, leeYA = 0.0, leeAA = 0.0;
        for (int i = 0; i < positions.Length; i++)
        {
            Vector3 relative = positions[i] - center;
            float along = Vector3.Dot(relative, flow);
            float x = Vector3.Dot(relative, e1);
            float y = Vector3.Dot(relative, e2);
            front = MathF.Max(front, -along);
            back = MathF.Max(back, along);
            crossSq = MathF.Max(crossSq, (relative - flow * along).LengthSquared());
            sxx += (double)x * x;
            syy += (double)y * y;
            sxy += (double)x * y;

            float c = MathF.Max(Vector3.Dot(normals[i], upstream), 0f);
            if (c > 0f)
            {
                float open = 1f;
                if (exposure is not null)
                {
                    int o = 3 * i;
                    open = (square.X * (pickX ? exposure.Positive[o] : exposure.Negative[o]) +
                            square.Y * (pickY ? exposure.Positive[o + 1] : exposure.Negative[o + 1]) +
                            square.Z * (pickZ ? exposure.Positive[o + 2] : exposure.Negative[o + 2])) / 255f;
                }

                double weight = (double)areas[i] * open;
                facing += weight * c;
                facingSq += weight * c * c;
            }

            float away = Vector3.Dot(normals[i], flow);
            if (away > 0f && float.IsFinite(along))
            {
                // Openness toward downstream: the bytes of the opposite signs.
                float open = 1f;
                if (exposure is not null)
                {
                    int o = 3 * i;
                    open = (square.X * (pickX ? exposure.Negative[o] : exposure.Positive[o]) +
                            square.Y * (pickY ? exposure.Negative[o + 1] : exposure.Positive[o + 1]) +
                            square.Z * (pickZ ? exposure.Negative[o + 2] : exposure.Positive[o + 2])) / 255f;
                }

                double weight = (double)areas[i] * away * open;
                lee += weight;
                leeX += weight * x;
                leeY += weight * y;
                leeA += weight * along;
                leeXX += weight * x * x;
                leeYY += weight * y * y;
                leeXY += weight * x * y;
                leeXA += weight * x * along;
                leeYA += weight * y * along;
                leeAA += weight * along * along;
            }
        }

        // Principal direction of the cross-section from the unweighted second moments.
        double twoSxy = 2.0 * sxy, difference = sxx - syy;
        double scale = Math.Max(sxx + syy, double.Epsilon);
        float angle = Math.Abs(twoSxy) <= 1.0e-6 * scale && Math.Abs(difference) <= 1.0e-6 * scale
            ? 0f
            : (float)(0.5 * Math.Atan2(twoSxy, difference));

        float cos = MathF.Cos(angle), sin = MathF.Sin(angle);
        float major = 0f, minor = 0f;
        for (int i = 0; i < positions.Length; i++)
        {
            Vector3 relative = positions[i] - center;
            float x = Vector3.Dot(relative, e1);
            float y = Vector3.Dot(relative, e2);
            major = MathF.Max(major, MathF.Abs(x * cos + y * sin));
            minor = MathF.Max(minor, MathF.Abs(y * cos - x * sin));
        }

        // The wake's own cross-section (the bounding ellipse shrunk to the frontal area), at 0.9 of which a vertex
        // counts in full toward the wake station below.
        float frontalArea = facing > 1.0e-12 ? (float)facing : 0f;
        float wakeLimit = WakeRadiusFraction * FlowFootprint.WakeScaleFor(frontalArea, MathF.Max(major, MinRadius), MathF.Max(minor, MinRadius));
        float limitMajor = MathF.Max(wakeLimit * major, 1.0e-6f), limitMinor = MathF.Max(wakeLimit * minor, 1.0e-6f);
        // The sheltered side: the plane through every surface that faces downstream (least squares, in the flow
        // frame). A body flying at an angle has that side on a slant. Sums over the mesh with weights that change
        // steadily as the body turns; an earlier version fitted the most downstream vertex of each cell of a grid,
        // and a vertex changing cells moved the plane by metres from one half degree to the next.
        float slope1 = 0f, slope2 = 0f;
        float planeStation = float.NaN;
        if (lee > 1.0e-12 && double.IsFinite(lee))
        {
            double meanX = leeX / lee, meanY = leeY / lee, meanAlong = leeA / lee;
            double cxx = Math.Max(leeXX / lee - meanX * meanX, 0.0), cyy = Math.Max(leeYY / lee - meanY * meanY, 0.0);
            double cxy = leeXY / lee - meanX * meanY;
            double cxa = leeXA / lee - meanX * meanAlong, cya = leeYA / lee - meanY * meanAlong;
            double caa = Math.Max(leeAA / lee - meanAlong * meanAlong, 0.0);
            double spread = LeeRidge * MathF.Max(MathF.Max(major, minor), MinRadius);
            double rxx = cxx + spread * spread, ryy = cyy + spread * spread;
            double determinant = rxx * ryy - cxy * cxy;
            double g1 = 0.0, g2 = 0.0;
            if (determinant > 0.0 && double.IsFinite(determinant))
            {
                g1 = (cxa * ryy - cya * cxy) / determinant;
                g2 = (cya * rxx - cxa * cxy) / determinant;
                double steepness = Math.Sqrt(g1 * g1 + g2 * g2);
                if (!double.IsFinite(steepness))
                {
                    g1 = 0.0;
                    g2 = 0.0;
                }
                else if (steepness > FlowFootprint.MaxWakeSlope)
                {
                    g1 *= FlowFootprint.MaxWakeSlope / steepness;
                    g2 *= FlowFootprint.MaxWakeSlope / steepness;
                }
            }

            // How far the sheltered surfaces lie from that plane, as a spread.
            double residual = caa - 2.0 * (g1 * cxa + g2 * cya) + g1 * g1 * cxx + 2.0 * g1 * g2 * cxy + g2 * g2 * cyy;
            double depth = Math.Sqrt(Math.Max(residual, 0.0));
            double station = meanAlong - g1 * meanX - g2 * meanY - LeeDepth * depth;
            if (double.IsFinite(station))
            {
                slope1 = (float)g1;
                slope2 = (float)g2;
                planeStation = (float)station;
            }
        }

        // The wake station: the rearmost of the vertices at the rim of the wake's cross-section.
        float wakeStation = float.NegativeInfinity;
        float length = front + back;
        for (int i = 0; i < positions.Length; i++)
        {
            Vector3 relative = positions[i] - center;
            float x = Vector3.Dot(relative, e1);
            float y = Vector3.Dot(relative, e2);
            float u = (x * cos + y * sin) / limitMajor, v = (y * cos - x * sin) / limitMinor;
            float radiusSq = u * u + v * v;
            if (radiusSq > WakeRimInner * WakeRimInner)
            {
                float share = MathF.Min((MathF.Sqrt(radiusSq) - WakeRimInner) / (1f - WakeRimInner), 1f);
                float along = Vector3.Dot(relative, flow) - (1f - share) * length;
                if (along > wakeStation) wakeStation = along;
            }
        }

        if (minor > major)
        {
            (major, minor) = (minor, major);
            angle += MathF.PI / 2f;
        }

        while (angle > MathF.PI / 2f) angle -= MathF.PI;
        while (angle <= -MathF.PI / 2f) angle += MathF.PI;

        float bluntness = facing > 1.0e-12 ? (float)(facingSq / facing) : 0f;
        // The slopes along the final axes, and the plane's distance upstream of the wake station at the centre.
        float finalCos = MathF.Cos(angle), finalSin = MathF.Sin(angle);
        float slopeMajor = slope1 * finalCos + slope2 * finalSin, slopeMinor = slope2 * finalCos - slope1 * finalSin;
        float rise = float.IsFinite(wakeStation) && float.IsFinite(planeStation) ? MathF.Max(wakeStation - planeStation, 0f) : 0f;
        return new FlowFootprint(
            front,
            back,
            MathF.Sqrt(crossSq),
            MathF.Max(major, MinRadius),
            MathF.Max(minor, MinRadius),
            angle,
            float.IsFinite(wakeStation) ? wakeStation : 0f,
            frontalArea,
            bluntness,
            slopeMajor,
            slopeMinor,
            rise);
    }
}
