using System.Numerics;

namespace FallingStar.Geometry;

/// <summary>
/// Shape of a mesh relative to a flow direction, measured about <see cref="PlasmaMeshData.Center"/> (metres).
/// </summary>
/// <param name="FrontExtent">How far the mesh reaches upstream of the centre (&gt;= 0).</param>
/// <param name="BackExtent">How far the mesh reaches downstream of the centre (&gt;= 0).</param>
/// <param name="CrossRadius">Largest distance of any vertex from the flow axis through the centre.</param>
/// <param name="MajorRadius">Major semi-axis of the cross-section seen along the flow (&gt;= 1e-3).</param>
/// <param name="MinorRadius">Minor semi-axis of that cross-section (&gt;= 1e-3, &lt;= MajorRadius).</param>
/// <param name="MajorAngle">Angle of the major axis from the <see cref="FlowFrame"/> e1 toward e2, radians in
/// (-pi/2, pi/2]; the axis direction is e1 cos + e2 sin.</param>
/// <param name="WakeStation">Position along the flow (from the centre) where the wake leaves the body: the most
/// downstream vertex among those outside 0.9 of the wake's cross-section, which is the MajorRadius x MinorRadius
/// ellipse shrunk by <see cref="WakeScale"/>.</param>
/// <param name="WakeSlopeMajor">Tilt of the body's sheltered side, which the wake leaves all along: metres along
/// the flow per metre across it in the direction of the major axis. 0 for a body flying along an axis of symmetry,
/// about the cotangent of the angle between a slender body and the flow otherwise; the slope's magnitude is at
/// most <see cref="MaxWakeSlope"/>.</param>
/// <param name="WakeSlopeMinor">The same in the direction of the minor axis (e2 cos - e1 sin).</param>
/// <param name="WakeRise">How far upstream of <see cref="WakeStation"/> the plane with those slopes crosses the
/// flow axis through the centre (&gt;= 0, metres). The wake leaves the body on that plane, and nowhere behind
/// WakeStation.</param>
/// <param name="FrontalArea">Exposed projected area facing the flow (square metres).</param>
/// <param name="Bluntness">Area-and-exposure-weighted mean of the facing cosine over the windward surface:
/// about 2/3 for a sphere, near 1 for a flat face square to the flow, small for a sharp cone or an edge-on
/// plate; 0 when nothing faces the flow.</param>
public readonly record struct FlowFootprint(
    float FrontExtent,
    float BackExtent,
    float CrossRadius,
    float MajorRadius,
    float MinorRadius,
    float MajorAngle,
    float WakeStation,
    float FrontalArea,
    float Bluntness,
    float WakeSlopeMajor = 0f,
    float WakeSlopeMinor = 0f,
    float WakeRise = 0f)
{
    /// <summary>Largest magnitude of the wake's slope (about 76 degrees between the start plane and the flow's normal).</summary>
    public const float MaxWakeSlope = 4f;

    /// <summary>Smallest <see cref="BodyRadius"/> as a fraction of <see cref="CrossRadius"/>.</summary>
    public const float MinBodyFraction = 0.25f;

    /// <summary>Smallest <see cref="WakeScale"/>.</summary>
    public const float MinWakeScale = 0.35f;

    /// <summary>
    /// Radius of the disc with the body's frontal area, kept within [0.25, 1] x <see cref="CrossRadius"/>: the size
    /// of the body as the flow meets it. A fin, wing or panel seen edge-on adds span to CrossRadius but hardly any
    /// area, so it does not inflate this. Equal to CrossRadius for a body of revolution flying along its axis.
    /// </summary>
    public float BodyRadius
    {
        get
        {
            float cross = float.IsFinite(CrossRadius) && CrossRadius > 0f ? CrossRadius : 0f;
            float disc = float.IsFinite(FrontalArea) && FrontalArea > 0f ? MathF.Sqrt(FrontalArea / MathF.PI) : 0f;
            return MathF.Min(MathF.Max(disc, MinBodyFraction * cross), cross);
        }
    }

    /// <summary>
    /// Factor in [0.35, 1] that shrinks the bounding cross-section ellipse (<see cref="MajorRadius"/> x
    /// <see cref="MinorRadius"/>) to the body's frontal area: the wake column keeps the body's proportions but takes
    /// the size of what actually blocks the flow. 1 for a compact body.
    /// </summary>
    public float WakeScale => WakeScaleFor(FrontalArea, MajorRadius, MinorRadius);

    internal static float WakeScaleFor(float frontalArea, float major, float minor)
    {
        float ellipse = MathF.PI * major * minor;
        if (!(ellipse > 0f) || !float.IsFinite(ellipse) || !(frontalArea > 0f) || !float.IsFinite(frontalArea))
        {
            return frontalArea > 0f ? 1f : MinWakeScale;
        }

        return Math.Clamp(MathF.Sqrt(frontalArea / ellipse), MinWakeScale, 1f);
    }
}

/// <summary>Exact footprint of a mesh for a flow direction (plain loops over the vertices; cache the result).</summary>
public static class FlowFootprintCalculator
{
    private const float MinRadius = 1.0e-3f;
    private const float WakeRadiusFraction = 0.9f;

    /// <summary>Cells along each side of the grid that samples the body's sheltered side.</summary>
    private const int LeeCells = 8;

    /// <summary>Pull of the sheltered side's slope toward level, as a spread of that fraction of the major radius:
    /// a body with no width in one direction has no slope in it.</summary>
    private const float LeeRidge = 0.05f;

