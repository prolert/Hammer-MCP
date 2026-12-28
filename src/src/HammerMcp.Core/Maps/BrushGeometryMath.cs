using System.Globalization;

namespace HammerMcp.Core.Maps;

public static partial class BrushGeometry
{
    private const double Epsilon = 1e-5;
    private readonly record struct P(double X, double Y, double Z)
    {
        public static P operator +(P a, P b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
        public static P operator -(P a, P b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
        public static P operator -(P a) => new(-a.X, -a.Y, -a.Z);
        public static P operator *(P a, double s) => new(a.X * s, a.Y * s, a.Z * s);
        public static P operator /(P a, double s) => a * (1 / s);
        public double Length => Math.Sqrt(Dot(this, this));
        public BrushGeometryPoint Public => new(Clean(X), Clean(Y), Clean(Z));
    }
    private readonly record struct GPlane(P N, double D)
    {
        public double Distance(P p) => Dot(N, p) - D;
        public GPlane Reverse => new(-N, -D);
    }
    private sealed record ShapeFace(GPlane Plane, P[] Polygon, FaceSource? Source);
    private sealed record Shape(ShapeFace[] Faces, P[] Vertices, double Volume);

    private static double Dot(P a, P b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
    private static P Cross(P a, P b) => new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
    private static bool Near(P a, P b) => (a - b).Length <= Epsilon;
    private static double Clean(double x) => Math.Abs(x) < 1e-10 ? 0 : x;
    private static P Private(BrushGeometryPoint point)
    {
        if (!double.IsFinite(point.X) || !double.IsFinite(point.Y) || !double.IsFinite(point.Z) ||
            Math.Max(Math.Abs(point.X), Math.Max(Math.Abs(point.Y), Math.Abs(point.Z))) > 1e8)
            throw new ArgumentException("Coordinates must be finite and within 100000000 HU.");
        return new(point.X, point.Y, point.Z);
    }
    private static P Point(string value)
    {
        var values = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (values.Length != 3 || !double.TryParse(values[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x) ||
            !double.TryParse(values[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var y) ||
            !double.TryParse(values[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var z)) throw Invalid("Invalid VMF plane point.");
        return Private(new(x, y, z));
    }
    private static GPlane ReadPlane(string text)
    {
        var parts = text.Split(['(', ')'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 3) throw Invalid("A VMF plane needs three XYZ samples.");
        P a = Point(parts[0]), b = Point(parts[1]), c = Point(parts[2]);
        return Plane(a, c, b); // Source's winding is opposite the conventional cross-product winding.
    }
    private static GPlane Plane(P a, P b, P c)
    {
        var n = Cross(b - a, c - a);
        if (n.Length <= 1e-10) throw Invalid("Degenerate brush face.");
        n /= n.Length;
        return new(n, Dot(n, a));
    }
    private static GPlane Plane(BrushGeometryPoint point, BrushGeometryPoint normal)
    {
        var n = Private(normal);
        if (n.Length <= 1e-12) throw new ArgumentException("Plane normal must be nonzero.");
        n /= n.Length;
        return new(n, Dot(n, Private(point)));
    }
    private static bool SamePlane(GPlane a, GPlane b) => (a.N - b.N).Length < 1e-9 && Math.Abs(a.D - b.D) < Epsilon;
    private static string Number(double n) => Clean(n).ToString("G17", CultureInfo.InvariantCulture);
    private static string Coordinates(P p) => $"{Number(p.X)} {Number(p.Y)} {Number(p.Z)}";
    private static string PlaneText(IReadOnlyList<P> polygon)
    {
        for (int i = 1; i + 1 < polygon.Count; i++)
            if (Cross(polygon[i] - polygon[0], polygon[i + 1] - polygon[0]).Length > Epsilon)
                return $"({Coordinates(polygon[0])}) ({Coordinates(polygon[i + 1])}) ({Coordinates(polygon[i])})";
        throw Invalid("Cannot serialize a degenerate polygon.");
    }

    private static Shape Build(ShapeFace[] sides)
    {
        if (sides.Length is < 4 or > 128) throw Invalid("An ordinary brush must have 4..128 faces.");
        for (int i = 0; i < sides.Length; i++)
            for (int j = 0; j < i; j++)
                if (SamePlane(sides[i].Plane, sides[j].Plane)) throw Invalid("Brush contains duplicate or redundant coplanar sides.");
        var vertices = new List<P>();
        for (int i = 0; i < sides.Length - 2; i++)
            for (int j = i + 1; j < sides.Length - 1; j++)
                for (int k = j + 1; k < sides.Length; k++)
                {
                    var a = sides[i].Plane; var b = sides[j].Plane; var c = sides[k].Plane;
                    double determinant = Dot(a.N, Cross(b.N, c.N));
                    if (Math.Abs(determinant) < 1e-10) continue;
                    var p = (Cross(b.N, c.N) * a.D + Cross(c.N, a.N) * b.D + Cross(a.N, b.N) * c.D) / determinant;
                    if (!double.IsFinite(p.X) || !double.IsFinite(p.Y) || !double.IsFinite(p.Z) ||
                        sides.Any(s => s.Plane.Distance(p) > Epsilon) || vertices.Any(q => Near(p, q))) continue;
                    vertices.Add(p);
                }
        if (vertices.Count < 4) throw Invalid("Planes do not enclose a positive-volume convex brush.");
        var ordered = vertices.OrderBy(p => Clean(p.X)).ThenBy(p => Clean(p.Y)).ThenBy(p => Clean(p.Z)).ToArray();
        var faces = sides.Select(s => s with { Polygon = Order(ordered.Where(p => Math.Abs(s.Plane.Distance(p)) <= Epsilon).ToArray(), s.Plane.N) }).ToArray();
        if (faces.Any(f => f.Polygon.Length < 3 || Area(f.Polygon) <= Epsilon * Epsilon)) throw Invalid("Brush contains an inactive or degenerate face.");
        var edgeCounts = new Dictionary<(int A, int B), int>();
        foreach (var f in faces)
            for (int i = 0; i < f.Polygon.Length; i++)
            {
                int a = Array.FindIndex(ordered, p => Near(p, f.Polygon[i]));
                int b = Array.FindIndex(ordered, p => Near(p, f.Polygon[(i + 1) % f.Polygon.Length]));
                var key = (Math.Min(a, b), Math.Max(a, b));
                edgeCounts[key] = edgeCounts.GetValueOrDefault(key) + 1;
            }
        if (edgeCounts.Values.Any(c => c != 2) || ordered.Length - edgeCounts.Count + faces.Length != 2)
            throw Invalid("Planes form an open or non-manifold brush.");
        double volume = Volume(faces);
        if (!(volume > Epsilon * Epsilon * Epsilon) || !double.IsFinite(volume)) throw Invalid("Brush has no finite positive volume.");
        return new(faces, ordered, volume);
    }

    private static P[] Order(P[] polygon, P normal)
    {
        if (polygon.Length < 3) return polygon;
        var centre = polygon.Aggregate(new P(), (a, b) => a + b) / polygon.Length;
        var u = Cross(Math.Abs(normal.Z) < .9 ? new(0, 0, 1) : new(1, 0, 0), normal);
        u /= u.Length;
        var v = Cross(normal, u);
        return polygon.OrderBy(p => Math.Atan2(Dot(p - centre, v), Dot(p - centre, u))).ToArray();
    }
    private static double Area(IReadOnlyList<P> polygon)
    {
        var sum = new P();
        for (int i = 1; i + 1 < polygon.Count; i++) sum += Cross(polygon[i] - polygon[0], polygon[i + 1] - polygon[0]);
        return sum.Length / 2;
    }
    private static double Volume(IReadOnlyList<ShapeFace> faces)
    {
        var points = faces.SelectMany(f => f.Polygon).ToArray();
        if (points.Length == 0) return 0;
        var centre = points.Aggregate(new P(), (a, b) => a + b) / points.Length;
        double volume = 0;
        foreach (var face in faces)
            for (int i = 1; i + 1 < face.Polygon.Length; i++)
                volume += Dot(face.Polygon[0] - centre, Cross(face.Polygon[i] - centre, face.Polygon[i + 1] - centre)) / 6;
        return volume;
    }

    private static Shape? Clip(Shape body, GPlane plane, FaceSource? capSource = null)
    {
        if (body.Vertices.All(p => plane.Distance(p) <= Epsilon)) return body;
        if (body.Vertices.All(p => plane.Distance(p) >= -Epsilon)) return null;
        var faces = new List<ShapeFace>();
        var cap = new List<P>();
        foreach (var face in body.Faces)
        {
            var polygon = new List<P>();
            P a = face.Polygon[^1]; double da = plane.Distance(a);
            foreach (var b in face.Polygon)
            {
                double db = plane.Distance(b);
                if (da < 0 != db < 0)
                {
                    var p = a + (b - a) * (da / (da - db));
                    if (!polygon.Any(q => Near(q, p))) polygon.Add(p);
                    if (!cap.Any(q => Near(q, p))) cap.Add(p);
                }
                if (db <= Epsilon && !polygon.Any(q => Near(q, b))) polygon.Add(b);
                if (Math.Abs(db) <= Epsilon && !cap.Any(q => Near(q, b))) cap.Add(b);
                (a, da) = (b, db);
            }
            if (polygon.Count >= 3 && Area(polygon) > Epsilon * Epsilon) faces.Add(face with { Polygon = polygon.ToArray() });
        }
        if (cap.Count < 3) return null;
        faces.Add(new(plane, Order(cap.ToArray(), plane.N), capSource));
        double volume = Volume(faces);
        if (volume <= Epsilon * Epsilon * Epsilon) return null;
        var vertices = new List<P>();
        foreach (var p in faces.SelectMany(f => f.Polygon)) if (!vertices.Any(q => Near(p, q))) vertices.Add(p);
        return new(faces.ToArray(), vertices.ToArray(), volume);
    }

    private static BrushGeometryMesh Public(Brush brush)
    {
        var body = brush.Body;
        var vertices = body.Vertices.Select((p, i) => new BrushGeometryVertex(i, p.Public)).ToArray();
        var edges = new Dictionary<(int A, int B), List<int>>();
        var faces = body.Faces.Select(f =>
        {
            int[] indices = f.Polygon.Select(p => Array.FindIndex(body.Vertices, q => Near(p, q))).ToArray();
            for (int i = 0; i < indices.Length; i++)
            {
                int a = indices[i], b = indices[(i + 1) % indices.Length];
                var key = (Math.Min(a, b), Math.Max(a, b));
                if (!edges.TryGetValue(key, out var ids)) edges[key] = ids = [];
                ids.Add(f.Source!.Id);
            }
            return new BrushGeometryFace(f.Source!.Id, f.Source.Material, indices, f.Polygon.Select(p => p.Public).ToArray(), f.Plane.N.Public, Clean(f.Plane.D));
        }).ToArray();
        return new(brush.Id, brush.EntityId, vertices, edges.OrderBy(kv => kv.Key.A).ThenBy(kv => kv.Key.B)
            .Select((kv, i) => new BrushGeometryEdge(i, kv.Key.A, kv.Key.B, kv.Value.ToArray())).ToArray(), faces, body.Volume);
    }
}
