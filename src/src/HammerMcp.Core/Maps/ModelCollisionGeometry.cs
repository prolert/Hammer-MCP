using System.Globalization;
using System.Numerics;
using HammerMcp.Core.Assets;

namespace HammerMcp.Core.Maps;

/// <summary>Verified world triangles. ConvexParts means the parts are separate collision volumes, never one enclosing hull.</summary>
public sealed class ModelCollisionBody
{
    public int Id { get; }
    public string Source { get; }
    public IReadOnlyList<Vector3[]> Parts { get; }
    public bool ConvexParts { get; }
    public bool Closed { get; }
    public int TriangleCount => Triangles.Length / 3;
    internal Vector3[] Triangles { get; }
    internal ConvexSolid[] Solids { get; }

    public ModelCollisionBody(int id, string source, IReadOnlyList<Vector3[]> parts, bool convexParts)
    {
        if (parts.Count is < 1 or > 2048 || parts.Sum(p => (long)p.Length) > 3_000_000 ||
            parts.Any(p => p.Length == 0 || p.Length % 3 != 0 || p.Any(v => !ModelCollisionGeometry.Finite(v))))
            throw new InvalidDataException("Use 1..2048 nonempty parts, at most 1000000 finite triangles within Source bounds.");
        Id = id; Source = source; ConvexParts = convexParts;
        Parts = parts.Select(p => (Vector3[])p.Clone()).ToArray();
        Triangles = Parts.SelectMany(p => p).ToArray();
        Solids = convexParts ? Parts.Select(p => ConvexSolid.FromTriangles(p) ??
            throw new InvalidDataException("A physics part does not enclose a convex volume.")).ToArray() : [];
        Closed = convexParts ? Parts.All(IsClosed) : IsClosed(Triangles);
        if (convexParts && (!Closed || Parts.Where((p, i) => p.Any(v => Solids[i].DepthOf(v) < -.05f)).Any()))
            throw new InvalidDataException("Physics parts must be closed convex triangle volumes.");
    }

    // The brush plane reader already proves closure. Its independently clipped polygons can differ
    // by a float ULP at shared corners, so triangle-edge equality is not a valid second closure test.
    internal ModelCollisionBody(int id, Vector3[] triangles, ConvexSolid brush)
    {
        Id = id; Source = "brush planes"; Parts = [triangles]; Triangles = triangles;
        ConvexParts = true; Closed = true; Solids = [brush];
    }

    private static bool IsClosed(Vector3[] triangles)
    {
        var edges = new Dictionary<(Vector3, Vector3), int>();
        double tetrahedra = 0; var reference = triangles[0];
        for (int i = 0; i < triangles.Length; i += 3)
        {
            var a = triangles[i]; var b = triangles[i + 1]; var c = triangles[i + 2];
            if (Vector3.Cross(b - a, c - a).LengthSquared() < 1e-12f) continue;
            tetrahedra += Math.Abs(Vector3.Dot(a - reference, Vector3.Cross(b - reference, c - reference)));
            Edge(a, b); Edge(b, c); Edge(c, a);
        }
        return tetrahedra > 1e-8 && edges.Count > 0 && edges.Values.All(n => n == 2);
        void Edge(Vector3 a, Vector3 b)
        {
            int order = a.X.CompareTo(b.X); if (order == 0) order = a.Y.CompareTo(b.Y); if (order == 0) order = a.Z.CompareTo(b.Z);
            var key = order < 0 ? (a, b) : (b, a);
            edges[key] = edges.GetValueOrDefault(key) + 1;
        }
    }
}

public sealed record ModelCollisionPoint(string Status, bool? Inside, float SurfaceDistance, float[] Nearest);
public sealed record ModelCollisionRay(bool Hit, float? Distance, float? ExitDistance, bool? StartInside, float[]? Position, float[]? Normal);

