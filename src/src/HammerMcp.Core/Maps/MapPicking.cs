using System.Numerics;

namespace HammerMcp.Core.Maps;

/// <summary>Ray picking against the saved VMF's actual brush faces and displacement sheets, without changing Hammer.</summary>
public sealed class MapPicking
{
    public sealed record Hit(int SolidId, int SideId, int? EntityId, string ClassName, string Material,
        bool Displacement, Vector3 Position, Vector3 Normal, float Distance, int TriangleIndex,
        Vector3[]? Triangle, Vector3 Barycentric);

    public sealed record Solid(VmfBrush Brush, Vector3 Min, Vector3 Max, IReadOnlyList<Face> Faces);
    public sealed record Face(int SideId, string Material, bool Displacement, Vector3[] Vertices);
    private sealed record Triangle(Solid Solid, Face Face, Vector3 A, Vector3 B, Vector3 C, Vector3 Normal, int Index);
    private readonly List<Triangle> _triangles = [];
    public IReadOnlyList<Solid> Solids { get; }
    public int SkippedSolids { get; }

    private MapPicking(List<Solid> solids, List<Triangle> triangles, int skipped) =>
        (Solids, _triangles, SkippedSolids) = (solids, triangles, skipped);

    public static MapPicking Create(VmfBrushSnapshot snapshot, bool includeHidden = false)
    {
        var solids = new List<Solid>();
        var triangles = new List<Triangle>();
        var skipped = 0;
        var duplicateSolids = snapshot.Brushes.GroupBy(b => b.Id).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        var duplicateSides = snapshot.Brushes.SelectMany(b => b.Faces).GroupBy(f => f.Id)
            .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        foreach (var brush in snapshot.Brushes)
        {
            if (brush.Hidden && !includeHidden)
                continue;
            if (duplicateSolids.Contains(brush.Id) || brush.Faces.Any(f => duplicateSides.Contains(f.Id)) ||
                ConvexSolid.FromBrush(brush) is not { } body)
            {
                skipped++;
                continue;
            }
            var faces = new List<Face>();
            var min = body.Min;
            var max = body.Max;
            if (brush.Faces.Any(f => f.HasDisplacement))
            {
                if (DisplacementSheet.FromBrush(brush) is not { } sheets)
                {
                    skipped++;
                    continue;
                }
                foreach (var sheet in sheets)
                {
                    var source = brush.Faces.Single(f => f.Id == sheet.SideId);
                    faces.Add(new(sheet.SideId, source.Material, true, sheet.Mesh));
                    min = Vector3.Min(min, sheet.Min);
                    max = Vector3.Max(max, sheet.Max);
                }
                // A displacement is an open sheet: its support brush's other faces are not rendered terrain.
            }
            else
                for (var i = 0; i < body.Faces.Length; i++)
                    if (body.Faces[i].Length >= 3)
                        faces.Add(new(brush.Faces[i].Id, brush.Faces[i].Material, false, body.Faces[i]));
            AddSolid(solids, triangles, brush, faces, min, max);
        }
        return new(solids, triangles, skipped);
    }

    /// <summary>Pick current editor polygons and displacement sheets without rebuilding a saved support hull.</summary>
    public static MapPicking FromLive(LiveScene scene, NativeTerrain terrain, bool includeHidden = false)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(terrain);
        var sides = scene.Brushes.Values.SelectMany(b => b.Faces.Select(f => (Brush: b.Id, Face: f)))
            .ToDictionary(f => f.Face.Id);
        // A mixed scene must describe the same document. Never attach a grid to a
        // recycled side ID or silently omit a missing displacement.
        foreach (var grid in terrain.Faces.Values)
            if (!sides.TryGetValue(grid.SideId, out var owner) || owner.Brush != grid.BrushId || !owner.Face.HasDisplacement)
                throw new InvalidDataException("Live scene and terrain ownership differ. Refresh both frames.");
        foreach (var (brush, face) in sides.Values)
            if (face.HasDisplacement && (!terrain.Faces.TryGetValue(face.Id, out var grid) || grid.BrushId != brush))
                throw new InvalidDataException("Live scene is missing a matching terrain grid. Refresh both frames.");

