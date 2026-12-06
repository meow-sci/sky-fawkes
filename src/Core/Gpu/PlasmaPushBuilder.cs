using System.Numerics;
using SkyFawkes.Physics;

namespace SkyFawkes.Gpu;

/// <summary>Builds the push-constant block for each of the four draws of a vehicle in one view.</summary>
public static class PlasmaPushBuilder
{
    /// <summary>Streamlines round the wake column (SF_WAKE_SEGMENTS in PlasmaCore.glsl).</summary>
    public const int WakeSegments = 32;

    /// <summary>Quads along one streamline of the wake column (SF_WAKE_RINGS).</summary>
    public const int WakeRings = 48;

    /// <summary>Corners of the wake lattice's triangles, six to a quad: the index count of the wake draw
    /// (SF_WAKE_VERTEX_COUNT).</summary>
    public const int WakeVertexCount = WakeSegments * WakeRings * 6;

    /// <summary>Points of the wake lattice: every streamline at every ring, the first and the last included
    /// (SF_WAKE_POINT_COUNT). The vertex stage runs once for each of these, not once for each corner.</summary>
    public const int WakePointCount = WakeSegments * (WakeRings + 1);

    /// <summary>Vertices per spark instance: three streaks (the spark and two shower pieces), each a quad of two
    /// triangles (SF_SPARK_VERTEX_COUNT in PlasmaSparks.glsl).</summary>
    public const int SparkVertexCount = 18;

    /// <summary>Vertices per streamer instance: a ribbon of eight quads of two triangles (SF_STREAMER_VERTEX_COUNT in
    /// PlasmaStreamers.glsl).</summary>
    public const int StreamerVertexCount = 8 * 6;

    /// <summary>
    /// A streamer stands for a column of gas about as deep as it is wide, and thin gas glows in proportion to its
    /// depth. The effect as a whole is scaled to the craft, so that depth is measured against the craft's width
    /// across the flow (the geometric mean of the wake column's semi-axes): a streamer's radiance is the wake's
    /// times its root half-width over this share of that width, within the two limits. A hull with many narrow
    /// streamers and one with few wide ones then trail wakes of the same brightness.
    /// </summary>
    public const float StreamerWidthShare = 0.25f;

    public const float StreamerThinnest = 0.35f;

    public const float StreamerThickest = 2.5f;

    /// <summary>Height of a streamer's root above the surface, in root half-widths.</summary>
    public const float StreamerLift = 0.3f;

    /// <summary>
    /// The triangles of the wake lattice as indices of its points (<c>sfWakeLatticeVertex</c> in PlasmaCore.glsl:
    /// point = ring * <see cref="WakeSegments"/> + streamline). Quad by quad, ring by ring, each quad as the two
    /// triangles (0,0) (1,0) (0,1) and (0,1) (1,0) (1,1) in (streamline, ring): the corners <c>sfWakeVertex</c>
    /// generates without an index buffer, in the same order, so the triangles and the order they are blended in
    /// are the same either way.
    /// </summary>
    public static int[] WakeLatticeIndices()
    {
        var indices = new int[WakeVertexCount];
        int next = 0;
        for (int ring = 0; ring < WakeRings; ring++)
        {
            int near = ring * WakeSegments;
            int far = near + WakeSegments;
            for (int segment = 0; segment < WakeSegments; segment++)
            {
                // The last streamline's quads close the tube on the first.
                int beside = segment + 1 == WakeSegments ? 0 : segment + 1;
                indices[next++] = near + segment;
                indices[next++] = near + beside;
                indices[next++] = far + segment;
                indices[next++] = far + segment;
                indices[next++] = near + beside;
                indices[next++] = far + beside;
            }
        }

        return indices;
    }

