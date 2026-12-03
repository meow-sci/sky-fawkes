using System.Numerics;

namespace FallingStar.Geometry;

/// <summary>
/// Bakes <see cref="FlowExposure"/> for a mesh with three orthographic depth rasterisations, one per axis.
/// </summary>
/// <remarks>
/// For each axis the mesh is rasterised along that axis into a resolution x resolution buffer covering its
/// projected bounds (plus a two-texel border), keeping per texel the maximum and the minimum coordinate along the
/// axis, so +axis and -axis share one pass. A vertex is tested at a normal-offset point (1.5 texel widths along
/// its normal) with a 3x3 percentage-closer filter: a sample is open toward +axis when the test point is at or
/// beyond the stored maximum minus a small bias (and toward -axis, at or below the minimum plus the bias).
/// Samples outside the buffer are open. The offset makes surfaces lying edge-on to the axis read open, surfaces
/// facing away read closed (their own body blocks them) and surfaces behind a wider upstream part read closed.
/// Triangles within ~2 degrees of edge-on are skipped (they only add silhouette, which neighbours already cover,
/// and a zero-thickness edge-on surface shields nothing). Triangles are filled at texel centres with edge
/// functions; triangles thinner than a texel also have their edges walked at half-texel steps, so thin features
/// and sub-texel triangles still write depth.
/// </remarks>
public static class FlowExposureBaker
{
    private const int MinResolution = 8;
    private const int MaxResolution = 2048;
    private const int BorderTexels = 2;
    private const float NormalOffsetTexels = 1.5f;
    private const float DepthBiasTexels = 0.25f;
    private const float EdgeOnCosine = 0.035f;
    private const int FilterTaps = 9;

    /// <param name="mesh">Mesh to bake.</param>
    /// <param name="resolution">Depth buffer size per side; clamped to 8..2048.</param>
    /// <param name="cancellation">Checked before each of the three passes.</param>
    public static FlowExposure Bake(PlasmaMeshData mesh, int resolution = 96, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(mesh);
        cancellation.ThrowIfCancellationRequested();

        int vertexCount = mesh.VertexCount;
        var positive = new byte[vertexCount * 3];
        var negative = new byte[vertexCount * 3];
        if (vertexCount == 0 || mesh.TriangleCount == 0)
        {
            Array.Fill(positive, byte.MaxValue);
            Array.Fill(negative, byte.MaxValue);
            return new FlowExposure(positive, negative);
        }

        var raster = new DepthRaster(mesh, Math.Clamp(resolution, MinResolution, MaxResolution));
        for (int axis = 0; axis < 3; axis++)
        {
            cancellation.ThrowIfCancellationRequested();
            raster.Render(axis);
            raster.Sample(positive, negative);
        }

        return new FlowExposure(positive, negative);
    }

    private static float Component(Vector3 v, int axis) => axis == 0 ? v.X : axis == 1 ? v.Y : v.Z;

    private static byte Openness(int openTaps) => (byte)((openTaps * 255 + FilterTaps / 2) / FilterTaps);

    private sealed class DepthRaster
    {
        private readonly PlasmaMeshData mesh;
        private readonly int size;
        private readonly float[] maxDepth;
        private readonly float[] minDepth;
        private readonly float[] u;
        private readonly float[] v;
        private readonly float[] faceAxisCosine;
        private int axis;
        private int uAxis;
        private int vAxis;
        private float originU;
        private float originV;
        private float inverseCellU;
        private float inverseCellV;
        private float texel;

        public DepthRaster(PlasmaMeshData mesh, int size)
        {
            this.mesh = mesh;
            this.size = size;
            maxDepth = new float[size * size];
            minDepth = new float[size * size];
            u = new float[mesh.VertexCount];
            v = new float[mesh.VertexCount];

            // Unit face normals, stored as absolute components per axis (3 floats per triangle).
            Vector3[] positions = mesh.Positions;
            int[] indices = mesh.Indices;
            faceAxisCosine = new float[indices.Length];
            for (int t = 0; t < indices.Length; t += 3)
            {
                Vector3 p0 = positions[indices[t]];
                Vector3 n = Vector3.Cross(positions[indices[t + 1]] - p0, positions[indices[t + 2]] - p0);
                float length = n.Length();
                if (length > 0f && float.IsFinite(length))
                {
                    n /= length;
                    faceAxisCosine[t] = MathF.Abs(n.X);
                    faceAxisCosine[t + 1] = MathF.Abs(n.Y);
                    faceAxisCosine[t + 2] = MathF.Abs(n.Z);
                }
            }
        }