    /// <param name="mesh">Mesh to measure.</param>
    /// <param name="flowDirection">Direction pointing DOWNSTREAM in mesh space. Normalised here; a zero or
    /// non-finite vector falls back to +Z.</param>
    /// <param name="exposure">Optional baked exposure weighting <see cref="FlowFootprint.FrontalArea"/> and
    /// <see cref="FlowFootprint.Bluntness"/> exactly like the shader's fsExposure; null means fully open.</param>
    /// <exception cref="ArgumentException">The exposure was baked for a different vertex count.</exception>
    public static FlowFootprint Compute(PlasmaMeshData mesh, Vector3 flowDirection, FlowExposure? exposure = null)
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

        // Exposure blend weights, as fsExposure: squared upstream components pick +axis or -axis bytes.
        Vector3 square = upstream * upstream;
        bool pickX = upstream.X >= 0f, pickY = upstream.Y >= 0f, pickZ = upstream.Z >= 0f;

        float front = 0f, back = 0f, crossSq = 0f;
        double sxx = 0.0, syy = 0.0, sxy = 0.0;
        double facing = 0.0, facingSq = 0.0;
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

        // The wake leaves the body at the rearmost point of its widest sections: the vertices outside 0.9 of the
        // wake's own cross-section (the bounding ellipse shrunk to the frontal area).
        float frontalArea = facing > 1.0e-12 ? (float)facing : 0f;
        float wakeLimit = WakeRadiusFraction * FlowFootprint.WakeScaleFor(frontalArea, MathF.Max(major, MinRadius), MathF.Max(minor, MinRadius));
        float limitMajor = MathF.Max(wakeLimit * major, 1.0e-6f), limitMinor = MathF.Max(wakeLimit * minor, 1.0e-6f);
        // The sheltered side: the most downstream vertex in each cell of a grid over the cross-section, and the plane
        // through those (least squares, in the flow frame). A body flying at an angle has that side on a slant.
        Span<float> cellAlong = stackalloc float[LeeCells * LeeCells];
        Span<float> cellX = stackalloc float[LeeCells * LeeCells];
        Span<float> cellY = stackalloc float[LeeCells * LeeCells];
        cellAlong.Fill(float.NegativeInfinity);
        float cellsPerMajor = 0.5f * LeeCells / MathF.Max(major, MinRadius), cellsPerMinor = 0.5f * LeeCells / MathF.Max(minor, MinRadius);
        for (int i = 0; i < positions.Length; i++)
        {
            Vector3 relative = positions[i] - center;
            float x = Vector3.Dot(relative, e1);
            float y = Vector3.Dot(relative, e2);
            float along = Vector3.Dot(relative, flow);
            if (!float.IsFinite(along)) continue;
            int iu = Math.Clamp((int)((x * cos + y * sin) * cellsPerMajor + 0.5f * LeeCells), 0, LeeCells - 1);
            int iv = Math.Clamp((int)((y * cos - x * sin) * cellsPerMinor + 0.5f * LeeCells), 0, LeeCells - 1);
            int cell = iv * LeeCells + iu;
            if (along > cellAlong[cell])
            {
                cellAlong[cell] = along;
                cellX[cell] = x;
                cellY[cell] = y;
            }
        }

        int cells = 0;
        double meanX = 0.0, meanY = 0.0, meanAlong = 0.0;
        for (int c = 0; c < cellAlong.Length; c++)
        {
            if (float.IsNegativeInfinity(cellAlong[c])) continue;
            cells++;
            meanX += cellX[c];
            meanY += cellY[c];
            meanAlong += cellAlong[c];
        }

        float slope1 = 0f, slope2 = 0f;
        if (cells >= 3)
        {
            meanX /= cells;
            meanY /= cells;
            meanAlong /= cells;
            double lxx = 0.0, lyy = 0.0, lxy = 0.0, lxa = 0.0, lya = 0.0;
            for (int c = 0; c < cellAlong.Length; c++)
            {
                if (float.IsNegativeInfinity(cellAlong[c])) continue;
                double dx = cellX[c] - meanX, dy = cellY[c] - meanY, da = cellAlong[c] - meanAlong;
                lxx += dx * dx;
                lyy += dy * dy;
                lxy += dx * dy;
                lxa += dx * da;
                lya += dy * da;
            }

            double spread = LeeRidge * MathF.Max(MathF.Max(major, minor), MinRadius);
            double ridge = cells * spread * spread;
            lxx += ridge;
            lyy += ridge;
            double determinant = lxx * lyy - lxy * lxy;
            if (determinant > 0.0 && double.IsFinite(determinant))
            {
                double g1 = (lxa * lyy - lya * lxy) / determinant, g2 = (lya * lxx - lxa * lxy) / determinant;
                double steepness = Math.Sqrt(g1 * g1 + g2 * g2);
                if (double.IsFinite(steepness))
                {
                    double keep = steepness > FlowFootprint.MaxWakeSlope ? FlowFootprint.MaxWakeSlope / steepness : 1.0;
                    slope1 = (float)(g1 * keep);
                    slope2 = (float)(g2 * keep);
                }
            }
        }

        // The wake station, and the same measured from the slanted plane: where that plane has to pass the centre
        // to touch the rearmost of those vertices.
        float wakeStation = float.NegativeInfinity, planeStation = float.NegativeInfinity;
        for (int i = 0; i < positions.Length; i++)
        {
            Vector3 relative = positions[i] - center;
            float x = Vector3.Dot(relative, e1);
            float y = Vector3.Dot(relative, e2);
            float u = (x * cos + y * sin) / limitMajor, v = (y * cos - x * sin) / limitMinor;
            if (u * u + v * v >= 1f)
            {
                float along = Vector3.Dot(relative, flow);
                wakeStation = MathF.Max(wakeStation, along);
                planeStation = MathF.Max(planeStation, along - slope1 * x - slope2 * y);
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
