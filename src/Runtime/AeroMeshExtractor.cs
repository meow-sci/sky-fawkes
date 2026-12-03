using System.Numerics;
using FallingStar.Geometry;
using KSA.Aero;

namespace FallingStar.Runtime;

/// <summary>Plain arrays copied out of one aero mesh, ready for <see cref="PlasmaMeshBuilder"/> on any thread.</summary>
internal readonly record struct AeroMeshExtract(Vector3[] Positions, int[] SolidIndices, int[] SheetIndices, PlasmaMeshOptions Options);

/// <summary>
/// Copies and triangulates the game's aero mesh (vehicle assembly frame, metres). This is the only code that reads
/// the aero mesh; <c>tools/aero_host.py</c> runs it against the game's mesher without the game.
/// </summary>
/// <remarks>
/// Only the managed, immutable aero-mesh members are read (research/aero-mesh.md 2.7): <c>AeroMesh.Vertices</c> /
/// <c>SolidPanels</c> / <c>SheetPanels</c> (AeroMesh.cs:7-11, readonly fields, fresh arrays per build),
/// <c>AeroVertices.Count</c> and its indexer (AeroVertices.cs:9-21, reads the immutable bundles), and the game's pure
/// helper <c>AeroMeshTriangulation.AllocateTriangles(in AeroVertices, ReadOnlySpan&lt;PanelCorners&gt;)</c>
/// (AeroMeshTriangulation.cs:13: quads split along the shorter diagonal, winding kept, managed reads only).
/// <c>AeroMesh.Surface</c> is never touched.
/// </remarks>
internal static class AeroMeshExtractor
{
    /// <summary>False when the mesh has nothing to draw (no vertices or no panels).</summary>
    internal static bool TryExtract(AeroMesh mesh, out AeroMeshExtract extract)
    {
        extract = default;
        AeroVertices vertices = mesh.Vertices;
        int count = vertices.Count;
        PanelCorners[] solids = mesh.SolidPanels ?? [];
        PanelCorners[] sheets = mesh.SheetPanels ?? [];
        if (count <= 0 || solids.Length + sheets.Length == 0)
        {
            return false;
        }

        var positions = new Vector3[count];
        Vector3 min = new(float.MaxValue), max = new(float.MinValue);
        for (int i = 0; i < count; i++)
        {
            Vector3 p = vertices[i];
            positions[i] = p;
            if (!float.IsFinite(p.X) || !float.IsFinite(p.Y) || !float.IsFinite(p.Z)) continue;
            min = Vector3.Min(min, p);
            max = Vector3.Max(max, p);
        }

        int[] solidIndices = AeroMeshTriangulation.AllocateTriangles(in mesh.Vertices, solids);
        int[] sheetIndices = AeroMeshTriangulation.AllocateTriangles(in mesh.Vertices, sheets);
        // Build treats an empty index list as an unindexed soup when there are no sheets: never pass that.
        if (solidIndices.Length < 3 && sheetIndices.Length < 3)
        {
            return false;
        }

        extract = new AeroMeshExtract(positions, solidIndices, sheetIndices.Length >= 3 ? sheetIndices : [], PlasmaMeshOptions.ForBounds(min, max));
        return true;
    }
}
