using System.Numerics;

namespace FallingStar.Geometry;

/// <summary>Settings for <see cref="PlasmaMeshBuilder"/>.</summary>
public sealed record PlasmaMeshOptions
{
    /// <summary>
    /// Input positions closer than this (metres) are merged into one vertex. Zero (or a negative or NaN value)
    /// merges only identical positions. Surfaces closer together than this, such as the two faces of a solid
    /// plate thinner than the weld distance, collapse onto shared vertices. When sheet triangles are present the
    /// effective weld distance is clamped to a fifth of <see cref="SheetThickness"/> so slab faces never merge.
    /// </summary>
    public float WeldDistance { get; init; } = 0.002f;

    /// <summary>
    /// When set, every connected component of the welded mesh whose signed volume is negative has all of its
    /// triangles flipped, so closed shells end up counter-clockwise seen from outside with outward normals.
    /// </summary>
    public bool FixOrientation { get; init; } = true;

    /// <summary>
    /// Thickness (metres) of the closed slab that replaces each two-sided sheet surface (fins, thin plates).
    /// Clamped to 0.1 mm .. 1 km; NaN means the default.
    /// </summary>
    public float SheetThickness { get; init; } = 0.04f;

    /// <summary>
    /// When positive, edges longer than this (metres) are split at their midpoints, pass after pass, until none
    /// is too long, so large flat panels get interior vertices to carry shading and exposure. 0 turns it off.
    /// </summary>
    public float MaxEdgeLength { get; init; } = 0f;

    /// <summary>
    /// Refinement never starts a pass that would take the mesh above this many triangles (passes are atomic,
    /// so a capped mesh is still watertight). It never removes triangles from a larger input.
    /// </summary>
    public int MaxTriangles { get; init; } = 40000;

    /// <summary>Shortest and longest edge limit <see cref="ForBounds"/> chooses, m.</summary>
    public const float FinestEdge = 0.25f;

    /// <summary>
    /// The upper limit matters for a craft made of far-flung parts: its size says nothing about the size of its
    /// parts, and a module a few metres across needs several vertices around it to carry a sheath.
    /// </summary>
    public const float CoarsestEdge = 1f;

    /// <summary>
    /// The options used for a vehicle's aero mesh with the given bounds: refinement scaled to the shape,
    /// <see cref="MaxEdgeLength"/> = 0.08 x half the bounds diagonal, kept between <see cref="FinestEdge"/> and
    /// <see cref="CoarsestEdge"/>. Empty or non-finite bounds give the finest. <see cref="MaxTriangles"/> still
    /// bounds the result.
    /// </summary>
    public static PlasmaMeshOptions ForBounds(Vector3 min, Vector3 max)
    {
        float roughRadius = max.X >= min.X && max.Y >= min.Y && max.Z >= min.Z ? 0.5f * Vector3.Distance(min, max) : 0f;
        if (!float.IsFinite(roughRadius))
        {
            roughRadius = 0f;
        }

        return new PlasmaMeshOptions { MaxEdgeLength = Math.Clamp(0.08f * roughRadius, FinestEdge, CoarsestEdge) };
    }
}