    /// <summary>
    /// The sheath draw: the hull mesh, instanced <paramref name="layers"/> times (skin + shells).
    /// </summary>
    /// <param name="frame">Per-vehicle frame parameters.</param>
    /// <param name="meshToClip">Row-vector mesh-frame to clip-space matrix of the view.</param>
    /// <param name="cameraInMeshFrame">Camera position in the mesh frame.</param>
    /// <param name="radianceScale">Per-view brightness factor (fades, user intensity).</param>
    /// <param name="layers">Instance count for this view, 2..15.</param>
    public static PlasmaPush Sheath(in PlasmaFrameParams frame, in Matrix4x4 meshToClip, Vector3 cameraInMeshFrame, float radianceScale, int layers)
    {
        PlasmaPush push = Common(frame, meshToClip, cameraInMeshFrame, radianceScale, layers);
        // The sheath has no trail of its own: what leaves the hull is the streamers'.
        push.FlowTrail.W = 0f;
        push.Body = new Vector4(MathF.Max(frame.ReferenceRadius, 1e-3f), frame.FrontExtent, DrawnStandoff(frame), 0f);
        return push;
    }

    /// <summary>
    /// The wake draw: the lattice (<see cref="WakeLatticeIndices"/>), instanced <paramref name="tubes"/> times.
    /// </summary>
    /// <param name="fromInside">The camera sits inside this vehicle (the view from its cabin): the length is passed as
    /// a negative number (<see cref="TrailLength"/>), and the shaders then leave out the rules that dim gas next to the
    /// camera.</param>
    public static PlasmaPush Wake(in PlasmaFrameParams frame, in Matrix4x4 meshToClip, Vector3 cameraInMeshFrame, float radianceScale, int tubes,
        bool fromInside = false)
    {
        PlasmaPush push = Common(frame, meshToClip, cameraInMeshFrame, radianceScale * TrailBrightness(frame), tubes + 1);
        push.FlowTrail.W = TrailLength(frame.WakeLength, fromInside);
        float major = MathF.Max(frame.WakeMajor, 1e-3f);
        push.Body = new Vector4(major, MathF.Max(frame.WakeMinor, 1e-3f), frame.WakeAngle, frame.WakeStation);
        // The wake has no skin, so the hull colour's place carries where the wake leaves the body.
        push.Hull = PlasmaPacking.PackWakeLeave(frame.WakeSlopeMajor, frame.WakeSlopeMinor, frame.WakeRise / major);
        return push;
    }

    /// <summary>The smallest length passed for a trail seen from inside its vehicle, so that the sign still says so
    /// when the length is 0 (a negative zero compares equal to zero in the shaders).</summary>
    public const float LeastTrailFromInside = 1e-6f;

    /// <summary>
    /// The trail's length as the wake and streamer draws carry it (<c>uFlowTrail.w</c>): the length drawn, not negative,
    /// or its negative, at least <see cref="LeastTrailFromInside"/> long, when <paramref name="fromInside"/> (the
    /// shaders' <c>sfFromInside</c> and <c>sfTrailLength</c>).
    /// </summary>
    public static float TrailLength(float length, bool fromInside)
    {
        float drawn = float.IsFinite(length) ? MathF.Max(length, 0f) : 0f;
        return fromInside ? -MathF.Max(drawn, LeastTrailFromInside) : drawn;
    }

    /// <summary>
    /// The streamer draw: <see cref="StreamerVertexCount"/> generated vertices per instance, one instance per root,
    /// with the mesh's vertex stream bound at instance rate. Body is (wake major semi-axis, root half-width, root
    /// height above the surface, gather).
    /// </summary>
    /// <param name="halfWidth">Half-width of a streamer where it leaves the hull, m: of the order of the distance
    /// between the roots drawn.</param>
    /// <param name="fromInside">The camera sits inside this vehicle, as for <see cref="Wake"/>.</param>
    public static PlasmaPush Streamers(in PlasmaFrameParams frame, in Matrix4x4 meshToClip, Vector3 cameraInMeshFrame, float radianceScale,
        float halfWidth, bool fromInside = false)
    {
        float width = float.IsFinite(halfWidth) ? Math.Clamp(halfWidth, 1e-3f, 1e3f) : 1e-3f;
        float major = MathF.Max(frame.WakeMajor, 1e-3f);
        float minor = Math.Clamp(frame.WakeMinor, 1e-3f, major);
        float across = MathF.Sqrt(major * minor);
        float thickness = float.IsFinite(across) ? Math.Clamp(width / (StreamerWidthShare * across), StreamerThinnest, StreamerThickest) : 1f;
        // The layer bits of the tuning word mean nothing to the streamer stages; 2 is the smallest value they hold.
        PlasmaPush push = Common(frame, meshToClip, cameraInMeshFrame, radianceScale * thickness * TrailBrightness(frame), 2);
        push.FlowTrail.W = TrailLength(frame.StreamerLength, fromInside);
        float gather = float.IsFinite(frame.Gather) ? Math.Clamp(frame.Gather, 0f, 1f) : 0f;
        push.Body = new Vector4(major, width, StreamerLift * width, gather);
        // No hull to light here either.
        push.Hull = 0u;
        return push;
    }

