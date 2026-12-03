using System.Numerics;
using FallingStar.TestSupport;

namespace FallingStar.CoreChecks;

/// <summary>The reader for the game's aero mesh export (<see cref="AeroObjFile"/>).</summary>
public static class AeroObjChecks
{
    public static void Run(CheckRunner checks)
    {
        checks.Group("aero export reader");
        string directory = Path.Combine(Path.GetTempPath(), "falling-star-aero-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string path = Path.Combine(directory, "Test Craft_20261203-101500.obj");
            // A unit quad whose A-C diagonal is the shorter one, a quad whose B-D diagonal is, a triangle and a sheet quad.
            File.WriteAllText(path, string.Join("\n",
                "v 0 0 0", "v 1 0 0", "v 1.2 1 0", "v 0 1.5 0",
                "v 0 0 1", "v 2 0 1", "v 2 1 1", "v 0 1 1",
                "g structural", "f 1 2 3 4",
                "g contoured", "f 1 2 3", "f 4 3 2 1",
                "g sheets", "f 5 6 7 8", ""));
            AeroObjFile.Mesh mesh = AeroObjFile.Read(path);
            checks.Check(mesh.Positions.Length == 8 && mesh.Positions[2] == new Vector3(1.2f, 1f, 0f), "vertices read");
            checks.Check(mesh.SolidPanels == 3 && mesh.SheetPanels == 1, "structural and contoured faces are solid panels, sheets are sheet panels");
            // Quad 0 1 2 3: |C - A|^2 = 2.44, |D - B|^2 = 3.25, so it splits along A-C.
            checks.Check(mesh.SolidIndices.AsSpan(0, 6).SequenceEqual(new[] { 0, 1, 2, 0, 2, 3 }), "a quad splits along its shorter diagonal (A-C), winding kept");
            checks.Check(mesh.SolidIndices.AsSpan(6, 3).SequenceEqual(new[] { 0, 1, 2 }), "a triangle passes through");
            // Quad 3 2 1 0: A = 3, B = 2, C = 1, D = 0; |C - A|^2 = 3.25 > |D - B|^2 = 2.44, so it splits along B-D.
            checks.Check(mesh.SolidIndices.AsSpan(9, 6).SequenceEqual(new[] { 2, 1, 0, 2, 0, 3 }), "a quad splits along its shorter diagonal (B-D), winding kept");
            checks.Check(mesh.SheetIndices.Length == 6 && mesh.SheetIndices[0] == 4, "sheet faces go to the sheet list");
            checks.Check(mesh.Name == "Test Craft_20261203-101500" && AeroObjFile.Slug(mesh.Name) == "test-craft-20261203-101500", "the file name becomes the mesh name and a slug");
            checks.Check(AeroObjFile.Find(directory).Count == 1 && AeroObjFile.Find(Path.Combine(directory, "missing")).Count == 0, "exports are found by directory; a missing directory is empty");

            Vector3 nose = AeroObjFile.ToPreviewFrame(Vector3.UnitX), belly = AeroObjFile.ToPreviewFrame(Vector3.UnitZ), side = AeroObjFile.ToPreviewFrame(Vector3.UnitY);
            checks.Check(nose == new Vector3(0f, 0f, -1f) && belly == new Vector3(0f, -1f, 0f) && Vector3.Dot(Vector3.Cross(side, belly), nose) > 0.999f,
                "preview frame: nose to -Z, belly down, handedness kept");

            File.WriteAllText(path, "v 0 0 0\nv 1 0 0\nv 1 1 0\nf 1 2 9\n");
            bool rejected = false;
            try
            {
                AeroObjFile.Read(path);
            }
            catch (InvalidDataException)
            {
                rejected = true;
            }

            checks.Check(rejected, "an out-of-range vertex index is rejected");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
