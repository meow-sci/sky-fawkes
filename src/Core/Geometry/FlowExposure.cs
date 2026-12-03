namespace FallingStar.Geometry;

/// <summary>
/// Baked per-vertex openness toward the six signed mesh axes (an "ambient cube"). A value says how open a vertex
/// is to a flow arriving FROM that direction: 255 = nothing upstream blocks it, 0 = fully shadowed.
/// The shader blends the three relevant values by the squared components of the upstream direction.
/// </summary>
public sealed class FlowExposure
{
    internal FlowExposure(byte[] positive, byte[] negative)
    {
        Positive = positive;
        Negative = negative;
    }

    /// <summary>3 bytes per vertex: openness toward +X, +Y, +Z.</summary>
    public byte[] Positive { get; }

    /// <summary>3 bytes per vertex: openness toward -X, -Y, -Z.</summary>
    public byte[] Negative { get; }

    public int VertexCount => Positive.Length / 3;
}
