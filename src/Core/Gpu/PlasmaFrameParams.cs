using System.Numerics;

namespace SkyFawkes.Gpu;

/// <summary>
/// Everything the four plasma draws of one vehicle (sheath, wake, streamers, sparks) need for one frame, apart from
/// the per-view camera. Lengths are
/// metres in the mesh frame (vehicle assembly axes, origin at the plasma mesh centre); colours are linear
/// scene-referred radiance.
/// </summary>
public struct PlasmaFrameParams
{
    /// <summary>A frame with every field 0 but the five look multipliers at the end, which are 1.</summary>
    public PlasmaFrameParams()
    {
    }

    /// <summary>Unit vector pointing downstream (the way the air moves past the vehicle), mesh-frame axes.</summary>
    public Vector3 FlowDirection;

    /// <summary>Animation phase: the wrapped time integral of the streak scroll rate (body radii per second).</summary>
    public float Phase;

    // Sheath (hull mesh shells).

    /// <summary>Largest distance of the hull from the flow axis.</summary>
    public float ReferenceRadius;

    /// <summary>Distance from the origin to the hull's foremost point along the flow axis.</summary>
    public float FrontExtent;

    /// <summary>Shock standoff of the outermost shell.</summary>
    public float Standoff;

    /// <summary>Layers of the sheath, skin included; fewer than 2 disables the sheath.</summary>
    public int SheathLayers;

    /// <summary>
    /// How strongly the streamers are drawn together toward the flow axis, 0 to 1: 1 for a compact hull, 0 for a
    /// sprawling craft, whose parts each trail their own.
    /// </summary>
    public float Gather;

    // Wake column.

    /// <summary>Semi-axes of the hull's cross-section seen along the flow.</summary>
    public float WakeMajor;

    public float WakeMinor;

    /// <summary>Angle of the major axis from the first flow-frame axis (rad).</summary>
    public float WakeAngle;

    /// <summary>Station along the flow axis where the wake leaves the body.</summary>
    public float WakeStation;

    /// <summary>
    /// Tilt of the plane the wake leaves the body on, for a body flying at an angle: metres along the flow per metre
    /// across it, along the major and the minor axis. 0: square to the flow at <see cref="WakeStation"/>.
    /// </summary>
    public float WakeSlopeMajor;

    public float WakeSlopeMinor;

    /// <summary>How far upstream of <see cref="WakeStation"/> that plane crosses the flow axis (m, &gt;= 0).</summary>
    public float WakeRise;

    /// <summary>Length of the longest wake wisps, as drawn: after <see cref="TrailCut"/>.</summary>
    public float WakeLength;

    /// <summary>
    /// 0..1: the share of its length that the trail-length setting cuts off the wake and the streamers. A setting
    /// below 1 ends the trail sooner and leaves what remains as it is at 1: the shader lays the brightness and the
    /// shape out over the whole length, <c>length / (1 - TrailCut)</c>, and draws the first part of it. 0 at a
    /// setting of 1 or more, which stretches the trail instead.
    /// </summary>
    public float TrailCut;

    /// <summary>Nested wake tubes; 0 disables the wake.</summary>
    public int WakeTubes;

    // Streamers (the gas leaving the hull's sheltered surfaces).

    /// <summary>Length of the longest streamers, as drawn: after <see cref="TrailCut"/>.</summary>
    public float StreamerLength;

    /// <summary>Streamer instances to draw at most, each reading one root of the mesh; 0 disables the streamers.</summary>
    public int StreamerCount;

    // Sparks (debris streaks).

    /// <summary>0..10 (<c>LookTuning.MaxSparkRate</c>): how readily the spark slots shed; up to 1 at a debris setting
    /// of 1 (the shader scales it by the emitter's local heating, squared, so sparks leave windward, exposed and sharp
    /// places, and above 1 cooler places as well).</summary>
    public float SparkRate;

    /// <summary>Spark instances to draw, each reading one emitter of the mesh; 0 disables the sparks.</summary>
    public int SparkCount;

    // Appearance.

    public Vector3 ShockRadiance;

    public Vector3 WakeRadiance;

    public Vector3 HullRadiance;

    /// <summary>0..1: how unevenly streaks and wisps end.</summary>
    public float Raggedness;

    /// <summary>0..1: strength of the streak pattern (already reduced for rarefied flow).</summary>
    public float StreakContrast;

    /// <summary>0..255: decorrelates the noise between vehicles.</summary>
    public int Seed;

    // Look multipliers the push builder applies to one draw each (DESIGN 5.3). 1 is the calibrated look.

    /// <summary>0..10: the wake column's and the streamers' radiance over <see cref="WakeRadiance"/>. The sparks
    /// take their brightness from the wake colour as it is, so the setting leaves them alone.</summary>
    public float TrailBrightness = 1f;

    /// <summary>0.5..2: the sheath draw's standoff over <see cref="Standoff"/>. The sparks still start at the
    /// standoff itself, near the hull they break off.</summary>
    public float ShockThickness = 1f;

    /// <summary>0..10: the spark draw's radiance over the shock and wake colours.</summary>
    public float SparkBrightness = 1f;

    /// <summary>0..10: how far back along its path a spark's tail reaches, over the calibrated length.</summary>
    public float SparkLength = 1f;

    /// <summary>0..10: a spark's width over the calibrated width (never less than about a pixel).</summary>
    public float SparkSize = 1f;
}
