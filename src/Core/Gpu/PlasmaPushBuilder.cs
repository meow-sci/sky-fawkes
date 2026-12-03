using System.Numerics;

namespace FallingStar.Gpu;

/// <summary>Builds the push-constant block for each of the three draws of a vehicle in one view.</summary>
public static class PlasmaPushBuilder
{
    /// <summary>Vertices of the generated wake lattice (FS_WAKE_VERTEX_COUNT in PlasmaCore.glsl).</summary>
    public const int WakeVertexCount = 24 * 20 * 6;

    /// <summary>Vertices per spark instance: three streaks (the spark and two shower pieces), each a quad of two
    /// triangles (FS_SPARK_VERTEX_COUNT in PlasmaSparks.glsl).</summary>
    public const int SparkVertexCount = 18;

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
        push.FlowTrail.W = MathF.Max(frame.FlankLength, 0f);
        float gather = float.IsFinite(frame.Gather) ? Math.Clamp(frame.Gather, 0f, 1f) : 0f;
        push.Body = new Vector4(MathF.Max(frame.ReferenceRadius, 1e-3f), frame.FrontExtent, MathF.Max(frame.Standoff, 0f), gather);
        return push;
    }

    /// <summary>
    /// The wake draw: <see cref="WakeVertexCount"/> generated vertices, instanced <paramref name="tubes"/> times.
    /// </summary>
    public static PlasmaPush Wake(in PlasmaFrameParams frame, in Matrix4x4 meshToClip, Vector3 cameraInMeshFrame, float radianceScale, int tubes)
    {
        PlasmaPush push = Common(frame, meshToClip, cameraInMeshFrame, radianceScale, tubes + 1);
        push.FlowTrail.W = MathF.Max(frame.WakeLength, 0f);
        float major = MathF.Max(frame.WakeMajor, 1e-3f);
        push.Body = new Vector4(major, MathF.Max(frame.WakeMinor, 1e-3f), frame.WakeAngle, frame.WakeStation);
        // The wake has no skin, so the hull colour's place carries where the wake leaves the body.
        push.Hull = PlasmaPacking.PackWakeLeave(frame.WakeSlopeMajor, frame.WakeSlopeMinor, frame.WakeRise / major);
        return push;
    }

    /// <summary>
    /// The spark draw: <see cref="SparkVertexCount"/> generated vertices per instance, one instance per emitter, with
    /// the mesh's vertex stream bound at instance rate. Body is (reference radius, pixel size, standoff, spark rate).
    /// </summary>
    /// <param name="pixelSize">The size of one pixel of the view at clip w = 1, m (1 / focal length in pixels): the
    /// stage keeps a streak at least about a pixel wide.</param>
    public static PlasmaPush Sparks(in PlasmaFrameParams frame, in Matrix4x4 meshToClip, Vector3 cameraInMeshFrame, float radianceScale,
        float pixelSize)
    {
        // The layer bits of the tuning word mean nothing to the spark stages; 2 is the smallest value they hold.
        PlasmaPush push = Common(frame, meshToClip, cameraInMeshFrame, radianceScale, 2);
        push.FlowTrail.W = MathF.Max(frame.WakeLength, 0f);
        float rate = float.IsFinite(frame.SparkRate) ? Math.Clamp(frame.SparkRate, 0f, 1f) : 0f;
        float pixel = float.IsFinite(pixelSize) ? Math.Clamp(pixelSize, 0f, 1f) : 0f;
        push.Body = new Vector4(MathF.Max(frame.ReferenceRadius, 1e-3f), pixel, MathF.Max(frame.Standoff, 0f), rate);
        return push;
    }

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
        push.Tune = PlasmaPacking.PackTune(layers, frame.Raggedness, frame.StreakContrast, frame.NeckRatio, frame.Seed);
        return push;
    }
}
