using System.Numerics;

namespace FallingStar.Geometry;

/// <summary>
/// Deterministic position welder backed by a spatial hash.
/// </summary>
/// <remarks>
/// Each new point is compared against the existing representatives within the weld distance and joins the
/// nearest one (ties go to the earliest); if there is none it becomes a representative itself, keeping its own
/// position (first occurrence wins). Representatives are therefore always more than the weld distance apart.
/// Cells are slightly larger than twice the weld distance, so the weld-distance ball around a point always lies
/// inside the 2x2x2 block made of its own cell and the neighbour on the near side along each axis: eight probes
/// find every candidate, whatever the point's position relative to cell boundaries. Merging is not transitive:
/// a chain of points each within the weld distance of the next may produce several representatives.
/// </remarks>
internal sealed class VertexWelder
{
    private const int CellLimit = 1 << 30;

    private readonly float weldSq;
    private readonly double inverseCell;
    private readonly int mask;
    private readonly int[] slotHead;
    private readonly int[] slotX;
    private readonly int[] slotY;
    private readonly int[] slotZ;
    private readonly int[] next;

    public VertexWelder(int capacity, float weldDistance)
    {
        capacity = Math.Max(capacity, 1);
        weldSq = weldDistance * weldDistance;
        double cell = weldDistance > 0f ? 2.0 * weldDistance * (1.0 + 1.0e-4) : 1.0e-5;
        inverseCell = 1.0 / cell;

        int tableSize = 16;
        while (tableSize < 2 * capacity)
        {
            tableSize <<= 1;
        }

        mask = tableSize - 1;
        slotHead = new int[tableSize];
        Array.Fill(slotHead, -1);
        slotX = new int[tableSize];
        slotY = new int[tableSize];
        slotZ = new int[tableSize];
        next = new int[capacity];
        Positions = new Vector3[capacity];
    }

    /// <summary>Representative positions; the first <see cref="Count"/> entries are valid.</summary>
    public Vector3[] Positions { get; }

    public int Count { get; private set; }

    /// <summary>Returns the representative index for <paramref name="p"/>, creating one if needed.</summary>
    public int Add(Vector3 p)
    {
        Cell(p.X, out int cx, out int sx);
        Cell(p.Y, out int cy, out int sy);
        Cell(p.Z, out int cz, out int sz);

        int best = -1;
        float bestDistance = 0f;
        for (int k = 0; k < 8; k++)
        {
            int slot = FindSlot(
                (k & 1) != 0 ? cx + sx : cx,
                (k & 2) != 0 ? cy + sy : cy,
                (k & 4) != 0 ? cz + sz : cz);
            if (slot < 0)
            {
                continue;
            }

            for (int r = slotHead[slot]; r >= 0; r = next[r])
            {
                float d = Vector3.DistanceSquared(Positions[r], p);
                if (d <= weldSq && (best < 0 || d < bestDistance || (d == bestDistance && r < best)))
                {
                    best = r;
                    bestDistance = d;
                }
            }
        }

        if (best >= 0)
        {
            return best;
        }

        int id = Count++;
        Positions[id] = p;
        int home = ClaimSlot(cx, cy, cz);
        next[id] = slotHead[home];
        slotHead[home] = id;
        return id;
    }

    private void Cell(float coordinate, out int cell, out int side)
    {
        double scaled = coordinate * inverseCell;
        double floor = Math.Floor(scaled);
        cell = floor >= CellLimit ? CellLimit : floor <= -CellLimit ? -CellLimit : (int)floor;
        side = scaled - floor >= 0.5 ? 1 : -1;
    }

    private int FindSlot(int x, int y, int z)
    {
        int slot = (int)(Hash(x, y, z) & (uint)mask);
        while (slotHead[slot] >= 0)
        {
            if (slotX[slot] == x && slotY[slot] == y && slotZ[slot] == z)
            {
                return slot;
            }

            slot = (slot + 1) & mask;
        }

        return -1;
    }

    private int ClaimSlot(int x, int y, int z)
    {
        int slot = (int)(Hash(x, y, z) & (uint)mask);
        while (slotHead[slot] >= 0)
        {
            if (slotX[slot] == x && slotY[slot] == y && slotZ[slot] == z)
            {
                return slot;
            }

            slot = (slot + 1) & mask;
        }

        slotX[slot] = x;
        slotY[slot] = y;
        slotZ[slot] = z;
        return slot;
    }

    private static uint Hash(int x, int y, int z)
    {
        uint h = ((uint)x * 0x8DA6B343u) ^ ((uint)y * 0xD8163841u) ^ ((uint)z * 0xCB1AB31Fu);
        h ^= h >> 16;
        h *= 0x7FEB352Du;
        h ^= h >> 15;
        return h;
    }
}