/// <summary>Source 1 collision and render geometry. Distances use Hammer units; no file is changed.</summary>
public static class ModelCollisionGeometry
{
    public static ModelCollisionBody LoadProp(VmfEntity entity, AssetResolver assets, string geometry = "physics", string fallback = "none")
    {
        if (geometry is not ("physics" or "mesh") || fallback is not ("none" or "mesh"))
            throw new InvalidDataException("geometry must be physics or mesh; fallback must be none or mesh.");
        var kv = entity.KeyValues;
        string model = (kv.GetValueOrDefault("model") ?? "").Replace('\\', '/');
        if (!entity.ClassName.StartsWith("prop_", StringComparison.OrdinalIgnoreCase) ||
            !model.StartsWith("models/", StringComparison.OrdinalIgnoreCase) || !model.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase) ||
            model.Any(c => c is ':' or '"' or '\0' or '\r' or '\n') || model.Split('/').Any(s => s is "" or "." or ".."))
            throw new InvalidDataException("Target must be a prop with a safe models/*.mdl path.");
        if (entity.Origin is not { } origin || VmfEntities.ParseVector(kv.GetValueOrDefault("angles") ?? "0 0 0") is not { } angles ||
            !float.TryParse(kv.GetValueOrDefault("uniformscale") ?? kv.GetValueOrDefault("modelscale") ?? "1", NumberStyles.Float,
                CultureInfo.InvariantCulture, out float scale) ||
            !int.TryParse(kv.GetValueOrDefault("body") ?? "0", NumberStyles.Integer, CultureInfo.InvariantCulture, out int body) || body < 0)
            throw new InvalidDataException("Invalid prop position, angles, body or scale.");
        var transform = StudioMesh.Transform(origin, angles, scale);
        string stem = model[..^4];
        var mdl = Read(assets, model);
        if (mdl.Length < 240 || !mdl.AsSpan(0, 4).SequenceEqual("IDST"u8) || BitConverter.ToInt32(mdl, 4) is < 44 or > 49)
            throw new InvalidDataException("Unsupported Source 1 studio model.");
        if (geometry == "physics")
        {
            // bodygroups and externally driven animation cannot be inferred from a single .phy.
            var bytes = assets.Read(stem + ".phy")?.Data;
            var parts = kv.GetValueOrDefault("solid") == "0" || body != 0 || bytes is null || bytes.Length < 16 ||
                bytes.Length > 64 * 1024 * 1024 || BitConverter.ToInt32(bytes, 12) != BitConverter.ToInt32(mdl, 8)
                ? null : PhyModel.Read(bytes);
            if (parts is { Count: > 0 })
            {
                try { return new(entity.Id, "physics .phy", parts.Select(p => p.Select(v => Vector3.Transform(v, transform)).ToArray()).ToArray(), true); }
                catch (InvalidDataException) when (fallback == "mesh") { }
            }
            if (fallback == "none")
                throw new InvalidDataException("No verified physics: missing/unsupported .phy, solid=0 or nonzero body. Choose geometry=mesh or fallback=mesh explicitly.");
        }
        // StudioMesh applies StudioPose to the first sequence's first frame before the entity transform.
        var mesh = StudioMesh.Read(mdl, Read(assets, stem + ".vvd"),
            assets.Read(stem + ".dx90.vtx")?.Data is { } vtx ? Limited(vtx) : Read(assets, stem + ".vtx"), transform, body);
        return new(entity.Id, geometry == "mesh" ? "LOD0 mesh, first sequence/frame" : "explicit mesh fallback, first sequence/frame", [mesh], false);
    }

    public static ModelCollisionBody FromBrush(VmfBrush brush)
    {
        if (brush.Faces.Any(f => f.HasDisplacement)) throw new InvalidDataException("A displacement is a surface, not a closed brush collision volume.");
        var solid = ConvexSolid.FromBrush(brush) ?? throw new InvalidDataException("Brush planes do not form a closed convex volume.");
        var triangles = new List<Vector3>();
        foreach (var face in solid.Faces)
            for (int i = 1; i + 1 < face.Length; i++) triangles.AddRange([face[0], face[i], face[i + 1]]);
        return new(brush.Id, triangles.ToArray(), solid);
    }

    /// <summary>SurfaceDistance is the nearest input triangle, including internal faces of overlapping physics parts.</summary>
    public static ModelCollisionPoint Point(ModelCollisionBody body, Vector3 point, float tolerance = .01f)
    {
        if (!Finite(point) || !float.IsFinite(tolerance) || tolerance is < 0 or > 16)
            throw new InvalidDataException("Use a finite point and tolerance 0..16.");
        Vector3 nearest = default; float distance = float.PositiveInfinity;
        var triangles = body.Triangles;
        for (int i = 0; i < triangles.Length; i += 3)
        {
            var p = Closest(point, triangles[i], triangles[i + 1], triangles[i + 2]);
            float d = Vector3.DistanceSquared(point, p);
            if (d < distance) (nearest, distance) = (p, d);
        }
        distance = MathF.Sqrt(distance);
        bool? inside;
        string status;
        if (body.ConvexParts)
        {
            float depth = body.Solids.Max(s => s.DepthOf(point));
            inside = depth >= -tolerance;
            status = depth > tolerance ? "inside" : inside.Value ? "surface" : "outside";
        }
        else if (distance <= tolerance) { inside = body.Closed ? true : null; status = "surface"; }
        else if (!body.Closed) { inside = null; status = "unknown"; }
        else { inside = MeshInside(body, point); status = inside.Value ? "inside" : "outside"; }
        return new(status, inside, distance, Xyz(nearest));
    }

    public static ModelCollisionRay Ray(ModelCollisionBody body, Vector3 origin, Vector3 direction, float maxDistance = 8192)
    {
        if (!Finite(origin) || !Finite(direction) || direction.LengthSquared() < 1e-12f ||
            !float.IsFinite(maxDistance) || maxDistance is <= 0 or > 262144)
            throw new InvalidDataException("Use finite ray origin/direction, nonzero direction and maxDistance in (0,262144].");
        direction = Vector3.Normalize(direction);
        if (body.ConvexParts)
        {
            var intervals = new List<(float Enter, float Exit, Vector3 Normal, bool Inside)>();
            foreach (var solid in body.Solids)
            {
                float enter = 0, exit = float.PositiveInfinity; Vector3 normal = default;
                bool inside = solid.DepthOf(origin) >= 0, miss = false;
                foreach (var side in solid.Sides)
                {
                    float d = side.Distance(origin), denom = Vector3.Dot(side.Normal, direction);
                    if (MathF.Abs(denom) < 1e-8f) { if (d > 0) { miss = true; break; } continue; }
                    float t = -d / denom;
                    if (denom < 0) { if (t > enter) { enter = t; normal = side.Normal; } }
                    else exit = MathF.Min(exit, t);
                    if (enter > exit) { miss = true; break; }
                }
                if (!miss && exit >= 0 && enter <= maxDistance) intervals.Add((enter, exit, normal, inside));
            }
            if (intervals.Count == 0) return new(false, null, null, false, null, null);
            intervals.Sort((a, b) => a.Enter.CompareTo(b.Enter));
            var first = intervals[0]; float end = first.Exit;
            for (int i = 1; i < intervals.Count && intervals[i].Enter <= end + 1e-4f; i++) end = MathF.Max(end, intervals[i].Exit);
            return new(true, first.Enter, end <= maxDistance ? end : null, intervals.Any(x => x.Inside),
                Xyz(origin + direction * first.Enter), first.Inside ? null : Xyz(first.Normal));
        }
        float? distance = null; Vector3 hitNormal = default;
        var mesh = body.Triangles;
        for (int i = 0; i < mesh.Length; i += 3)
            if (TriangleRay(origin, direction, mesh[i], mesh[i + 1], mesh[i + 2]) is { } t && t <= maxDistance && (distance == null || t < distance))
            {
                distance = t; hitNormal = Vector3.Normalize(Vector3.Cross(mesh[i + 1] - mesh[i], mesh[i + 2] - mesh[i]));
                if (Vector3.Dot(direction, hitNormal) > 0) hitNormal = -hitNormal;
            }
        return new(distance != null, distance, null, body.Closed ? MeshInside(body, origin) : null,
            distance is { } found ? Xyz(origin + direction * found) : null, distance == null ? null : Xyz(hitNormal));
    }

    private static bool MeshInside(ModelCollisionBody body, Vector3 point)
    {
        var direction = Vector3.Normalize(new Vector3(1, .37139067f, .5291835f));
        var hits = new List<float>(); var mesh = body.Triangles;
        for (int i = 0; i < mesh.Length; i += 3)
            if (TriangleRay(point, direction, mesh[i], mesh[i + 1], mesh[i + 2]) is { } t && t > 1e-5f) hits.Add(t);
        hits.Sort(); int count = 0; float previous = float.NegativeInfinity;
        foreach (float t in hits) if (t - previous > 1e-4f) { count++; previous = t; }
        return count % 2 != 0;
    }

    private static float? TriangleRay(Vector3 o, Vector3 d, Vector3 a, Vector3 b, Vector3 c)
    {
        var e1 = b - a; var e2 = c - a; var h = Vector3.Cross(d, e2); double det = Vector3.Dot(e1, h);
        if (Math.Abs(det) < 1e-9) return null;
        var s = o - a; double u = Vector3.Dot(s, h) / det;
        if (u < -1e-7 || u > 1 + 1e-7) return null;
        var q = Vector3.Cross(s, e1); double v = Vector3.Dot(d, q) / det;
        if (v < -1e-7 || u + v > 1 + 1e-7) return null;
        double t = Vector3.Dot(e2, q) / det;
        return t >= -1e-6 ? (float)Math.Max(0, t) : null;
    }

    private static Vector3 Closest(Vector3 p, Vector3 a, Vector3 b, Vector3 c)
    {
        var ab = b - a; var ac = c - a; var ap = p - a;
        if (Vector3.Cross(ab, ac).LengthSquared() < 1e-12f)
            return new[] { Segment(p, a, b), Segment(p, b, c), Segment(p, c, a) }.MinBy(v => Vector3.DistanceSquared(p, v));
        float d1 = Vector3.Dot(ab, ap), d2 = Vector3.Dot(ac, ap);
        if (d1 <= 0 && d2 <= 0) return a;
        var bp = p - b; float d3 = Vector3.Dot(ab, bp), d4 = Vector3.Dot(ac, bp);
        if (d3 >= 0 && d4 <= d3) return b;
        float vc = d1 * d4 - d3 * d2;
        if (vc <= 0 && d1 >= 0 && d3 <= 0) return a + ab * (d1 / (d1 - d3));
        var cp = p - c; float d5 = Vector3.Dot(ab, cp), d6 = Vector3.Dot(ac, cp);
        if (d6 >= 0 && d5 <= d6) return c;
        float vb = d5 * d2 - d1 * d6;
        if (vb <= 0 && d2 >= 0 && d6 <= 0) return a + ac * (d2 / (d2 - d6));
        float va = d3 * d6 - d5 * d4;
        if (va <= 0 && d4 - d3 >= 0 && d5 - d6 >= 0) return b + (c - b) * ((d4 - d3) / (d4 - d3 + d5 - d6));
        float denominator = 1 / (va + vb + vc);
        return a + ab * (vb * denominator) + ac * (vc * denominator);
    }
    private static Vector3 Segment(Vector3 p, Vector3 a, Vector3 b) => a + (b - a) *
        (a == b ? 0 : Math.Clamp(Vector3.Dot(p - a, b - a) / (b - a).LengthSquared(), 0, 1));
    internal static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z) &&
        MathF.Max(MathF.Abs(v.X), MathF.Max(MathF.Abs(v.Y), MathF.Abs(v.Z))) <= 131072;
    public static float[] Xyz(Vector3 v) => [v.X + 0, v.Y + 0, v.Z + 0];
    private static byte[] Read(AssetResolver assets, string path) => Limited(assets.Read(path)?.Data ?? throw new InvalidDataException("Missing asset: " + path));
    private static byte[] Limited(byte[] bytes) => bytes.Length <= 64 * 1024 * 1024 ? bytes : throw new InvalidDataException("Model asset exceeds 64 MiB.");
}