    /// <summary>
    /// The spark draw: <see cref="SparkVertexCount"/> generated vertices per instance, one instance per emitter, with
    /// the mesh's vertex stream bound at instance rate. Body is (reference radius, pixel size, standoff, spark rate);
    /// FlowTrail.W is the spark-length setting and the hull colour's place the spark-size setting, as the bits of a
    /// float (both 0..10), and the radiance is scaled by the spark-brightness setting.
    /// </summary>
    /// <param name="pixelSize">The size of one pixel of the view at clip w = 1, m (1 / focal length in pixels): the
    /// stage keeps a streak at least about a pixel wide.</param>
    public static PlasmaPush Sparks(in PlasmaFrameParams frame, in Matrix4x4 meshToClip, Vector3 cameraInMeshFrame, float radianceScale,
        float pixelSize)
    {
        // The layer bits of the tuning word mean nothing to the spark stages; 2 is the smallest value they hold.
        PlasmaPush push = Common(frame, meshToClip, cameraInMeshFrame, radianceScale * Multiplier(frame.SparkBrightness), 2);
        push.FlowTrail.W = Multiplier(frame.SparkLength);
        float rate = float.IsFinite(frame.SparkRate) ? Math.Clamp(frame.SparkRate, 0f, LookTuning.MaxSparkRate) : 0f;
        float pixel = float.IsFinite(pixelSize) ? Math.Clamp(pixelSize, 0f, 1f) : 0f;
        push.Body = new Vector4(MathF.Max(frame.ReferenceRadius, 1e-3f), pixel, MathF.Max(frame.Standoff, 0f), rate);
        push.Hull = BitConverter.SingleToUInt32Bits(Multiplier(frame.SparkSize));
        return push;
    }

    /// <summary>The sheath's standoff as drawn: the frame's, times the shock-thickness setting (0.5..2).</summary>
    public static float DrawnStandoff(in PlasmaFrameParams frame)
    {
        float thickness = float.IsFinite(frame.ShockThickness)
            ? Math.Clamp(frame.ShockThickness, LookSettings.MinShockThickness, LookSettings.MaxShockThickness)
            : 1f;
        return MathF.Max(frame.Standoff, 0f) * thickness;
    }

    /// <summary>The wake column's and the streamers' radiance over the frame's wake radiance (0..10).</summary>
    public static float TrailBrightness(in PlasmaFrameParams frame) => Multiplier(frame.TrailBrightness);

    /// <summary>A look multiplier held to 0..10; not finite, it is the calibrated 1.</summary>
    private static float Multiplier(float value) =>
        float.IsFinite(value) ? Math.Clamp(value, 0f, LookSettings.MaxMultiplier) : 1f;

    private static PlasmaPush Common(in PlasmaFrameParams frame, in Matrix4x4 meshToClip, Vector3 cameraInMeshFrame, float radianceScale, int layers)
    {
        float scale = float.IsFinite(radianceScale) ? MathF.Max(radianceScale, 0f) : 0f;
        Vector3 flow = frame.FlowDirection;
        float length = flow.Length();
        flow = length > 1e-6f && float.IsFinite(length) ? flow / length : Vector3.UnitZ;

        PlasmaPush push;
        push.ModelToClip = meshToClip;
        push.CamPhase = new Vector4(cameraInMeshFrame, frame.Phase);
        push.FlowTrail = new Vector4(flow, 0f);
        push.Body = default;
        push.Shock = PlasmaPacking.PackRadiance(frame.ShockRadiance * scale);
        push.Wake = PlasmaPacking.PackRadiance(frame.WakeRadiance * scale);
        push.Hull = PlasmaPacking.PackRadiance(frame.HullRadiance * scale);
        push.Tune = PlasmaPacking.PackTune(layers, frame.Raggedness, frame.StreakContrast, frame.TrailCut, frame.Seed);
        return push;
    }
}
