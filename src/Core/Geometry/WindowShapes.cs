using System.Numerics;

namespace SkyFawkes.Geometry;

/// <summary>One window of a glass mesh, in the mesh's own coordinates (m).</summary>
/// <param name="Center">The middle of the glass (area-weighted).</param>
/// <param name="Normal">Unit normal of the glass; which way it points (in or out) is not known here.</param>
/// <param name="RadiusSquared">Square of the radius of the disc that lets through as much as the window: for an
/// ellipse with semi-axes a and b, a * b.</param>
/// <param name="Area">Area of the glass's triangles, every pane and both faces counted (m^2).</param>
public readonly record struct WindowShape(Vector3 Center, Vector3 Normal, float RadiusSquared, float Area);

/// <summary>
/// Splits a vehicle's window glass into its windows, to light a cabin from each (DESIGN 6, Lights). A game part may
/// hold all of a cabin's windows in one glass mesh, whose bounds then centre on the wall between them. A window is a
/// set of triangles joined by shared corners; panes of one window (an inner and an outer, or front and back faces
/// built apart) are joined when their middles lie within <see cref="MergeMetres"/>. A window's size is taken from the
/// spread of its glass in its own plane, so two faces or two panes of it count once. Pure and thread-safe; allocates,
/// so it is meant to run once per mesh and be kept.
/// </summary>
public static class WindowShapes
{
    /// <summary>Panes whose middles are this close (m) are one window.</summary>
    public const float MergeMetres = 0.1f;

    /// <summary>Corners within this distance (m) are the same corner, whatever the rounding of the stored positions.</summary>
    public const float CornerMetres = 0.001f;

    /// <summary>Glass smaller than a disc of this radius (m) is not a window (a lens, a gauge's cover).</summary>
    public const float LeastRadius = 0.03f;

    /// <summary>The windows of a glass mesh given as a triangle list (three positions per triangle; the remainder of a
    /// length that is not a multiple of three is ignored). Triangles with a non-finite corner or no area are left out.</summary>
    public static WindowShape[] Find(ReadOnlySpan<Vector3> triangles)
    {
        int count = triangles.Length / 3;
        if (count == 0)
        {
            return [];
        }

        // Join triangles that share a corner.
        var parent = new int[count];
        for (int t = 0; t < count; t++)
        {
            parent[t] = t;
        }

        var firstAt = new Dictionary<(long, long, long), int>(count * 3);
        var usable = new bool[count];
        for (int t = 0; t < count; t++)
        {
            Vector3 a = triangles[3 * t], b = triangles[3 * t + 1], c = triangles[3 * t + 2];
            if (!Finite(a) || !Finite(b) || !Finite(c) || Vector3.Cross(b - a, c - a).LengthSquared() <= 1e-14f)
            {
                continue;
            }

            usable[t] = true;
            for (int k = 0; k < 3; k++)
            {
                Vector3 p = triangles[3 * t + k];
                var key = ((long)MathF.Round(p.X / CornerMetres), (long)MathF.Round(p.Y / CornerMetres), (long)MathF.Round(p.Z / CornerMetres));
                if (firstAt.TryGetValue(key, out int other))
                {
                    Union(parent, t, other);
                }
                else
                {
                    firstAt[key] = t;
                }
            }
        }

        // Moments of each set of joined triangles.
        var index = new Dictionary<int, int>();
        var parts = new List<Moments>();
        for (int t = 0; t < count; t++)
        {
            if (!usable[t])
            {
                continue;
            }

            int root = Find(parent, t);
            if (!index.TryGetValue(root, out int slot))
            {
                slot = parts.Count;
                index[root] = slot;
                parts.Add(new Moments());
            }

            parts[slot].Add(triangles[3 * t], triangles[3 * t + 1], triangles[3 * t + 2]);
        }

        // Join panes of one window.
        var joined = new int[parts.Count];
        for (int i = 0; i < joined.Length; i++)
        {
            joined[i] = i;
        }

        for (int i = 0; i < parts.Count; i++)
        {
            for (int j = i + 1; j < parts.Count; j++)
            {
                if (Vector3.Distance(parts[i].Center, parts[j].Center) < MergeMetres)
                {
                    Union(joined, i, j);
                }
            }
        }

        var windows = new Dictionary<int, Moments>();
        for (int i = 0; i < parts.Count; i++)
        {
            int root = Find(joined, i);
            if (windows.TryGetValue(root, out Moments? into))
            {
                into.Add(parts[i]);
            }
            else
            {
                windows[root] = parts[i];
            }
        }

        var result = new List<WindowShape>(windows.Count);
        foreach (Moments m in windows.Values)
        {
            if (m.Shape() is { } shape && shape.RadiusSquared >= LeastRadius * LeastRadius)
            {
                result.Add(shape);
            }
        }

        // Largest first, so the order does not depend on the dictionary's.
        result.Sort((x, y) => y.Area.CompareTo(x.Area));
        return result.ToArray();
    }

