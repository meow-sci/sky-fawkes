using System.Numerics;

namespace SkyFawkes.Geometry;

/// <summary>Packs <see cref="PlasmaMeshData"/> (and optionally <see cref="FlowExposure"/>) into GPU vertices.</summary>
public static class PlasmaVertexPacker
{
    /// <summary>
    /// One vertex per mesh vertex. Positions are written relative to <see cref="PlasmaMeshData.Center"/>, the
    /// origin of the shader's mesh frame, so the model matrix must include the translation to the centre.
    /// A null <paramref name="exposure"/> means fully open (255) in every direction, so the mesh can be uploaded
    /// before the bake finishes and patched later with <see cref="ApplyExposure"/>.
    /// </summary>
    /// <exception cref="ArgumentException">The exposure was baked for a different vertex count.</exception>
    public static PlasmaVertex[] Pack(PlasmaMeshData mesh, FlowExposure? exposure)
    {
        ArgumentNullException.ThrowIfNull(mesh);
        if (exposure is not null)
        {
            Validate(exposure, mesh.VertexCount);
        }

        Vector3 center = mesh.Center;
        float[] shellSharpness = Geometry.ShellShape.Sharpness(mesh.Sharpness, mesh.Indices);
        float[] spread = Geometry.ShellShape.Spread(mesh.Normals, mesh.Indices);
        var vertices = new PlasmaVertex[mesh.VertexCount];
        for (int i = 0; i < vertices.Length; i++)
        {
            vertices[i] = new PlasmaVertex
            {
                Position = mesh.Positions[i] - center,
                Normal = mesh.Normals[i],
                OpenPosX = byte.MaxValue,
                OpenPosY = byte.MaxValue,
                OpenPosZ = byte.MaxValue,
                Sharpness = ToUnorm8(mesh.Sharpness[i]),
                OpenNegX = byte.MaxValue,
                OpenNegY = byte.MaxValue,
                OpenNegZ = byte.MaxValue,
                ShellShape = Geometry.ShellShape.Pack(shellSharpness[i], spread[i]),
            };
        }

        if (exposure is not null)
        {
            ApplyExposure(vertices, exposure);
        }

        return vertices;
    }

    /// <summary>Overwrites the six openness bytes; position, normal, sharpness and shell shape are kept.</summary>
    /// <exception cref="ArgumentException">The exposure was baked for a different vertex count.</exception>
    public static void ApplyExposure(Span<PlasmaVertex> vertices, FlowExposure exposure)
    {
        ArgumentNullException.ThrowIfNull(exposure);
        Validate(exposure, vertices.Length);
        byte[] positive = exposure.Positive;
        byte[] negative = exposure.Negative;
        for (int i = 0; i < vertices.Length; i++)
        {
            ref PlasmaVertex vertex = ref vertices[i];
            int o = 3 * i;
            vertex.OpenPosX = positive[o];
            vertex.OpenPosY = positive[o + 1];
            vertex.OpenPosZ = positive[o + 2];
            vertex.OpenNegX = negative[o];
            vertex.OpenNegY = negative[o + 1];
            vertex.OpenNegZ = negative[o + 2];
        }
    }

    internal static byte ToUnorm8(float value) =>
        float.IsNaN(value) ? (byte)0 : (byte)(Math.Clamp(value, 0f, 1f) * 255f + 0.5f);

    private static void Validate(FlowExposure exposure, int vertexCount)
    {
        if (exposure.Positive.Length != vertexCount * 3 || exposure.Negative.Length != vertexCount * 3)
        {
            throw new ArgumentException(
                $"Exposure holds {exposure.Positive.Length / 3} vertices but the mesh has {vertexCount}.",
                nameof(exposure));
        }
    }
}
