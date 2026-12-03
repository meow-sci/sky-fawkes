using System.Numerics;

namespace FallingStar.Gpu;

/// <summary>
/// Everything the two plasma draws of one vehicle need for one frame, apart from the per-view camera. Lengths are
/// metres in the mesh frame (vehicle assembly axes, origin at the plasma mesh centre); colours are linear
/// scene-referred radiance.
/// </summary>
public struct PlasmaFrameParams
{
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

    /// <summary>How far the shells spill downstream off leeward surfaces.</summary>
    public float FlankLength;

    /// <summary>Layers of the sheath, skin included; fewer than 2 disables the sheath.</summary>
    public int SheathLayers;

    // Wake column.

    /// <summary>Semi-axes of the hull's cross-section seen along the flow.</summary>
    public float WakeMajor;

    public float WakeMinor;

    /// <summary>Angle of the major axis from the first flow-frame axis (rad).</summary>
    public float WakeAngle;

    /// <summary>Station along the flow axis where the wake leaves the body.</summary>
    public float WakeStation;

    /// <summary>Length of the longest wake wisps.</summary>
    public float WakeLength;

    /// <summary>Nested wake tubes; 0 disables the wake.</summary>
    public int WakeTubes;

    // Appearance.

    public Vector3 ShockRadiance;

    public Vector3 WakeRadiance;

    public Vector3 HullRadiance;

    /// <summary>0..1: how unevenly streaks and wisps end.</summary>
    public float Raggedness;

    /// <summary>0..1: strength of the streak pattern (already reduced for rarefied flow).</summary>
    public float StreakContrast;

    /// <summary>Width of the wake neck relative to the body's cross-section.</summary>
    public float NeckRatio;

    /// <summary>0..255: decorrelates the noise between vehicles.</summary>
    public int Seed;
}
