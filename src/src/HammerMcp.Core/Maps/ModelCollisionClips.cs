using System.Numerics;

namespace HammerMcp.Core.Maps;

public sealed record ModelCollisionPrism(int SourceId, string Source, int Part, int Slice, int Vertices,
    float MinZ, float MaxZ, float Volume, float[] Min, float[] Max);
public sealed record ModelCollisionClipResult(string Text, IReadOnlyList<int> BrushIds,
    IReadOnlyList<ModelCollisionPrism> Prisms, int InputTriangles, int InputParts, long TriangleVisits, float SliceHeight, float Padding, float Precision);

/// <summary>Conservative, height-banded contours. Real convex physics parts stay separate; render fallbacks may fill concavities.</summary>
public static class ModelCollisionClips
{
    public static ModelCollisionClipResult Generate(string source, IReadOnlyList<ModelCollisionBody> bodies,
        float sliceHeight = 32, float padding = 0, float precision = .01f, int maxBrushes = 512)
    {
        if (bodies.Count is < 1 or > 128 || !float.IsFinite(sliceHeight) || sliceHeight is < .125f or > 4096 ||
            !float.IsFinite(padding) || padding is < 0 or > 1024 || !float.IsFinite(precision) || precision is < .001f or > 1 ||
            maxBrushes is < 1 or > 1024 || bodies.Sum(b => (long)b.TriangleCount) > 1_000_000)
            throw new InvalidDataException("Use 1..128 bodies, sliceHeight .125..4096 HU, padding 0..1024, precision .001..1, maxBrushes 1..1024 and at most 1000000 triangles.");
        PlacementGeometry.Validate(source);
        var clouds = new List<Vector3[]>(); var prisms = new List<ModelCollisionPrism>(); long visits = 0;
        foreach (var body in bodies)
        {
            for (int part = 0; part < body.Parts.Count; part++)
            {
                var triangles = body.Parts[part]; float min = triangles.Min(p => p.Z), max = triangles.Max(p => p.Z);
                if (max - min < precision) throw new InvalidDataException("A selected object has no usable height; no clip was generated.");
                int slices = (int)Math.Ceiling((double)(max - min) / sliceHeight);
                // Absorb a sub-precision tail into the preceding slab rather than silently dropping its geometry.
                if (slices > 1 && max - (min + (slices - 1) * sliceHeight) < precision) slices--;
                if (slices > 4096) throw new InvalidDataException("Height precision would require more than 4096 slices; increase sliceHeight.");
                for (int slice = 0; slice < slices; slice++)
                {
                    float low = min + slice * sliceHeight, high = slice == slices - 1 ? max : MathF.Min(max, low + sliceHeight);
                    var polygons = new List<Vector3[]>();
                    for (int i = 0; i < triangles.Length; i += 3)
                    {
                        if (++visits > 20_000_000) throw new InvalidDataException("Autoclip triangle/slice budget exceeded; select fewer objects or increase sliceHeight.");
                        if (MathF.Max(triangles[i].Z, MathF.Max(triangles[i + 1].Z, triangles[i + 2].Z)) < low ||
                            MathF.Min(triangles[i].Z, MathF.Min(triangles[i + 1].Z, triangles[i + 2].Z)) > high) continue;
                        var poly = Clip(Clip([triangles[i], triangles[i + 1], triangles[i + 2]], low, true), high, false);
                        if (poly.Length >= 3) polygons.Add(poly);
                    }
                    var components = body.ConvexParts ? new[] { polygons.SelectMany(p => p).ToArray() } : Components(polygons, precision);
                    foreach (var points in components)
                    {
                        var projected = points.Select(p => new Vector2(p.X, p.Y)).Distinct().ToArray();
                        var hull = Hull(projected, Math.Min(precision, .005f));
                        if (hull.Count < 3 || Area(hull) < precision * precision) continue;
                        // Intersections with adjacent triangles can be microscopically off their common
                        // edge. Restore coverage after welding by measuring the true support of the input.
                        float correction = 0;
                        for (int i = 0; i < hull.Count; ++i)
                        {
                            var edge = Vector2.Normalize(hull[(i + 1) % hull.Count] - hull[i]);
                            foreach (var p in projected)
                                correction = Math.Max(correction, -Cross(edge, p - hull[i]));
                        }
                        if (correction > precision)
                            throw new InvalidDataException("Contour welding exceeded precision. Reduce precision or change sliceHeight.");
                        if (correction > 0 || padding > 0) hull = Offset(hull, padding + correction);
                        float bottom = points.Min(p => p.Z) - padding, top = points.Max(p => p.Z) + padding;
                        if (top - bottom < precision) continue;
                        // Bound the side count without dropping any of the welded outline.
                        IEnumerable<List<Vector2>> pieces = hull.Count <= 64 ? [hull] :
                            Enumerable.Range(1, hull.Count - 2).Select(i => new List<Vector2> { hull[0], hull[i], hull[i + 1] });
                        foreach (var polygon in pieces)
                        {
                            if (clouds.Count >= maxBrushes) throw new InvalidDataException("maxBrushes exceeded; no partial copy was produced. Increase the budget or sliceHeight.");
                            var cloud = polygon.SelectMany(p => new[] { new Vector3(p, bottom), new Vector3(p, top) }).ToArray();
                            if (cloud.Any(p => !ModelCollisionGeometry.Finite(p))) throw new InvalidDataException("A padded contour exceeds Source map bounds.");
                            // Padding is applied as an offset of each side plane, not a radial movement of vertices.
                            clouds.Add(cloud);
                            prisms.Add(new(body.Id, body.Source, part, slice, polygon.Count, bottom, top, Area(polygon) * (top - bottom),
                                ModelCollisionGeometry.Xyz(new(polygon.Min(p => p.X), polygon.Min(p => p.Y), bottom)),
                                ModelCollisionGeometry.Xyz(new(polygon.Max(p => p.X), polygon.Max(p => p.Y), top))));
                        }
                        if (points.Any(p => !Contains(hull, new(p.X, p.Y), precision)))
                            throw new InvalidDataException("Contour coverage validation failed; no copy was produced.");
                    }
                }
            }
        }
        if (clouds.Count == 0) throw new InvalidDataException("No nonzero XY contour and height were found.");
        var text = source; var ids = new List<int>();
        foreach (var batch in clouds.Chunk(64))
        {
            var generated = PlacementGeometry.GenerateClips(text, batch, 0);
            text = generated.Text; ids.AddRange(generated.BrushIds);
        }
        PlacementGeometry.Validate(text);
        return new(text, ids, prisms, bodies.Sum(b => b.TriangleCount), bodies.Sum(b => b.Parts.Count), visits, sliceHeight, padding, precision);
    }