    private static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private static int Find(int[] parent, int i)
    {
        while (parent[i] != i)
        {
            parent[i] = parent[parent[i]];
            i = parent[i];
        }

        return i;
    }

    private static void Union(int[] parent, int a, int b)
    {
        int ra = Find(parent, a), rb = Find(parent, b);
        if (ra != rb)
        {
            parent[Math.Max(ra, rb)] = Math.Min(ra, rb);
        }
    }

    /// <summary>Area, first and second moments of a set of triangles (doubles: a window's moments are sums over
    /// hundreds of triangles), and the sum of their normals turned to agree with the first.</summary>
    private sealed class Moments
    {
        private double _area;
        private double _x, _y, _z;
        private double _xx, _yy, _zz, _xy, _xz, _yz;
        private Vector3 _normal;
        private Vector3 _reference;

        public Vector3 Center => _area > 0.0 ? new Vector3((float)(_x / _area), (float)(_y / _area), (float)(_z / _area)) : default;

        public void Add(Vector3 a, Vector3 b, Vector3 c)
        {
            Vector3 cross = Vector3.Cross(b - a, c - a);
            double area = 0.5 * cross.Length();
            Vector3 g = (a + b + c) / 3f;
            // The second moment of a uniform triangle about its middle is a twelfth of the sum over its corners.
            Vector3 da = a - g, db = b - g, dc = c - g;
            _area += area;
            _x += area * g.X;
            _y += area * g.Y;
            _z += area * g.Z;
            _xx += area * (g.X * (double)g.X + (da.X * da.X + db.X * db.X + dc.X * dc.X) / 12.0);
            _yy += area * (g.Y * (double)g.Y + (da.Y * da.Y + db.Y * db.Y + dc.Y * dc.Y) / 12.0);
            _zz += area * (g.Z * (double)g.Z + (da.Z * da.Z + db.Z * db.Z + dc.Z * dc.Z) / 12.0);
            _xy += area * (g.X * (double)g.Y + (da.X * da.Y + db.X * db.Y + dc.X * dc.Y) / 12.0);
            _xz += area * (g.X * (double)g.Z + (da.X * da.Z + db.X * db.Z + dc.X * dc.Z) / 12.0);
            _yz += area * (g.Y * (double)g.Z + (da.Y * da.Z + db.Y * db.Z + dc.Y * dc.Z) / 12.0);
            AddNormal(cross);
        }

        public void Add(Moments other)
        {
            _area += other._area;
            _x += other._x;
            _y += other._y;
            _z += other._z;
            _xx += other._xx;
            _yy += other._yy;
            _zz += other._zz;
            _xy += other._xy;
            _xz += other._xz;
            _yz += other._yz;
            AddNormal(other._normal);
        }

        private void AddNormal(Vector3 n)
        {
            if (_reference == default && n.LengthSquared() > 0f)
            {
                _reference = n;
            }

            _normal += Vector3.Dot(n, _reference) < 0f ? -n : n;
        }

        public WindowShape? Shape()
        {
            if (!(_area > 0.0) || !(_normal.LengthSquared() > 0f))
            {
                return null;
            }

            double cx = _x / _area, cy = _y / _area, cz = _z / _area;
            // Covariance about the middle.
            double sxx = _xx / _area - cx * cx, syy = _yy / _area - cy * cy, szz = _zz / _area - cz * cz;
            double sxy = _xy / _area - cx * cy, sxz = _xz / _area - cx * cz, syz = _yz / _area - cy * cz;
            Vector3 n = Vector3.Normalize(_normal);
            Vector3 u = Vector3.Normalize(Vector3.Cross(n, MathF.Abs(n.X) < 0.9f ? Vector3.UnitX : Vector3.UnitY));
            Vector3 v = Vector3.Cross(n, u);
            double uu = Quadratic(u, u, sxx, syy, szz, sxy, sxz, syz);
            double vv = Quadratic(v, v, sxx, syy, szz, sxy, sxz, syz);
            double uv = Quadratic(u, v, sxx, syy, szz, sxy, sxz, syz);
            // A uniform ellipse with semi-axes a and b has variances a^2/4 and b^2/4 along them, so a * b is four
            // times the square root of the in-plane covariance's determinant.
            double det = Math.Max(uu * vv - uv * uv, 0.0);
            float radiusSquared = (float)(4.0 * Math.Sqrt(det));
            return new WindowShape(new Vector3((float)cx, (float)cy, (float)cz), n, radiusSquared, (float)_area);
        }

        private static double Quadratic(Vector3 a, Vector3 b, double sxx, double syy, double szz, double sxy, double sxz, double syz) =>
            a.X * (sxx * b.X + sxy * b.Y + sxz * b.Z)
            + a.Y * (sxy * b.X + syy * b.Y + syz * b.Z)
            + a.Z * (sxz * b.X + syz * b.Y + szz * b.Z);
    }
}
