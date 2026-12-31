using Godot;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// Simple flat-shaded pieces built in code, about one world unit long and facing +X. Surface 0 takes the
/// unit's paint, 1 the dark fittings, 2 a darker paint, 3 the faction's markings, 4 the outline.
/// </summary>
public static class PieceMeshes
{
    private static ArrayMesh _army, _navy, _airForce;

    public static ArrayMesh For(UnitType type) => type switch
    {
        UnitType.ARMY => _army ??= Tank(),
        UnitType.AIR_FORCE => _airForce ??= Plane(),
        _ => _navy ??= Ship(),
    };

    private static ArrayMesh Tank()
    {
        Part body = new(), dark = new(), trim = new(), mark = new();
        foreach (float side in new[] { -1f, 1f })
        {
            dark.Extrude(side * 0.135f, side * 0.265f, new(-0.42f, 0.11f), new(-0.35f, 0.01f), new(0.29f, 0.01f), new(0.42f, 0.12f), new(0.39f, 0.20f), new(-0.40f, 0.20f));
            for (int i = 0; i < 5; i++)
                trim.Rod(new(-0.28f + i * 0.13f, 0.075f, side * 0.26f), new(-0.28f + i * 0.13f, 0.075f, side * 0.28f), 0.055f, 0.045f);
            body.Extrude(side * 0.13f, side * 0.275f, new(-0.42f, 0.205f), new(0.33f, 0.205f), new(0.20f, 0.29f), new(-0.38f, 0.29f));
        }
        body.Extrude(-0.135f, 0.135f, new(-0.38f, 0.09f), new(0.36f, 0.09f), new(0.43f, 0.17f), new(0.20f, 0.29f), new(-0.38f, 0.29f), new(-0.43f, 0.20f));
        mark.Box(new(-0.29f, 0.297f, 0), new(0.14f, 0.015f, 0.30f));

        mark.Loft(Oval(-0.03f, 0.29f, 0.20f, 0.165f), Oval(-0.05f, 0.42f, 0.145f, 0.12f));
        mark.Box(new(-0.23f, 0.365f, 0), new(0.14f, 0.08f, 0.17f));
        trim.Box(new(0.145f, 0.355f, 0), new(0.08f, 0.09f, 0.13f));
        dark.Rod(new(0.17f, 0.36f, 0), new(0.52f, 0.375f, 0), 0.026f, 0.020f);
        dark.Rod(new(0.51f, 0.375f, 0), new(0.58f, 0.378f, 0), 0.034f, 0.034f);
        trim.Rod(new(-0.09f, 0.42f, 0.045f), new(-0.09f, 0.455f, 0.045f), 0.052f, 0.045f);
        return Commit(body, dark, trim, mark);
    }

    private static ArrayMesh Ship()
    {
        Part hull = new(), dark = new(), trim = new(), mark = new();
        dark.Loft(Deck(0.45f, 0.075f, -0.06f), Deck(0.49f, 0.095f, 0.025f));
        hull.Loft(Deck(0.49f, 0.095f, 0.025f), Deck(0.55f, 0.115f, 0.115f));
        mark.Loft(Deck(0.52f, 0.10f, 0.115f), Deck(0.52f, 0.10f, 0.125f));

        mark.Box(new(-0.03f, 0.165f, 0), new(0.38f, 0.08f, 0.14f));
        hull.Loft(Oval(0.11f, 0.20f, 0.075f, 0.06f), Oval(0.10f, 0.30f, 0.06f, 0.05f));
        trim.Loft(Oval(0.11f, 0.30f, 0.075f, 0.065f), Oval(0.11f, 0.325f, 0.07f, 0.06f));
        hull.Box(new(-0.20f, 0.225f, 0), new(0.07f, 0.05f, 0.08f));
        foreach (float x in new[] { 0f, -0.11f })
        {
            mark.Rod(new(x, 0.20f, 0), new(x - 0.02f, 0.33f, 0), 0.040f, 0.034f);
            dark.Rod(new(x - 0.02f, 0.33f, 0), new(x - 0.024f, 0.355f, 0), 0.037f, 0.037f);
        }
        dark.Rod(new(0.08f, 0.32f, 0), new(0.07f, 0.50f, 0), 0.011f, 0.006f);
        dark.Box(new(0.075f, 0.43f, 0), new(0.012f, 0.012f, 0.13f));
        dark.Rod(new(-0.21f, 0.25f, 0), new(-0.22f, 0.40f, 0), 0.010f, 0.006f);

        trim.Rod(new(0.235f, 0.12f, 0), new(0.235f, 0.17f, 0), 0.055f, 0.055f);
        foreach ((float x, float y, float aim) in new[] { (0.36f, 0.125f, 1f), (0.235f, 0.17f, 1f), (-0.34f, 0.125f, -1f) })
        {
            trim.Extrude(-0.05f, 0.05f, new(x - 0.055f * aim, y), new(x + 0.055f * aim, y), new(x + 0.04f * aim, y + 0.055f), new(x - 0.055f * aim, y + 0.06f));
            foreach (float z in new[] { -0.024f, 0.024f })
                dark.Rod(new(x + 0.04f * aim, y + 0.03f, z), new(x + 0.17f * aim, y + 0.05f, z), 0.011f, 0.009f);
        }
        return Commit(hull, dark, trim, mark);
    }

