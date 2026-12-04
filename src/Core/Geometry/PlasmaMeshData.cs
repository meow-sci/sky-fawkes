using System.Numerics;

namespace FallingStar.Geometry;

/// <summary>
/// A welded hull mesh prepared for plasma shell rendering: unique positions, smooth outward unit normals,
/// per-vertex sharpness and area, and a counter-clockwise (outward) triangle list into those arrays.
/// Produced by <see cref="PlasmaMeshBuilder"/>. The arrays are exposed directly for upload; treat them as read-only.
/// </summary>
public sealed class PlasmaMeshData
{
    internal PlasmaMeshData(Vector3[] positions, Vector3[] normals, float[] sharpness, float[] vertexAreas, int[] indices)
    {
        Positions = positions;
        Normals = normals;
        Sharpness = sharpness;
        VertexAreas = vertexAreas;
        Indices = indices;
        ComputeBounds(positions, out Vector3 min, out Vector3 max);
        BoundsMin = min;
        BoundsMax = max;
        Center = (min + max) * 0.5f;
        BoundRadius = 0.5f * Vector3.Distance(min, max);
    }

    /// <summary>Welded, unique vertex positions (input mesh frame, metres; not recentred).</summary>
    public Vector3[] Positions { get; }

    /// <summary>Unit, smooth (angle-weighted), outward normals; one per position.</summary>
    public Vector3[] Normals { get; }

    /// <summary>Curvature-based sharpness per vertex: 0 on flat acreage, 1 on tight noses and edges.</summary>
    public float[] Sharpness { get; }

    /// <summary>Surface area attributed to each vertex (square metres): a third of every incident triangle.
    /// The values sum to the total surface area.</summary>
    public float[] VertexAreas { get; }

    /// <summary>Triangle list into the welded arrays; outward faces are counter-clockwise.</summary>
    public int[] Indices { get; }

    public Vector3 BoundsMin { get; }

    public Vector3 BoundsMax { get; }

    /// <summary>Centre of the axis-aligned bounding box; the shader's mesh-frame origin.</summary>
    public Vector3 Center { get; }

    /// <summary>Half the diagonal of the axis-aligned bounding box.</summary>
    public float BoundRadius { get; }

    public int VertexCount => Positions.Length;

    public int TriangleCount => Indices.Length / 3;

    /// <summary>How wide the input's panels were, m: the mean edge of its triangles, weighted by their area,
    /// before refinement. 0 for an empty mesh.</summary>
    public float InputPanel { get; internal init; }

    /// <summary>How strongly the mesh was rounded (<see cref="PlasmaMeshOptions.RoundFromPanel"/>), 0 to 1.</summary>
    public float Rounding { get; internal init; }

    internal static PlasmaMeshData CreateEmpty() => new([], [], [], [], []);

    internal static void ComputeBounds(ReadOnlySpan<Vector3> positions, out Vector3 min, out Vector3 max)
    {
        if (positions.IsEmpty)
        {
            min = Vector3.Zero;
            max = Vector3.Zero;
            return;
        }

        min = positions[0];
        max = positions[0];
        for (int i = 1; i < positions.Length; i++)
        {
            min = Vector3.Min(min, positions[i]);
            max = Vector3.Max(max, positions[i]);
        }
    }
}
