using System.Buffers;
using System.Numerics;

namespace SkyFawkes.Geometry;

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
/// <param name="WakeStation">Position along the flow (from the centre) behind which no wake starts: the most
/// downstream vertex among those at the rim of the wake's cross-section, which is the MajorRadius x MinorRadius
/// ellipse shrunk by <see cref="WakeScale"/>. A vertex counts in full outside 0.9 of that cross-section and not at
/// all inside 0.54 of it; in between it counts as if it lay upstream by a share of the body's length, so the
/// station follows a turning body without a jump.</param>
/// <param name="WakeSlopeMajor">Tilt of the body's sheltered side, which the wake leaves all along: metres along
/// the flow per metre across it in the direction of the major axis. 0 for a body flying along an axis of symmetry,
/// about the cotangent of the angle between a slender body and the flow otherwise; the slope's magnitude is at
/// most <see cref="MaxWakeSlope"/>. It is the least-squares plane through every surface that faces downstream,
/// weighted by its area, its facing and its openness downstream: sums over the whole mesh, so it too follows a
/// turning body steadily.</param>
/// <param name="WakeSlopeMinor">The same in the direction of the minor axis (e2 cos - e1 sin).</param>
/// <param name="WakeRise">How far upstream of <see cref="WakeStation"/> the plane with those slopes crosses the
/// flow axis through the centre (&gt;= 0, metres). The wake leaves the body on that plane, and nowhere behind
/// WakeStation. The plane lies upstream of the fitted one by the spread of the sheltered surfaces about
/// it: on the sheltered side of a hull, and in the hollow of a craft whose sheltered side is not flat (a cross, a
/// V), whose trailing parts then stand inside the wake instead of leaving a gap in front of it.</param>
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
/// <remarks>
/// The runtime calls this on the game's main thread whenever a glowing vehicle has turned half a degree to the
/// flow, so a tumbling craft of many parts pays for it nearly every frame. It makes three passes over the vertices,
/// and the later two need what the first already worked out for each vertex (where it lies in the flow's frame),
/// so the first pass keeps those three numbers a vertex in an array borrowed from the pool and the others read
/// them. Every sum still adds the same terms in the same order: the result is the one separate passes give, to
/// the bit (tests/core checks it against the routine this replaced).
/// </remarks>
public static class FlowFootprintCalculator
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

    /// <param name="mesh">Mesh to measure.</param>
    /// <param name="flowDirection">Direction pointing DOWNSTREAM in mesh space. Normalised here; a zero or
    /// non-finite vector falls back to +Z.</param>
    /// <param name="exposure">Optional baked exposure weighting <see cref="FlowFootprint.FrontalArea"/> and
    /// <see cref="FlowFootprint.Bluntness"/> exactly like the shader's sfExposure; null means fully open.</param>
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

        int count = mesh.Positions.Length;
        float[] scratch = ArrayPool<float>.Shared.Rent(3 * count);
        try
        {
            return Measure(mesh, flowDirection, exposure, scratch.AsSpan(0, count), scratch.AsSpan(count, count), scratch.AsSpan(2 * count, count));
        }
        finally
        {
            ArrayPool<float>.Shared.Return(scratch);
        }
    }

    /// <param name="acrossX">Filled here: each vertex's place along e1 of the flow's frame, from the centre.</param>
    /// <param name="acrossY">The same along e2.</param>
    /// <param name="alongs">The same along the flow.</param>
    private static FlowFootprint Measure(PlasmaMeshData mesh, Vector3 flowDirection, FlowExposure? exposure, Span<float> acrossX,
        Span<float> acrossY, Span<float> alongs)
    {
        Vector3 flow = MeshMath.NormalizeOrUnitZ(flowDirection);
        FlowFrame.Compute(flow, out Vector3 e1, out Vector3 e2);
        Vector3 upstream = -flow;
        Vector3 center = mesh.Center;
        Vector3[] positions = mesh.Positions;
        Vector3[] normals = mesh.Normals;
        float[] areas = mesh.VertexAreas;

        // Exposure blend weights, as sfExposure: squared upstream components pick +axis or -axis bytes. Toward
        // upstream each axis reads the bytes of the sign upstream has along it, toward downstream the other ones.
        Vector3 square = upstream * upstream;
        bool pickX = upstream.X >= 0f, pickY = upstream.Y >= 0f, pickZ = upstream.Z >= 0f;
        byte[]? positive = exposure?.Positive, negative = exposure?.Negative;
        byte[]? upX = pickX ? positive : negative, upY = pickY ? positive : negative, upZ = pickZ ? positive : negative;
        byte[]? downX = pickX ? negative : positive, downY = pickY ? negative : positive, downZ = pickZ ? negative : positive;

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
            acrossX[i] = x;
            acrossY[i] = y;
            alongs[i] = along;
            front = MathF.Max(front, -along);
            back = MathF.Max(back, along);
            crossSq = MathF.Max(crossSq, (relative - flow * along).LengthSquared());
            sxx += (double)x * x;
            syy += (double)y * y;
            sxy += (double)x * y;

            // A surface faces upstream or downstream, never both, and how much it faces upstream is how much it
            // faces downstream with the sign turned: every product of the one is the other's negated, and so is
            // every sum of them.
            float away = Vector3.Dot(normals[i], flow);
            if (away < 0f)
            {
                float c = -away;
                float open = 1f;
                if (upX is not null)
                {
                    int o = 3 * i;
                    open = (square.X * upX[o] + square.Y * upY![o + 1] + square.Z * upZ![o + 2]) / 255f;
                }

                double weight = (double)areas[i] * open;
                facing += weight * c;
                facingSq += weight * c * c;
            }
            else if (away > 0f && float.IsFinite(along))
            {
                // Openness toward downstream: the bytes of the opposite signs.
                float open = 1f;
                if (downX is not null)
                {
                    int o = 3 * i;
                    open = (square.X * downX[o] + square.Y * downY![o + 1] + square.Z * downZ![o + 2]) / 255f;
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
        for (int i = 0; i < acrossX.Length; i++)
        {
            float x = acrossX[i], y = acrossY[i];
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
        for (int i = 0; i < acrossX.Length; i++)
        {
            float x = acrossX[i], y = acrossY[i];
            float u = (x * cos + y * sin) / limitMajor, v = (y * cos - x * sin) / limitMinor;
            float radiusSq = u * u + v * v;
            if (radiusSq > WakeRimInner * WakeRimInner)
            {
                float share = MathF.Min((MathF.Sqrt(radiusSq) - WakeRimInner) / (1f - WakeRimInner), 1f);
                float along = alongs[i] - (1f - share) * length;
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