        public void Render(int depthAxis)
        {
            axis = depthAxis;
            uAxis = (depthAxis + 1) % 3;
            vAxis = (depthAxis + 2) % 3;

            Vector3 boundsMin = mesh.BoundsMin, boundsMax = mesh.BoundsMax;
            Vector3 extent = boundsMax - boundsMin;
            float floorSpan = MathF.Max(MathF.Max(extent.X, MathF.Max(extent.Y, extent.Z)) * 1.0e-3f, 1.0e-6f);
            float spanU = MathF.Max(Component(extent, uAxis), floorSpan);
            float spanV = MathF.Max(Component(extent, vAxis), floorSpan);
            int inner = size - 2 * BorderTexels;
            float cellU = spanU / inner, cellV = spanV / inner;
            inverseCellU = 1f / cellU;
            inverseCellV = 1f / cellV;
            originU = 0.5f * (Component(boundsMin, uAxis) + Component(boundsMax, uAxis)) - 0.5f * size * cellU;
            originV = 0.5f * (Component(boundsMin, vAxis) + Component(boundsMax, vAxis)) - 0.5f * size * cellV;
            texel = MathF.Max(cellU, cellV);

            Vector3[] positions = mesh.Positions;
            for (int i = 0; i < positions.Length; i++)
            {
                u[i] = (Component(positions[i], uAxis) - originU) * inverseCellU;
                v[i] = (Component(positions[i], vAxis) - originV) * inverseCellV;
            }

            Array.Fill(maxDepth, float.NegativeInfinity);
            Array.Fill(minDepth, float.PositiveInfinity);

            int[] indices = mesh.Indices;
            for (int t = 0; t < indices.Length; t += 3)
            {
                if (faceAxisCosine[t + depthAxis] < EdgeOnCosine)
                {
                    continue;
                }

                int a = indices[t], b = indices[t + 1], c = indices[t + 2];
                Triangle(
                    u[a], v[a], Component(positions[a], depthAxis),
                    u[b], v[b], Component(positions[b], depthAxis),
                    u[c], v[c], Component(positions[c], depthAxis));
            }
        }

        public void Sample(byte[] positive, byte[] negative)
        {
            Vector3[] positions = mesh.Positions;
            Vector3[] normals = mesh.Normals;
            float offset = NormalOffsetTexels * texel;
            float bias = DepthBiasTexels * texel;
            for (int i = 0; i < positions.Length; i++)
            {
                Vector3 test = positions[i] + normals[i] * offset;
                int ci = (int)MathF.Floor((Component(test, uAxis) - originU) * inverseCellU);
                int cj = (int)MathF.Floor((Component(test, vAxis) - originV) * inverseCellV);
                float depth = Component(test, axis);
                int openPositive = 0, openNegative = 0;
                for (int j = cj - 1; j <= cj + 1; j++)
                {
                    for (int k = ci - 1; k <= ci + 1; k++)
                    {
                        if ((uint)j >= (uint)size || (uint)k >= (uint)size)
                        {
                            openPositive++;
                            openNegative++;
                            continue;
                        }

                        int texelIndex = j * size + k;
                        if (depth >= maxDepth[texelIndex] - bias) openPositive++;
                        if (depth <= minDepth[texelIndex] + bias) openNegative++;
                    }
                }

                positive[3 * i + axis] = Openness(openPositive);
                negative[3 * i + axis] = Openness(openNegative);
            }
        }

        private void Triangle(float ax, float ay, float ad, float bx, float by, float bd, float cx, float cy, float cd)
        {
            float area = (bx - ax) * (cy - ay) - (by - ay) * (cx - ax);
            if (!float.IsFinite(area))
            {
                return;
            }

            if (area != 0f)
            {
                int i0 = Math.Max(0, (int)MathF.Ceiling(MathF.Min(ax, MathF.Min(bx, cx)) - 0.5f));
                int i1 = Math.Min(size - 1, (int)MathF.Floor(MathF.Max(ax, MathF.Max(bx, cx)) - 0.5f));
                int j0 = Math.Max(0, (int)MathF.Ceiling(MathF.Min(ay, MathF.Min(by, cy)) - 0.5f));
                int j1 = Math.Min(size - 1, (int)MathF.Floor(MathF.Max(ay, MathF.Max(by, cy)) - 0.5f));
                float inverseArea = 1f / area;
                for (int j = j0; j <= j1; j++)
                {
                    float py = j + 0.5f;
                    for (int i = i0; i <= i1; i++)
                    {
                        float px = i + 0.5f;
                        float w0 = ((bx - px) * (cy - py) - (by - py) * (cx - px)) * inverseArea;
                        float w1 = ((cx - px) * (ay - py) - (cy - py) * (ax - px)) * inverseArea;
                        float w2 = 1f - w0 - w1;
                        if (w0 < 0f || w1 < 0f || w2 < 0f)
                        {
                            continue;
                        }

                        Write(j * size + i, w0 * ad + w1 * bd + w2 * cd);
                    }
                }
            }

            // Thin or sub-texel triangles: walk the edges too, so they always leave depth behind.
            float abSq = (bx - ax) * (bx - ax) + (by - ay) * (by - ay);
            float bcSq = (cx - bx) * (cx - bx) + (cy - by) * (cy - by);
            float caSq = (ax - cx) * (ax - cx) + (ay - cy) * (ay - cy);
            float longest = MathF.Sqrt(MathF.Max(abSq, MathF.Max(bcSq, caSq)));
            if (!(MathF.Abs(area) >= longest))
            {
                Edge(ax, ay, ad, bx, by, bd);
                Edge(bx, by, bd, cx, cy, cd);
                Edge(cx, cy, cd, ax, ay, ad);
            }
        }

        private void Edge(float ax, float ay, float ad, float bx, float by, float bd)
        {
            float dx = bx - ax, dy = by - ay, dd = bd - ad;
            float length = MathF.Max(MathF.Abs(dx), MathF.Abs(dy));
            int steps = Math.Clamp((int)MathF.Ceiling(length * 2f), 1, 4 * size);
            float step = 1f / steps;
            for (int s = 0; s <= steps; s++)
            {
                float f = s * step;
                int i = (int)MathF.Floor(ax + dx * f);
                int j = (int)MathF.Floor(ay + dy * f);
                if ((uint)i < (uint)size && (uint)j < (uint)size)
                {
                    Write(j * size + i, ad + dd * f);
                }
            }
        }

        private void Write(int index, float depth)
        {
            if (depth > maxDepth[index]) maxDepth[index] = depth;
            if (depth < minDepth[index]) minDepth[index] = depth;
        }
    }
}