    private static Vector3[] Clip(Vector3[] polygon, float z, bool above)
    {
        if (polygon.Length == 0) return [];
        var result = new List<Vector3>(); var p = polygon[^1]; float pd = above ? p.Z - z : z - p.Z;
        foreach (var q in polygon)
        {
            float qd = above ? q.Z - z : z - q.Z;
            if (pd < 0 != qd < 0)
            {
                double t = pd / ((double)pd - qd);
                result.Add(new((float)(p.X + (q.X - (double)p.X) * t), (float)(p.Y + (q.Y - (double)p.Y) * t), z));
            }
            if (qd >= 0) result.Add(q);
            (p, pd) = (q, qd);
        }
        return result.Distinct().ToArray();
    }

    // Components are found after slicing: an arch's two legs remain separate below its lintel.
    private static Vector3[][] Components(List<Vector3[]> polygons, float precision)
    {
        var parents = Enumerable.Range(0, polygons.Count).ToArray();
        var vertices = new Dictionary<(long, long, long), int>();
        int Root(int n) { while (parents[n] != n) { parents[n] = parents[parents[n]]; n = parents[n]; } return n; }
        for (int i = 0; i < polygons.Count; i++)
            foreach (var point in polygons[i])
            {
                var key = ((long)Math.Round(point.X / (double)precision), (long)Math.Round(point.Y / (double)precision), (long)Math.Round(point.Z / (double)precision));
                if (vertices.TryGetValue(key, out int other)) parents[Root(i)] = Root(other); else vertices[key] = i;
            }
        return Enumerable.Range(0, polygons.Count).GroupBy(Root).Select(g => g.SelectMany(i => polygons[i]).ToArray()).ToArray();
    }

    private static List<Vector2> Hull(Vector2[] points, float tolerance)
    {
        Array.Sort(points, (a, b) => a.X != b.X ? a.X.CompareTo(b.X) : a.Y.CompareTo(b.Y));
        var hull = new List<Vector2>();
        foreach (var p in points) { while (hull.Count >= 2 && Cross(hull[^1] - hull[^2], p - hull[^1]) <= tolerance * Vector2.Distance(p, hull[^2])) hull.RemoveAt(hull.Count - 1); hull.Add(p); }
        int lower = hull.Count;
        for (int i = points.Length - 2; i >= 0; i--) { while (hull.Count > lower && Cross(hull[^1] - hull[^2], points[i] - hull[^1]) <= tolerance * Vector2.Distance(points[i], hull[^2])) hull.RemoveAt(hull.Count - 1); hull.Add(points[i]); }
        if (hull.Count > 1) hull.RemoveAt(hull.Count - 1);
        return hull;
    }

    private static List<Vector2> Offset(List<Vector2> hull, float padding)
    {
        var result = new List<Vector2>(hull.Count);
        for (int i = 0; i < hull.Count; i++)
        {
            var a = hull[(i + hull.Count - 1) % hull.Count]; var b = hull[i]; var c = hull[(i + 1) % hull.Count];
            var e = Vector2.Normalize(b - a); var f = Vector2.Normalize(c - b);
            var p = b + new Vector2(e.Y, -e.X) * padding; var q = b + new Vector2(f.Y, -f.X) * padding;
            double denominator = Cross(e, f);
            if (Math.Abs(denominator) < 1e-10) throw new InvalidDataException("Degenerate contour offset.");
            result.Add(p + e * (float)(Cross(q - p, f) / denominator));
        }
        return result;
    }

    private static bool Contains(List<Vector2> hull, Vector2 p, float tolerance)
    {
        for (int i = 0; i < hull.Count; i++)
        {
            var edge = hull[(i + 1) % hull.Count] - hull[i];
            if (Cross(edge, p - hull[i]) < -tolerance * edge.Length()) return false;
        }
        return true;
    }
    private static float Area(List<Vector2> hull)
    {
        double twice = 0;
        for (int i = 0; i < hull.Count; i++) twice += (double)hull[i].X * hull[(i + 1) % hull.Count].Y - (double)hull[i].Y * hull[(i + 1) % hull.Count].X;
        return (float)(Math.Abs(twice) / 2);
    }
    private static float Cross(Vector2 a, Vector2 b) => a.X * b.Y - a.Y * b.X;
}
