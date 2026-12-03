namespace FallingStar.Geometry;

/// <summary>
/// The emitter points of the spark draw (DESIGN 2): up to <see cref="MaxCount"/> hull vertices, spread over the whole
/// hull and favouring exposed and sharp places, whose copies are appended to the packed vertex array. The spark draw
/// binds that array at instance rate and starts at the first copy (its firstInstance), so each spark instance reads
/// one emitter. Deterministic: the same packed mesh always gives the same emitters in the same order.
/// </summary>
public static class SparkEmitters
{
    /// <summary>Most emitters per mesh.</summary>
    public const int MaxCount = 256;

    /// <summary>Weight term added to the sharpness (0..1), so flat acreage still sheds a little.</summary>
    public const float SharpnessBase = 0.25f;

    /// <summary>Weight term added to the mean openness (0..1), so a shadowed vertex is rare but possible.</summary>
    public const float OpennessBase = 0.05f;

    /// <summary>Salt of the integer hash that orders the emitters.</summary>
    private const uint ShuffleSalt = 0x5BD1E995u;

    /// <summary>
    /// Appends copies of the chosen emitter vertices (see <see cref="Select"/>) to <paramref name="vertices"/>. Returns
    /// a new array holding the input vertices unchanged, then the emitters in draw order. When there is nothing to
    /// emit from (an empty mesh, or every weight zero) it returns <paramref name="vertices"/> itself.
    /// </summary>
    /// <param name="vertices">The packed vertices of <paramref name="mesh"/>, one per mesh vertex.</param>
    /// <param name="mesh">The mesh they were packed from (for the vertex areas).</param>
    /// <param name="start">Index of the first emitter: the original vertex count.</param>
    /// <param name="count">Number of emitters appended, 0..<see cref="MaxCount"/>.</param>
    /// <exception cref="ArgumentException">The vertex count differs from the mesh's.</exception>
    public static PlasmaVertex[] Append(PlasmaVertex[] vertices, PlasmaMeshData mesh, out int start, out int count)
    {
        ArgumentNullException.ThrowIfNull(vertices);
        int[] chosen = Select(vertices, mesh);
        start = vertices.Length;
        count = chosen.Length;
        if (chosen.Length == 0)
        {
            return vertices;
        }

        var result = new PlasmaVertex[vertices.Length + chosen.Length];
        vertices.CopyTo(result, 0);
        for (int k = 0; k < chosen.Length; k++)
        {
            result[start + k] = vertices[chosen[k]];
        }

        return result;
    }

    /// <summary>
    /// The source vertex of every emitter, in draw order. Each vertex gets the weight <see cref="Weight"/>; with more
    /// vertices of positive weight than <paramref name="maxCount"/>, weighted systematic sampling along the vertex
    /// order picks at (k + 0.5) * W / N of the cumulative weight W (a vertex picked twice counts once), otherwise every
    /// vertex of positive weight is taken. The result is then shuffled by an integer hash, so the first n emitters of
    /// the list are still spread over the whole hull.
    /// </summary>
    /// <exception cref="ArgumentException">The vertex count differs from the mesh's.</exception>
    public static int[] Select(ReadOnlySpan<PlasmaVertex> vertices, PlasmaMeshData mesh, int maxCount = MaxCount)
    {
        ArgumentNullException.ThrowIfNull(mesh);
        if (vertices.Length != mesh.VertexCount || mesh.VertexAreas.Length != mesh.VertexCount)
        {
            throw new ArgumentException(
                $"{vertices.Length} vertices were not packed from this mesh of {mesh.VertexCount}.", nameof(vertices));
        }

        if (maxCount <= 0 || vertices.IsEmpty)
        {
            return [];
        }

        float[] areas = mesh.VertexAreas;
        var weights = new double[vertices.Length];
        double total = 0.0;
        int positive = 0;
        for (int i = 0; i < vertices.Length; i++)
        {
            float weight = Weight(in vertices[i], areas[i]);
            weights[i] = weight;
            total += weight;
            if (weight > 0f) positive++;
        }

        if (positive == 0 || !(total > 0.0) || !double.IsFinite(total))
        {
            return [];
        }

        int[] chosen;
        if (positive <= maxCount)
        {
            chosen = new int[positive];
            int n = 0;
            for (int i = 0; i < weights.Length; i++)
            {
                if (weights[i] > 0.0) chosen[n++] = i;
            }
        }
        else
        {
            var picks = new int[maxCount];
            int n = 0;
            int k = 0;
            double step = total / maxCount;
            double target = 0.5 * step;
            double cumulative = 0.0;
            for (int i = 0; i < weights.Length && k < maxCount; i++)
            {
                cumulative += weights[i];
                bool taken = false;
                while (k < maxCount && target < cumulative)
                {
                    if (!taken)
                    {
                        picks[n++] = i;
                        taken = true;
                    }

                    k++;
                    target = (k + 0.5) * step;
                }
            }

            chosen = picks.AsSpan(0, n).ToArray();
        }

        Shuffle(chosen);
        return chosen;
    }

    /// <summary>
    /// Emitter weight of one packed vertex: (<see cref="SharpnessBase"/> + sharpness) * (<see cref="OpennessBase"/> +
    /// mean of the six openness bytes / 255) * sqrt(vertex area). Non-finite or negative results are 0.
    /// </summary>
    public static float Weight(in PlasmaVertex vertex, float area)
    {
        float sharpness = vertex.Sharpness / 255f;
        int openSum = vertex.OpenPosX + vertex.OpenPosY + vertex.OpenPosZ + vertex.OpenNegX + vertex.OpenNegY + vertex.OpenNegZ;
        float open = openSum / (6f * 255f);
        float weight = (SharpnessBase + sharpness) * (OpennessBase + open) * MathF.Sqrt(area);
        return float.IsFinite(weight) && weight > 0f ? weight : 0f;
    }

    /// <summary>Fisher-Yates with an integer hash in place of a random generator: the same order on every machine.</summary>
    private static void Shuffle(int[] items)
    {
        for (int i = items.Length - 1; i > 0; i--)
        {
            int j = (int)(Hash((uint)i ^ ShuffleSalt) % (uint)(i + 1));
            (items[i], items[j]) = (items[j], items[i]);
        }
    }

    private static uint Hash(uint x)
    {
        x ^= x >> 16;
        x *= 0x7FEB352Du;
        x ^= x >> 15;
        x *= 0x846CA68Bu;
        x ^= x >> 16;
        return x;
    }
}
