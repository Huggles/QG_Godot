using Godot;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// Simple flat-shaded pieces built in code, about one world unit long and facing +X. Surface 0 takes the
/// faction color, surface 1 the dark fittings.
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
        Part body = new(), dark = new();
        dark.Box(new(0, 0.09f, -0.18f), new(0.82f, 0.17f, 0.13f));
        dark.Box(new(0, 0.09f, 0.18f), new(0.82f, 0.17f, 0.13f));
        body.Loft(Rect(-0.42f, 0.44f, 0.12f, 0.10f), Rect(-0.40f, 0.28f, 0.22f, 0.28f));
        body.Loft(Rect(-0.26f, 0.14f, 0.16f, 0.29f), Rect(-0.20f, 0.06f, 0.12f, 0.43f));
        dark.Rod(new(0.08f, 0.36f, 0), new(0.55f, 0.38f, 0), 0.028f, 0.024f);
        dark.Rod(new(-0.10f, 0.43f, 0), new(-0.10f, 0.47f, 0), 0.06f, 0.05f);
        return Commit(body, dark);
    }

    private static ArrayMesh Ship()
    {
        Part hull = new(), dark = new();
        hull.Loft(Deck(0.42f, 0.07f, -0.06f), Deck(0.54f, 0.115f, 0.12f));
        hull.Box(new(-0.02f, 0.17f, 0), new(0.40f, 0.10f, 0.13f));
        hull.Box(new(0.08f, 0.27f, 0), new(0.13f, 0.12f, 0.10f));
        dark.Rod(new(-0.08f, 0.22f, 0), new(-0.10f, 0.36f, 0), 0.045f, 0.04f);
        dark.Rod(new(0.08f, 0.33f, 0), new(0.08f, 0.50f, 0), 0.012f, 0.006f);
        foreach ((float x, float aim) in new[] { (0.29f, 1f), (-0.32f, -1f) })
        {
            dark.Box(new(x, 0.155f, 0), new(0.11f, 0.07f, 0.10f));
            dark.Rod(new(x, 0.165f, -0.025f), new(x + 0.16f * aim, 0.185f, -0.025f), 0.011f, 0.011f);
            dark.Rod(new(x, 0.165f, 0.025f), new(x + 0.16f * aim, 0.185f, 0.025f), 0.011f, 0.011f);
        }
        return Commit(hull, dark);
    }

    private static ArrayMesh Plane()
    {
        Part body = new(), dark = new();
        body.Rod(new(-0.42f, 0.02f, 0), new(0.10f, 0, 0), 0.03f, 0.075f);
        body.Rod(new(0.10f, 0, 0), new(0.36f, 0, 0), 0.075f, 0.055f);
        body.Loft(Rect(0.0f, 0.22f, 0.46f, -0.02f), Rect(0.02f, 0.20f, 0.45f, 0.01f));
        body.Loft(Rect(-0.42f, -0.30f, 0.17f, 0.02f), Rect(-0.41f, -0.31f, 0.16f, 0.04f));
        body.Box(new(-0.37f, 0.10f, 0), new(0.10f, 0.15f, 0.02f));
        dark.Box(new(0.04f, 0.08f, 0), new(0.17f, 0.06f, 0.07f));
        dark.Box(new(0.37f, 0, 0), new(0.012f, 0.30f, 0.03f));
        return Commit(body, dark);
    }

    private static ArrayMesh Commit(params Part[] parts)
    {
        ArrayMesh mesh = new();
        foreach (Part part in parts) part.AddTo(mesh);
        return mesh;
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
        private readonly List<Vector3> _vertices = new(), _normals = new();

        public void Box(Vector3 center, Vector3 size) => Loft(
            Rect(-size.X / 2, size.X / 2, size.Z / 2, -size.Y / 2).Select(p => p + center).ToArray(),
            Rect(-size.X / 2, size.X / 2, size.Z / 2, size.Y / 2).Select(p => p + center).ToArray());

        public void Rod(Vector3 from, Vector3 to, float fromRadius, float toRadius, int sides = 10)
        {
            Vector3 axis = (to - from).Normalized();
            Vector3 side = axis.Cross(Mathf.Abs(axis.Y) > 0.9f ? Vector3.Right : Vector3.Up).Normalized();
            Vector3[] Ring(Vector3 at, float radius) => Enumerable.Range(0, sides)
                .Select(i => at + side.Rotated(axis, Mathf.Tau * i / sides) * radius).ToArray();
            Loft(Ring(from, fromRadius), Ring(to, toRadius));
        }

        /// <summary>The convex solid between two rings with the same number of points.</summary>
        public void Loft(Vector3[] a, Vector3[] b)
        {
            Vector3 middle = a.Concat(b).Aggregate(Vector3.Zero, (sum, p) => sum + p) / (a.Length + b.Length);
            for (int i = 0; i < a.Length; i++)
            {
                int j = (i + 1) % a.Length;
                Triangle(a[i], a[j], b[j], middle);
                Triangle(a[i], b[j], b[i], middle);
                if (i == 0 || j == 0) continue;
                Triangle(a[0], a[i], a[j], middle);
                Triangle(b[0], b[i], b[j], middle);
            }
        }

        /// <summary>Faces away from <paramref name="middle"/> whatever order the points came in; Godot's front face is clockwise.</summary>
        private void Triangle(Vector3 a, Vector3 b, Vector3 c, Vector3 middle)
        {
            Vector3 normal = (b - a).Cross(c - a).Normalized();
            if (normal.Dot((a + b + c) / 3 - middle) > 0) (b, c) = (c, b);
            else normal = -normal;
            _vertices.AddRange(new[] { a, b, c });
            _normals.AddRange(new[] { normal, normal, normal });
        }

        public void AddTo(ArrayMesh mesh)
        {
            Godot.Collections.Array arrays = new();
            arrays.Resize((int)Mesh.ArrayType.Max);
            arrays[(int)Mesh.ArrayType.Vertex] = _vertices.ToArray();
            arrays[(int)Mesh.ArrayType.Normal] = _normals.ToArray();
            mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
        }
    }
}
