using System.Numerics;
using SkyFawkes.Gpu;
using KSA;

namespace SkyFawkes.Rendering;

/// <summary>One glowing vehicle for one frame, queued with <see cref="PlasmaRenderer.Submit"/>.</summary>
internal struct PlasmaDrawItem
{
    /// <summary>The vehicle; the per-view model matrix comes from <c>vehicle.GetMatrixAsmb2Ego(camera)</c>.</summary>
    public Vehicle Vehicle;

    /// <summary>Uploaded sheath mesh (it also holds the spark emitters), or null to draw the wake only. A retired mesh is
    /// treated as null.</summary>
    public PlasmaGpuMesh? Mesh;

    /// <summary>Origin of the mesh frame in vehicle assembly coordinates (m).</summary>
    public Vector3 MeshCenterAsmb;

    /// <summary>Hull bound about <see cref="MeshCenterAsmb"/> (m).</summary>
    public float BoundRadius;

    /// <summary>
    /// Everything else. <see cref="PlasmaFrameParams.SheathLayers"/> and <see cref="PlasmaFrameParams.WakeTubes"/> are
    /// the maximum counts for this frame; each view picks fewer when the vehicle is small on screen.
    /// </summary>
    public PlasmaFrameParams Frame;

    /// <summary>Colour of the shock-layer light, linear and max-normalised.</summary>
    public Vector3 LightColor;

    /// <summary>
    /// Radiance level the lights are scaled from (the shock radiance magnitude); 0 = no lights. The renderer turns
    /// it into the game's light units with the body size, and derives the wake light from the frame's wake radiance.
    /// </summary>
    public float LightIntensity;

    /// <summary>How deep the lights flicker (<see cref="Physics.LightFlicker.Depth"/>), for the lights placed per view
    /// (the windows of a cabin seen from inside, <c>PlasmaRenderer</c>).</summary>
    public float LightFlickerDepth;

    /// <summary>This frame's multiplier on the shock light (<see cref="Physics.LightFlicker.Factor"/>, light
    /// <see cref="Physics.LightFlicker.ShockLight"/>).</summary>
    public float ShockLightFactor;

    /// <summary>This frame's multiplier on the wake light (light <see cref="Physics.LightFlicker.WakeLight"/>).</summary>
    public float WakeLightFactor;
}
