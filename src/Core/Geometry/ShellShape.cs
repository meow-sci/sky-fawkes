using System.Numerics;

namespace SkyFawkes.Geometry;

/// <summary>
/// Two numbers for each vertex that the plasma shells are drawn with, packed into one byte of the vertex
/// (<see cref="PlasmaVertex.ShellShape"/>): the sharpness they stand off by and how far the outline can be from
/// edge-on there.
/// </summary>
public static class ShellShape
{
    /// <summary>Passes of averaging in <see cref="Sharpness"/>: each takes in the vertices one edge further away.</summary>
    public const int SharpnessPasses = 3;

    /// <summary>Steps of each half of the packed byte: four bits, 0 to 15.</summary>
    public const int Steps = 15;

    /// <summary>
    /// The sharpness the shells stand off by: <see cref="PlasmaMeshData.Sharpness"/> averaged over each vertex's
    /// neighbours, <see cref="SharpnessPasses"/> times. The sheath draws its shells thinner over tight radii. The
    /// curvature behind the sharpness jumps from one vertex to the next on a mesh of uneven panels (a crease, then
    /// the middle of a panel), and a shell pushed out by those values stands far off at one vertex and close in at
    /// the next: its outline is a saw, a tooth at every other vertex, and the thicker the shock layer the longer the
    /// teeth. Averaged, the lift still follows the noses and edges but no longer a single vertex. The heating keeps
    /// the value as it is, since it only shades and is blended across each triangle anyway.
    /// </summary>
    /// <remarks>
    /// Each pass replaces a vertex's value with the mean of its own and, once for every triangle edge it shares
    /// with another vertex, that vertex's (an edge inside the mesh is counted from both of its triangles). A vertex
    /// on no edge keeps its value. Values outside 0..1 are clamped and NaN taken as 0, as the packer takes them.
    /// </remarks>
    public static float[] Sharpness(float[] sharpness, int[] indices)
    {
        ArgumentNullException.ThrowIfNull(sharpness);
        ArgumentNullException.ThrowIfNull(indices);
        int count = sharpness.Length;
        var current = new float[count];
        for (int v = 0; v < count; v++)
        {
            current[v] = Unit(sharpness[v]);
        }

        var sum = new float[count];
        var weight = new int[count];
        for (int pass = 0; pass < SharpnessPasses; pass++)
        {
            Array.Copy(current, sum, count);
            Array.Fill(weight, 1);
            for (int t = 0; t + 2 < indices.Length; t += 3)
            {
                for (int k = 0; k < 3; k++)
                {
                    int a = indices[t + k];
                    int b = indices[t + (k == 2 ? 0 : k + 1)];
                    if ((uint)a >= (uint)count || (uint)b >= (uint)count || a == b)
                    {
                        continue;
                    }

                    sum[a] += current[b];
                    sum[b] += current[a];
                    weight[a]++;
                    weight[b]++;
                }
            }

            for (int v = 0; v < count; v++)
            {
                current[v] = sum[v] / weight[v];
            }
        }

        return current;
    }

    /// <summary>
    /// How far each vertex's normal turns from its neighbours': the largest of |n_a - n_b| / 2 over its edges,
    /// which for unit normals is the sine of half the angle between them (0 where the mesh is flat, 1 where a
    /// neighbour faces the other way). A shell is shaded by its vertex normals, but its outline on screen runs along
    /// edges of the mesh, through vertices whose normals are up to half that angle from edge-on: the facing (the
    /// cosine between the normal and the view) there can be as much as this value instead of 0. So a shell that
    /// starts fading out only above this value has faded out completely where its outline is, however coarse the
    /// mesh, and no edge of it shows.
    /// </summary>
    public static float[] Spread(Vector3[] normals, int[] indices)
    {
        ArgumentNullException.ThrowIfNull(normals);
        ArgumentNullException.ThrowIfNull(indices);
        int count = normals.Length;
        var spread = new float[count];
        for (int t = 0; t + 2 < indices.Length; t += 3)
        {
            for (int k = 0; k < 3; k++)
            {
                int a = indices[t + k];
                int b = indices[t + (k == 2 ? 0 : k + 1)];
                if ((uint)a >= (uint)count || (uint)b >= (uint)count || a == b)
                {
                    continue;
                }

                float half = 0.5f * Vector3.Distance(normals[a], normals[b]);
                if (!float.IsFinite(half))
                {
                    half = 1f;
                }

                spread[a] = MathF.Max(spread[a], half);
                spread[b] = MathF.Max(spread[b], half);
            }
        }

        for (int v = 0; v < count; v++)
        {
            spread[v] = MathF.Min(spread[v], 1f);
        }

        return spread;
    }

    /// <summary>
    /// The byte: the averaged sharpness in the high four bits, rounded to the nearest of 16 steps, and the spread
    /// in the low four, rounded up so that the fade is never started below it. Both clamped to 0..1, NaN as 0 for
    /// the sharpness and 1 for the spread.
    /// </summary>
    public static byte Pack(float sharpness, float spread)
    {
        int high = (int)MathF.Round(Unit(sharpness) * Steps);
        float s = float.IsNaN(spread) ? 1f : Math.Clamp(spread, 0f, 1f);
        int low = Math.Min((int)MathF.Ceiling(s * Steps - 1e-4f), Steps);
        return (byte)((high << 4) | Math.Max(low, 0));
    }

    private static float Unit(float value) => float.IsNaN(value) ? 0f : Math.Clamp(value, 0f, 1f);
}