        var solids = new List<Solid>();
        var triangles = new List<Triangle>();
        foreach (var brush in scene.Brushes.Values)
        {
            if (!includeHidden && (brush.Hidden || brush.EntityId is int owner && scene.Entities[owner].Hidden)) continue;
            var faces = new List<Face>();
            if (brush.Faces.Any(f => f.HasDisplacement))
            {
                foreach (var source in brush.Faces.Where(f => f.HasDisplacement))
                {
                    if (!includeHidden && !terrain.Visible(source.Id)) continue;
                    var grid = terrain.Faces[source.Id];
                    var mesh = SceneGeometry.GridVertices(grid);
                    faces.Add(new(source.Id, grid.Material, true, mesh));
                }
            }
            else
                foreach (var source in brush.Faces)
                {
                    if (!scene.Polygons.TryGetValue(source.Id, out var polygon) || polygon.Length < 3 || polygon.Any(p => !Finite(p)))
                        throw new InvalidDataException("Missing or invalid live face polygon.");
                    faces.Add(new(source.Id, source.Material, false, polygon));
                }
            if (faces.Count == 0) continue;
            var lower = new Vector3(float.PositiveInfinity);
            var upper = new Vector3(float.NegativeInfinity);
            foreach (var face in faces)
                foreach (var p in face.Vertices)
                {
                    lower = Vector3.Min(lower, p);
                    upper = Vector3.Max(upper, p);
                }
            AddSolid(solids, triangles, brush, faces, lower, upper);
        }
        return new(solids, triangles, 0);
    }

    private static void AddSolid(List<Solid> solids, List<Triangle> triangles, VmfBrush brush,
        List<Face> faces, Vector3 min, Vector3 max)
    {
        var solid = new Solid(brush, min, max, faces);
        solids.Add(solid);
        foreach (var face in faces)
        {
            if (face.Displacement)
                for (var i = 0; i + 2 < face.Vertices.Length; i += 3)
                    Add(face.Vertices[i], face.Vertices[i + 1], face.Vertices[i + 2], i / 3);
            else
                for (var i = 1; i + 1 < face.Vertices.Length; i++)
                    Add(face.Vertices[0], face.Vertices[i], face.Vertices[i + 1], i - 1);

            void Add(Vector3 a, Vector3 b, Vector3 c, int index)
            {
                // ConvexSolid polygons are clockwise; displacement tessellation reverses that winding.
                var normal = face.Displacement ? Vector3.Cross(b - a, c - a) : Vector3.Cross(c - a, b - a);
                if (Finite(normal) && normal.LengthSquared() > 1e-10f)
                    triangles.Add(new(solid, face, a, b, c, Vector3.Normalize(normal), index));
            }
        }
    }

    /// <summary>Nearest double-sided surface hit; directions need not be normalized. Distances are Hammer units.</summary>
    public Hit? Pick(Vector3 origin, Vector3 direction, float maxDistance = 32768, int? excludeSideId = null) =>
        Cast(origin, direction, maxDistance, excludeSideId, null, 1);

    /// <summary>One nearest intersection per side, ordered front to back. Preserve the single-ray tie break.</summary>
    public IReadOnlyList<Hit> PickLayers(Vector3 origin, Vector3 direction, float maxDistance = 32768, int layers = 8)
    {
        if (layers is < 1 or > 32) throw new ArgumentOutOfRangeException(nameof(layers));
        var hits = new List<Hit>(layers);
        Cast(origin, direction, maxDistance, null, hits, layers);
        return hits;
    }

    private Hit? Cast(Vector3 origin, Vector3 direction, float maxDistance, int? excludeSideId, List<Hit>? hits, int layers)
    {
        if (!Finite(origin) || !Finite(direction) || !float.IsFinite(direction.LengthSquared()) || direction.LengthSquared() < 1e-10f)
            throw new ArgumentException("The ray requires a finite origin and nonzero finite direction.");
        if (!float.IsFinite(maxDistance) || maxDistance <= 0 || maxDistance > 262144)
            throw new ArgumentOutOfRangeException(nameof(maxDistance), "maxDistance must be greater than zero and at most 262144.");
        direction = Vector3.Normalize(direction);
        Hit? nearest = null;
        foreach (var t in _triangles)
        {
            if (t.Face.SideId == excludeSideId) continue;
            var edge1 = t.B - t.A;
            var edge2 = t.C - t.A;
            var p = Vector3.Cross(direction, edge2);
            var determinant = Vector3.Dot(edge1, p);
            if (MathF.Abs(determinant) < 1e-7f)
                continue;
            var inverse = 1 / determinant;
            var from = origin - t.A;
            var u = Vector3.Dot(from, p) * inverse;
            if (u < -1e-5f || u > 1.00001f)
                continue;
            var q = Vector3.Cross(from, edge1);
            var v = Vector3.Dot(direction, q) * inverse;
            if (v < -1e-5f || u + v > 1.00001f)
                continue;
            var distance = Vector3.Dot(edge2, q) * inverse;
            var cutoff = hits == null ? nearest?.Distance ?? maxDistance :
                hits.Count == layers ? hits[^1].Distance : maxDistance;
            if (distance < .001f || distance > cutoff)
                continue;
            var hit = new Hit(t.Solid.Brush.Id, t.Face.SideId, t.Solid.Brush.EntityId, t.Solid.Brush.ClassName,
                t.Face.Material, t.Face.Displacement, origin + direction * distance, t.Normal, distance, t.Index,
                t.Face.Displacement ? [t.A, t.B, t.C] : null, new(1 - u - v, u, v));
            if (hits == null) { nearest = hit; continue; }
            int existing = hits.FindIndex(h => h.SideId == hit.SideId);
            if (existing >= 0)
            {
                if (hits[existing].Distance < distance) continue;
                hits.RemoveAt(existing);
            }
            if (hits.Count == layers) hits.RemoveAt(layers - 1);
            int i = 0;
            while (i < hits.Count && hits[i].Distance < distance) ++i;
            hits.Insert(i, hit);
        }
        return hits is { Count: > 0 } ? hits[0] : nearest;
    }

    /// <summary>Source camera axes: +Z up, right = forward cross +Z. FOV is horizontal, x/y are 0..1 with y down.</summary>
    public static Vector3 ScreenDirection(Vector3 forward, float x, float y, float horizontalFov, float aspectRatio)
    {
        if (!Finite(forward) || !float.IsFinite(forward.LengthSquared()) || forward.LengthSquared() < 1e-10f)
            throw new ArgumentException("Camera forward must be a nonzero finite vector.");
        if (!float.IsFinite(x) || !float.IsFinite(y) || x is < 0 or > 1 || y is < 0 or > 1)
            throw new ArgumentOutOfRangeException(nameof(x), "Screen x and y must be within 0..1.");
        if (!float.IsFinite(horizontalFov) || horizontalFov is <= 1 or >= 179 || !float.IsFinite(aspectRatio) || aspectRatio <= 0)
            throw new ArgumentOutOfRangeException(nameof(horizontalFov), "Horizontal FOV must be 1..179 degrees and aspect ratio positive.");
        forward = Vector3.Normalize(forward);
        if (x == .5f && y == .5f)
            return forward;
        var right = Vector3.Cross(forward, Vector3.UnitZ);
        if (right.LengthSquared() < 1e-6f)
            throw new ArgumentException("Off-center projection cannot infer camera roll while looking straight up or down. Use the center ray.");
        right = Vector3.Normalize(right);
        var up = Vector3.Normalize(Vector3.Cross(right, forward));
        var halfWidth = MathF.Tan(horizontalFov * MathF.PI / 360);
        return Vector3.Normalize(forward + right * ((2 * x - 1) * halfWidth) + up * ((1 - 2 * y) * halfWidth / aspectRatio));
    }

    /// <summary>All bounds matches, never an arbitrary first match. Includes the saved displacement's full extents.</summary>
    public IReadOnlyList<Solid> MatchBounds(Vector3 min, Vector3 max, float tolerance = .1f) =>
        Solids.Where(s => Vector3.Distance(s.Min, min) <= tolerance && Vector3.Distance(s.Max, max) <= tolerance).ToArray();

    private static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}