    private static ArrayMesh Plane()
    {
        Part body = new(), dark = new(), trim = new(), mark = new();
        body.Rod(new(-0.44f, 0.03f, 0), new(-0.05f, 0.005f, 0), 0.022f, 0.072f);
        body.Rod(new(-0.05f, 0.005f, 0), new(0.26f, 0, 0), 0.072f, 0.070f);
        mark.Rod(new(-0.24f, 0.018f, 0), new(-0.14f, 0.012f, 0), 0.054f, 0.067f);
        trim.Rod(new(0.26f, 0, 0), new(0.35f, 0, 0), 0.072f, 0.052f);
        foreach (float side in new[] { -1f, 1f })
        {
            body.Loft(Wing(0.23f, -0.05f, -0.02f, 0.020f, 0), Wing(0.191f, -0.024f, 0, 0.015f, side * 0.26f));
            mark.Loft(Wing(0.191f, -0.024f, 0, 0.015f, side * 0.26f), Wing(0.17f, -0.01f, 0.01f, 0.012f, side * 0.40f));
            mark.Loft(Wing(0.17f, -0.01f, 0.01f, 0.012f, side * 0.40f), Wing(0.12f, 0.03f, 0.02f, 0.005f, side * 0.53f));
            body.Loft(Wing(-0.29f, -0.42f, 0.035f, 0.010f, 0), Wing(-0.34f, -0.42f, 0.035f, 0.006f, side * 0.19f));
            dark.Rod(new(0.18f, 0, side * 0.20f), new(0.29f, 0, side * 0.20f), 0.010f, 0.010f, 6);
        }
        mark.Extrude(-0.010f, 0.010f, new(-0.30f, 0.04f), new(-0.44f, 0.04f), new(-0.45f, 0.19f), new(-0.39f, 0.19f));
        dark.Loft(Rect(-0.12f, 0.12f, 0.045f, 0.05f), Rect(-0.05f, 0.07f, 0.028f, 0.12f));
        dark.Rod(new(0.35f, 0, 0), new(0.41f, 0, 0), 0.034f, 0.008f);
        dark.Box(new(0.365f, 0, 0), new(0.010f, 0.32f, 0.030f));
        dark.Box(new(0.365f, 0, 0), new(0.010f, 0.030f, 0.32f));
        return Commit(body, dark, trim, mark);
    }

    public const float CoinHeight = 0.075f;
    private static ArrayMesh _coin;

    /// <summary>The coin a unit stands on, one unit in radius: a flat face, then a bevel and a reeded edge. Coin3D.gdshader paints it.</summary>
    public static ArrayMesh Coin => _coin ??= BuildCoin();

