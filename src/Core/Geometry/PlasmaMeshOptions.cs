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

    /// <summary>
    /// Rounding of a coarse mesh. When the input's panels (the mean edge of its triangles, weighted by their area,
    /// before refinement) are wider than this many metres, the refined mesh is smoothed: not at all at this width,
    /// fully from <see cref="RoundFullPanel"/> on. 0 (or a negative or NaN value) turns rounding off.
    /// </summary>
    /// <remarks>
    /// The game's aero mesh has panels about an eighth of the vehicle's section wide and follows the parts'
    /// colliders. For a launcher that is half a metre and the mesh stands for the hull. For a craft tens of metres
    /// across the panels are metres wide and the mesh is a crude faceted envelope, well clear of the visible hull
    /// in places; shells standing off it look like crumpled foil. Refinement adds vertices but no shape, so the
    /// shape is taken out here instead: the creases between panels are rounded off.
    /// </remarks>
    public float RoundFromPanel { get; init; } = 0f;

    /// <summary>Panel width (m) from which rounding is at full strength. Not above <see cref="RoundFromPanel"/>:
    /// full strength for every mesh that is rounded at all.</summary>
    public float RoundFullPanel { get; init; } = 0f;

    /// <summary>Smoothing passes at full strength (each a shrinking step and an inflating one, so volume is kept).</summary>
    public int RoundPasses { get; init; } = 48;

    /// <summary>Shortest and longest edge limit <see cref="ForBounds"/> chooses, m.</summary>
    public const float FinestEdge = 0.25f;

    /// <summary>
    /// The upper limit matters for a craft made of far-flung parts: its size says nothing about the size of its
    /// parts, and a module a few metres across needs several vertices around it to carry a sheath.
    /// </summary>
    public const float CoarsestEdge = 1f;

    /// <summary>
    /// The panel widths (m) between which <see cref="ForBounds"/> brings rounding in. Rounding at full strength
    /// pulls a sharp rim about 0.3 m inside the mesh it was given (measured on plain eight-sided tanks 6 to 20 m
    /// across), which hides the glow of a rim that the mesh had right. So it starts well above the stock
    /// launcher's 0.9 m, and is complete only where the panels themselves are wrong by more than that.
    /// </summary>
    public const float RoundFrom = 1.5f;

    public const float RoundFull = 3.5f;

    /// <summary>
    /// The options used for a vehicle's aero mesh with the given bounds: refinement scaled to the shape,
    /// <see cref="MaxEdgeLength"/> = 0.08 x half the bounds diagonal, kept between <see cref="FinestEdge"/> and
    /// <see cref="CoarsestEdge"/>. Empty or non-finite bounds give the finest. <see cref="MaxTriangles"/> still
    /// bounds the result. Rounding from <see cref="RoundFrom"/> to <see cref="RoundFull"/>.
    /// </summary>
    public static PlasmaMeshOptions ForBounds(Vector3 min, Vector3 max)
    {
        float roughRadius = max.X >= min.X && max.Y >= min.Y && max.Z >= min.Z ? 0.5f * Vector3.Distance(min, max) : 0f;
        if (!float.IsFinite(roughRadius))
        {
            roughRadius = 0f;
        }

        return new PlasmaMeshOptions
        {
            MaxEdgeLength = Math.Clamp(0.08f * roughRadius, FinestEdge, CoarsestEdge),
            RoundFromPanel = RoundFrom,
            RoundFullPanel = RoundFull,
        };
    }
}
