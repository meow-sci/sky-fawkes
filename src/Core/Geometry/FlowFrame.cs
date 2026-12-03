using System.Numerics;

namespace FallingStar.Geometry;

/// <summary>
/// CPU twin of the shader's <c>fsFlowFrame</c>: an orthonormal basis (e1, e2) across the flow, obtained by the
/// minimal rotation carrying reference A onto the flow applied to reference B. It turns smoothly with the flow
/// everywhere except near flow == -A, an oblique direction no vehicle axis lines up with.
/// (e1, e2, flow) is right-handed: e2 = cross(flow, e1).
/// </summary>
public static class FlowFrame
{
    /// <summary>FS_FRAME_A in PlasmaCore.glsl.</summary>
    public static Vector3 ReferenceA => new(0.36f, 0.48f, 0.8f);

    /// <summary>FS_FRAME_B in PlasmaCore.glsl (unit, perpendicular to A).</summary>
    public static Vector3 ReferenceB => new(0.8f, -0.6f, 0f);

    /// <param name="flow">Downstream flow direction; normalised here, +Z for a zero or non-finite vector.</param>
    /// <param name="e1">First cross-flow axis.</param>
    /// <param name="e2">Second cross-flow axis, cross(flow, e1).</param>
    public static void Compute(Vector3 flow, out Vector3 e1, out Vector3 e2)
    {
        Vector3 a = ReferenceA, b = ReferenceB;
        Vector3 f = MeshMath.NormalizeOrUnitZ(flow);
        float k = Vector3.Dot(f, b) / MathF.Max(1f + Vector3.Dot(f, a), 1.0e-4f);
        Vector3 raw = b - (a + f) * k;
        float length = raw.Length();
        if (length > 1.0e-6f && float.IsFinite(length))
        {
            e1 = raw / length;
        }
        else
        {
            // Only reachable in a vanishing neighbourhood of -A, where the shader's frame is undefined too.
            Vector3 helper = MathF.Abs(f.X) < 0.9f ? Vector3.UnitX : Vector3.UnitY;
            e1 = Vector3.Normalize(Vector3.Cross(helper, f));
        }

        e2 = Vector3.Cross(f, e1);
    }
}