    private static ArrayMesh BuildCoin()
    {
        const int sides = 96;
        const float face = 0.965f, bevel = 0.02f, reed = 0.018f;
        SurfaceTool top = new(), edge = new();
        top.Begin(Mesh.PrimitiveType.Triangles);
        edge.Begin(Mesh.PrimitiveType.Triangles);
        top.SetNormal(Vector3.Up);

        void FacePoint(Vector2 at) => top.AddVertex(new Vector3(at.X * face, CoinHeight, at.Y * face));
        void Band(Vector3 a, Vector3 b, Vector3 belowA, Vector3 belowB)
        {
            edge.SetNormal((b - a).Cross(belowA - a).Normalized());
            foreach (Vector3 point in new[] { a, belowA, b, b, belowA, belowB }) edge.AddVertex(point);
        }

        for (int i = 0; i < sides; i++)
        {
            Vector2 from = Vector2.FromAngle(Mathf.Tau * i / sides), to = Vector2.FromAngle(Mathf.Tau * (i + 1) / sides);
            FacePoint(Vector2.Zero);
            FacePoint(from);
            FacePoint(to);

            // Every other corner is set back, which gives the grooves of a coin's edge.
            Vector2 outerFrom = from * (1 - reed * (i % 2)), outerTo = to * (1 - reed * ((i + 1) % 2));
            static Vector3 At(Vector2 p, float y) => new(p.X, y, p.Y);
            Band(At(from * face, CoinHeight), At(to * face, CoinHeight), At(outerFrom, CoinHeight - bevel), At(outerTo, CoinHeight - bevel));
            Band(At(outerFrom, CoinHeight - bevel), At(outerTo, CoinHeight - bevel), At(outerFrom, -0.03f), At(outerTo, -0.03f));
        }
        return edge.Commit(top.Commit());
    }

    /// <summary>One surface per part, then an outline shell round all of them.</summary>
    private static ArrayMesh Commit(params Part[] parts)
    {
        ArrayMesh mesh = new();
        foreach (Part part in parts) part.AddTo(mesh);
        Part.AddShell(mesh, parts);
        return mesh;
    }

    private static Vector3[] Oval(float x, float y, float halfX, float halfZ) => Enumerable.Range(0, 10)
        .Select(i => new Vector3(x + Mathf.Cos(Mathf.Tau * i / 10) * halfX, y, Mathf.Sin(Mathf.Tau * i / 10) * halfZ)).ToArray();

    /// <summary>A wing's cross-section at <paramref name="z"/>, thickest a third of the way back.</summary>
    private static Vector3[] Wing(float front, float back, float y, float halfThick, float z)
    {
        float thickest = Mathf.Lerp(front, back, 0.33f);
        return new Vector3[] { new(front, y, z), new(thickest, y + halfThick, z), new(back, y, z), new(thickest, y - halfThick, z) };
    }

    private static Vector3[] Rect(float x0, float x1, float halfZ, float y) =>
        new Vector3[] { new(x0, y, -halfZ), new(x1, y, -halfZ), new(x1, y, halfZ), new(x0, y, halfZ) };

    private static Vector3[] Deck(float halfLength, float halfZ, float y) => new Vector3[]
    {
        new(halfLength, y, 0), new(halfLength * 0.55f, y, halfZ), new(-halfLength * 0.8f, y, halfZ),
        new(-halfLength, y, halfZ * 0.5f), new(-halfLength, y, -halfZ * 0.5f),
        new(-halfLength * 0.8f, y, -halfZ), new(halfLength * 0.55f, y, -halfZ),
    };

    /// <summary>Triangles of one material, built up from convex solids.</summary>
    private sealed class Part
    {
        private readonly List<Vector3> _vertices = new(), _normals = new(), _outward = new();
        private readonly List<Color> _edges = new(); // how far each corner is from the triangle's three sides, for the worn edges

        public void Box(Vector3 center, Vector3 size) => Loft(
            Rect(-size.X / 2, size.X / 2, size.Z / 2, -size.Y / 2).Select(p => p + center).ToArray(),
            Rect(-size.X / 2, size.X / 2, size.Z / 2, size.Y / 2).Select(p => p + center).ToArray());

        /// <summary>A convex side view, given as (x, y) points, with thickness from one z to the other.</summary>
        public void Extrude(float fromZ, float toZ, params Vector2[] outline) => Loft(
            outline.Select(p => new Vector3(p.X, p.Y, fromZ)).ToArray(), outline.Select(p => new Vector3(p.X, p.Y, toZ)).ToArray());

