using System.Numerics;
using System.Runtime.InteropServices;

namespace FallingStar.Gpu;

/// <summary>
/// Per-draw parameters, uploaded as one push-constant block. Mirrors the <c>PlasmaPush</c> block in
/// <c>Assets/Shaders/Content/FallingStar/PlasmaParams.glsl</c>; <c>tools/check_shaders.py</c> compares the two.
/// </summary>
/// <remarks>
/// <see cref="ModelToClip"/> is a row-vector matrix (<c>clip = position * ModelToClip</c>). Uploaded as is, GLSL
/// reads it as the column-major matrix that left-multiplies a column vector, which is the same transform.
/// </remarks>
[StructLayout(LayoutKind.Sequential, Pack = 4, Size = ByteSize)]
public struct PlasmaPush
{
    public const int ByteSize = 128;

    /// <summary>Mesh frame to clip space.</summary>
    public Matrix4x4 ModelToClip;

    /// <summary>xyz: camera position in the mesh frame (m). w: animation phase.</summary>
    public Vector4 CamPhase;

    /// <summary>xyz: unit downstream flow direction in the mesh frame. w: streak or wake length (m).</summary>
    public Vector4 FlowTrail;

    /// <summary>
    /// Sheath draw: reference radius, front extent, shock standoff (all m), how strongly the sheltered side's
    /// streamers gather toward the flow axis (0..1).
    /// Wake draw: major and minor semi-axes (m), major-axis angle (rad), wake station (m).
    /// Spark draw: reference radius (m), size of one pixel at clip w = 1 (m), shock standoff (m), spark rate (0..1).
    /// </summary>
    public Vector4 Body;

    /// <summary>Shock-layer radiance (see <see cref="PlasmaPacking.PackRadiance"/>).</summary>
    public uint Shock;

    /// <summary>Wake radiance.</summary>
    public uint Wake;

    /// <summary>
    /// Sheath draw: hull incandescence. Wake draw: where the wake leaves the body (see
    /// <see cref="PlasmaPacking.PackWakeLeave"/>). Spark draw: unused.
    /// </summary>
    public uint Hull;

    /// <summary>Tuning bits (see <see cref="PlasmaPacking.PackTune"/>).</summary>
    public uint Tune;
}