        public void Rod(Vector3 from, Vector3 to, float fromRadius, float toRadius, int sides = 10)
        {
            Vector3 axis = (to - from).Normalized();
            Vector3 side = axis.Cross(Mathf.Abs(axis.Y) > 0.9f ? Vector3.Right : Vector3.Up).Normalized();
            Vector3[] Ring(Vector3 at, float radius) => Enumerable.Range(0, sides)
                .Select(i => at + side.Rotated(axis, Mathf.Tau * i / sides) * radius).ToArray();
            Loft(Ring(from, fromRadius), Ring(to, toRadius), true);
        }

        /// <summary>The convex solid between two rings with the same number of points. The sides of a <paramref name="round"/> one get no worn edges.</summary>
        public void Loft(Vector3[] a, Vector3[] b, bool round = false)
        {
            int first = _vertices.Count;
            Vector3 middle = a.Concat(b).Aggregate(Vector3.Zero, (sum, p) => sum + p) / (a.Length + b.Length);
            for (int i = 0; i < a.Length; i++)
            {
                int j = (i + 1) % a.Length;
                Triangle(a[i], a[j], b[j], middle, true, !round, false);
                Triangle(a[i], b[j], b[i], middle, false, true, !round);
                if (i == 0 || j == 0) continue;
                Triangle(a[0], a[i], a[j], middle, i == 1, true, j == a.Length - 1);
                Triangle(b[0], b[i], b[j], middle, i == 1, true, j == a.Length - 1);
            }

            // The outline grows along corner normals shared by the whole solid, so it does not split at the edges.
            Dictionary<Vector3, Vector3> corners = new();
            for (int i = first; i < _vertices.Count; i++)
                corners[_vertices[i]] = corners.GetValueOrDefault(_vertices[i]) + _normals[i];
            for (int i = first; i < _vertices.Count; i++) _outward.Add(corners[_vertices[i]].Normalized());
        }

        /// <summary>Faces away from <paramref name="middle"/> whatever order the points came in; Godot's front face is clockwise. The flags say which sides are edges of the solid.</summary>
        private void Triangle(Vector3 a, Vector3 b, Vector3 c, Vector3 middle, bool ab, bool bc, bool ca)
        {
            // A side that is no edge of the solid, such as a face's diagonal, counts as far away everywhere.
            float area = (b - a).Cross(c - a).Length();
            float Across(bool edge, Vector3 p, Vector3 q) => edge ? Mathf.Min(1, area / Mathf.Max(p.DistanceTo(q), 0.0001f)) : 1;
            static float On(bool edge) => edge ? 0 : 1;
            Color atA = new(On(ab), Across(bc, b, c), On(ca)), atB = new(On(ab), On(bc), Across(ca, c, a)), atC = new(Across(ab, a, b), On(bc), On(ca));
            Vector3 normal = (b - a).Cross(c - a).Normalized();
            if (normal.Dot((a + b + c) / 3 - middle) > 0) (b, c, atB, atC) = (c, b, atC, atB);
            else normal = -normal;
            _vertices.AddRange(new[] { a, b, c });
            _edges.AddRange(new[] { atA, atB, atC });
            _normals.AddRange(new[] { normal, normal, normal });
        }

        public void AddTo(ArrayMesh mesh) => AddSurface(mesh, _vertices, _normals, _edges);

        public static void AddShell(ArrayMesh mesh, Part[] parts) =>
            AddSurface(mesh, parts.SelectMany(p => p._vertices), parts.SelectMany(p => p._outward));

        private static void AddSurface(ArrayMesh mesh, IEnumerable<Vector3> vertices, IEnumerable<Vector3> normals, IEnumerable<Color> edges = null)
        {
            Godot.Collections.Array arrays = new();
            arrays.Resize((int)Mesh.ArrayType.Max);
            arrays[(int)Mesh.ArrayType.Vertex] = vertices.ToArray();
            arrays[(int)Mesh.ArrayType.Normal] = normals.ToArray();
            if (edges != null) arrays[(int)Mesh.ArrayType.Color] = edges.ToArray();
            mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
        }
    }
}
