using System.Numerics;
using static HammerMcp.Core.Maps.SpatialGeometry;

namespace HammerMcp.Core.Maps;

public enum SpatialKind { Brush, Entity }
public sealed record SpatialObject(SpatialKind Kind, int Id, int? EntityId, string ClassName,
    Vector3 Min, Vector3 Max, Vector3? Origin, string Geometry);
public sealed record SpatialMatch(SpatialObject Object, float Distance);
public sealed record SpatialQueryResult(IReadOnlyList<SpatialMatch> Matches, int CandidateTests);
public sealed record SpatialHit(SpatialObject Object, MapPicking.Hit? Surface, Vector3 Position, Vector3 Normal, float Distance);
public sealed record SpatialRayResult(IReadOnlyList<SpatialHit> Hits, int CandidateTests);

/// <summary>Immutable scene snapshot with separate object and triangle BVHs. Exact means geometry, not game collision.</summary>
public sealed class SpatialIndex
{
    private sealed record Primitive(Triangle Triangle, MapPicking.Solid Solid, MapPicking.Face Face, int TriangleIndex, int Order, Vector3 Normal);
    private sealed class Body(MapPicking.Solid solid, Triangle[] triangles)
    {
        public MapPicking.Solid Solid { get; } = solid;
        public Triangle[] Triangles { get; } = triangles;
        private readonly Lazy<ConvexSolid?> _hull = new(() => solid.Faces.Any(f => f.Displacement)
            ? null : ConvexSolid.FromTriangles(triangles.SelectMany(t => new[] { t.A, t.B, t.C }).ToArray()));
        public bool Contains(Vector3 p) => _hull.Value?.DepthOf(p) >= -Epsilon;
    }
    private sealed record Item(SpatialObject Object, Body[] Bodies);
    private readonly Item[] _items;
    private readonly Primitive[] _triangles;
    private readonly Bvh _objectTree, _originTree;
    private readonly Lazy<Bvh> _triangleTree;
    private readonly (int Id, Vector3 Position)[] _origins;
    private readonly Dictionary<(SpatialKind Kind, int Id), Item> _byId;
    public IReadOnlyList<SpatialObject> Objects { get; }
    public int TriangleCount => _triangles.Length;
    public int SkippedSolids { get; }
    public int UnlocatedEntities { get; }

    /// <summary>Build the triangle BVH before serving the first ray query.</summary>
    public void PrepareRayIndex() => _ = _triangleTree.Value;

    private SpatialIndex(IReadOnlyList<MapPicking.Solid> solids, IReadOnlyList<VmfEntity> entities, bool includeHidden, int skipped)
    {
        var items = new List<Item>(); var primitives = new List<Primitive>(); var bodies = new Dictionary<int, List<Body>>();
        var duplicated = solids.GroupBy(s => s.Brush.Id).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        foreach (var solid in solids)
        {
            if (duplicated.Contains(solid.Brush.Id)) { skipped++; continue; }
            var triangles = new List<Triangle>();
            foreach (var face in solid.Faces)
            {
                if (face.Displacement)
                    for (int i = 0; i + 2 < face.Vertices.Length; i += 3) Add(face, face.Vertices[i], face.Vertices[i + 1], face.Vertices[i + 2], i / 3);
                else for (int i = 1; i + 1 < face.Vertices.Length; i++) Add(face, face.Vertices[0], face.Vertices[i], face.Vertices[i + 1], i - 1);
            }
            if (triangles.Count == 0) { skipped++; continue; }
            var body = new Body(solid, triangles.ToArray());
            // Recompute sheet bounds from the visible triangles, never the saved support volume.
            var min = triangles.Select(t => t.Min).Aggregate(Vector3.Min); var max = triangles.Select(t => t.Max).Aggregate(Vector3.Max);
            items.Add(new(new(SpatialKind.Brush, solid.Brush.Id, solid.Brush.EntityId, solid.Brush.ClassName, min, max, null,
                solid.Faces.Any(f => f.Displacement) ? "triangle-sheet" : "convex-brush"), [body]));
            if (solid.Brush.EntityId is int owner)
            {
                if (!bodies.TryGetValue(owner, out var list)) bodies[owner] = list = [];
                list.Add(body);
            }
            void Add(MapPicking.Face face, Vector3 a, Vector3 b, Vector3 c, int index)
            {
                var normal = face.Displacement ? Vector3.Cross(b - a, c - a) : Vector3.Cross(c - a, b - a);
                if (!Finite(a) || !Finite(b) || !Finite(c)) throw new InvalidDataException("Spatial geometry has non-finite vertices.");
                if (!Finite(normal) || normal.LengthSquared() <= 1e-10f) return;
                var triangle = new Triangle(a, b, c); triangles.Add(triangle);
                primitives.Add(new(triangle, solid, face, index, primitives.Count, Vector3.Normalize(normal)));
            }
        }
        int unlocated = 0;
        var duplicateEntities = entities.GroupBy(e => e.Id).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        foreach (var entity in entities)
        {
            if (!includeHidden && entity.Hidden) continue;
            if (duplicateEntities.Contains(entity.Id)) { unlocated++; continue; }
            if (bodies.TryGetValue(entity.Id, out var ownerBodies))
            {
                var min = ownerBodies.SelectMany(b => b.Triangles).Select(t => t.Min).Aggregate(Vector3.Min);
                var max = ownerBodies.SelectMany(b => b.Triangles).Select(t => t.Max).Aggregate(Vector3.Max);
                items.Add(new(new(SpatialKind.Entity, entity.Id, entity.Id, entity.ClassName, min, max, entity.Origin, "brush-union"), ownerBodies.ToArray()));
            }
            else if (entity.Origin is { } origin && Finite(origin))
                items.Add(new(new(SpatialKind.Entity, entity.Id, entity.Id, entity.ClassName, origin, origin, origin, "origin-point"), []));
            else unlocated++;
        }
        (_items, _triangles, SkippedSolids, UnlocatedEntities) = (items.ToArray(), primitives.ToArray(), skipped, unlocated);
        Objects = Array.AsReadOnly(_items.Select(i => i.Object).ToArray());
        _byId = _items.ToDictionary(i => (i.Object.Kind, i.Object.Id));
        _objectTree = new(_items.Select(i => (i.Object.Min, i.Object.Max)).ToArray());
        _origins = entities.Where(e => (includeHidden || !e.Hidden) && !duplicateEntities.Contains(e.Id) && e.Origin is { } p && Finite(p))
            .Select(e => (e.Id, e.Origin!.Value)).ToArray();
        _originTree = new(_origins.Select(o => (o.Position, o.Position)).ToArray());
        // Area-only queries do not need a triangle BVH or plane intersections.
        _triangleTree = new(() => new Bvh(_triangles.Select(t =>
        {
            // The narrow phase accepts barycentric coordinates just outside an edge.
            // Bound that same tolerance in world units so acceleration cannot reject its hits.
            var triangle = t.Triangle;
            var padding = (Vector3.Abs(triangle.B - triangle.A) + Vector3.Abs(triangle.C - triangle.A)) * 2e-5f + new Vector3(Epsilon);
            return (triangle.Min - padding, triangle.Max + padding);
        }).ToArray()));
    }

    public static SpatialIndex FromPicker(MapPicking picker, IReadOnlyList<VmfEntity>? entities = null, bool includeHidden = false) =>
        new(picker.Solids, entities ?? [], includeHidden, picker.SkippedSolids);
    public static SpatialIndex FromSolids(IReadOnlyList<MapPicking.Solid> solids, IReadOnlyList<VmfEntity>? entities = null, bool includeHidden = false) =>
        new(solids, entities ?? [], includeHidden, 0);

    public SpatialQueryResult QueryBox(Vector3 min, Vector3 max, bool exact = false)
    {
        ValidateBox(min, max); var candidates = _objectTree.Box(min, max, out int tests);
        return new(candidates.Select(i => _items[i]).Where(i => !exact || IntersectsBox(i, min, max))
            .Select(i => new SpatialMatch(i.Object, 0)).OrderBy(m => m.Object.Kind).ThenBy(m => m.Object.Id).ToArray(), tests);
    }

    public SpatialQueryResult QueryRadius(Vector3 center, float radius, bool exact = false)
    {
        if (!Finite(center)) throw new ArgumentException("Center must be finite."); ValidateRadius(radius);
        var candidates = _objectTree.Box(center - new Vector3(radius), center + new Vector3(radius), out int tests);
        return new(candidates.Select(i => _items[i]).Where(i => BoxDistanceSquared(center, i.Object.Min, i.Object.Max) <= radius * radius)
            .Select(i => new SpatialMatch(i.Object, exact ? Distance(i, center) : MathF.Sqrt(BoxDistanceSquared(center, i.Object.Min, i.Object.Max))))
            .Where(m => m.Distance <= radius + Epsilon).OrderBy(m => m.Distance).ThenBy(m => m.Object.Kind).ThenBy(m => m.Object.Id).ToArray(), tests);
    }

    /// <summary>scene_live historically searches entity origins, even when their owned brushes lie elsewhere.</summary>
    public IReadOnlyList<int> EntityOrigins(Vector3 center, float radius)
    {
        if (!Finite(center)) throw new ArgumentException("Center must be finite."); ValidateRadius(radius);
        var extent = new Vector3(radius);
        return _originTree.Box(center - extent, center + extent, out _).Where(i => Vector3.DistanceSquared(center, _origins[i].Position) <= radius * radius)
            .Select(i => _origins[i].Id).Order().ToArray();
    }

    public SpatialQueryResult Intersections(SpatialKind kind, int id, bool exact = false) => Neighbors(kind, id, 0, exact);
    public SpatialQueryResult Neighbors(SpatialKind kind, int id, float radius = 512, bool exact = false)
    {
        ValidateRadius(radius);
        if (!_byId.TryGetValue((kind, id), out var reference)) throw new InvalidOperationException("Reference object is absent from this snapshot.");
        var extent = new Vector3(radius); var o = reference.Object;
        var candidates = _objectTree.Box(o.Min - extent, o.Max + extent, out int tests);
        return new(candidates.Select(i => _items[i]).Where(i => !ReferenceEquals(i, reference))
            .Select(i => new SpatialMatch(i.Object, exact ? Distance(reference, i) : BoxDistance(o.Min, o.Max, i.Object.Min, i.Object.Max)))
            .Where(m => m.Distance <= radius + Epsilon).OrderBy(m => m.Distance).ThenBy(m => m.Object.Kind).ThenBy(m => m.Object.Id).ToArray(), tests);
    }

    /// <summary>Double-sided surface hits, one per side, nearest first. Point entities are opt-in mathematical points.</summary>
    public SpatialRayResult Raycast(Vector3 origin, Vector3 direction, float maxDistance = 32768, int layers = 8, bool includeEntities = false)
    {
        if (!Finite(origin) || !Finite(direction) || !float.IsFinite(direction.LengthSquared()) || direction.LengthSquared() < 1e-10f)
            throw new ArgumentException("Ray requires a finite origin and nonzero finite direction.");
        if (!float.IsFinite(maxDistance) || maxDistance <= 0 || maxDistance > 262144) throw new ArgumentOutOfRangeException(nameof(maxDistance));
        if (layers is < 1 or > 32) throw new ArgumentOutOfRangeException(nameof(layers));
        direction = Vector3.Normalize(direction);
        var candidates = _triangleTree.Value.Ray(origin, direction, maxDistance, out int tests);
        var hits = new List<(SpatialHit Hit, int Order)>();
        foreach (int i in candidates)
        {
            var t = _triangles[i];
            if (!RayTriangle(origin, direction, t.Triangle, out float distance, out var barycentric) || distance < .001f || distance > maxDistance) continue;
            var brush = t.Solid.Brush; var position = origin + direction * distance;
            var surface = new MapPicking.Hit(brush.Id, t.Face.SideId, brush.EntityId, brush.ClassName, t.Face.Material, t.Face.Displacement,
                position, t.Normal, distance, t.TriangleIndex, t.Face.Displacement ? [t.Triangle.A, t.Triangle.B, t.Triangle.C] : null, barycentric);
            hits.Add((new(_byId[(SpatialKind.Brush, brush.Id)].Object, surface, position, t.Normal, distance), t.Order));
        }
        if (includeEntities)
            foreach (int i in _objectTree.Ray(origin, direction, maxDistance, out int pointTests))
            {
                var item = _items[i]; if (item.Object.Kind != SpatialKind.Entity || item.Bodies.Length != 0) continue;
                float d = Vector3.Dot(item.Object.Min - origin, direction);
                if (d >= .001f && d <= maxDistance && Vector3.DistanceSquared(origin + direction * d, item.Object.Min) <= Epsilon * Epsilon)
                    hits.Add((new(item.Object, null, item.Object.Min, Vector3.Zero, d), int.MaxValue - i));
            }
        return new(hits.OrderBy(h => h.Hit.Distance).ThenByDescending(h => h.Order)
            .DistinctBy(h => h.Hit.Surface is { } s ? (SpatialKind.Brush, s.SideId) : (SpatialKind.Entity, h.Hit.Object.Id))
            .Take(layers).Select(h => h.Hit).ToArray(), tests);
    }

    private static bool IntersectsBox(Item item, Vector3 min, Vector3 max)
    {
        if (item.Bodies.Length == 0) return Overlaps(item.Object.Min, item.Object.Max, min, max);
        foreach (var body in item.Bodies)
        {
            if (body.Contains(min) || body.Contains(max)) return true;
            foreach (var t in body.Triangles)
                if (Overlaps(t.Min, t.Max, min, max) && TriangleBox(t, min, max)) return true;
        }
        return false;
    }
    private static float Distance(Item item, Vector3 point)
    {
        if (item.Bodies.Length == 0) return Vector3.Distance(item.Object.Min, point);
        float distance = float.PositiveInfinity;
        foreach (var body in item.Bodies)
        {
            if (body.Contains(point)) return 0;
            foreach (var triangle in body.Triangles)
                if (BoxDistanceSquared(point, triangle.Min, triangle.Max) <= distance)
                    distance = MathF.Min(distance, PointTriangleSquared(point, triangle));
        }
        return MathF.Sqrt(distance);
    }
    private static float Distance(Item a, Item b)
    {
        if (a.Bodies.Length == 0) return Distance(b, a.Object.Min);
        if (b.Bodies.Length == 0) return Distance(a, b.Object.Min);
        float distance = float.PositiveInfinity;
        long pairs = 0;
        foreach (var ab in a.Bodies) foreach (var bb in b.Bodies)
        {
            if (ab.Contains(bb.Triangles[0].A) || bb.Contains(ab.Triangles[0].A)) return 0;
            foreach (var at in ab.Triangles) foreach (var bt in bb.Triangles)
            {
                if (++pairs > 10_000_000) throw new InvalidOperationException("Exact neighbor geometry exceeds the pair budget; narrow the query or use bounds.");
                var lower = BoxDistance(at.Min, at.Max, bt.Min, bt.Max);
                if (lower * lower > distance) continue;
                distance = MathF.Min(distance, TriangleDistanceSquared(at, bt));
                if (distance <= Epsilon * Epsilon) return 0;
            }
        }
        return MathF.Sqrt(distance);
    }
    private static void ValidateBox(Vector3 min, Vector3 max)
    {
        if (!Finite(min) || !Finite(max) || min.X > max.X || min.Y > max.Y || min.Z > max.Z) throw new ArgumentException("Use finite AABB min <= max on each axis.");
    }
    private static void ValidateRadius(float radius)
    {
        if (!float.IsFinite(radius) || radius < 0 || radius > 262144) throw new ArgumentOutOfRangeException(nameof(radius), "Radius must be 0..262144.");
    }

    // Partition across the widest axis in linear time. Fall back to an equal
    // split for extreme clustering to bound recursion even for coincident faces.
    private sealed class Bvh
    {
        private readonly record struct Node(Vector3 Min, Vector3 Max, int Start, int Count, int Left, int Right);
        private readonly (Vector3 Min, Vector3 Max)[] _bounds;
        private readonly int[] _order;
        private readonly List<Node> _nodes = [];
        public Bvh((Vector3 Min, Vector3 Max)[] bounds)
        {
            _bounds = bounds; _order = Enumerable.Range(0, bounds.Length).ToArray(); if (bounds.Length > 0) Build(0, bounds.Length);
        }
        private int Build(int start, int count)
        {
            var min = new Vector3(float.PositiveInfinity); var max = new Vector3(float.NegativeInfinity);
            for (int i = start; i < start + count; i++) { min = Vector3.Min(min, _bounds[_order[i]].Min); max = Vector3.Max(max, _bounds[_order[i]].Max); }
            int index = _nodes.Count; _nodes.Add(new(min, max, start, count, -1, -1));
            if (count <= 8) return index;
            var extent = max - min; int axis = extent.Y > extent.X ? 1 : 0; if (extent.Z > extent[axis]) axis = 2;
            float midpoint = min[axis] + max[axis];
            int boundary = start, end = start + count;
            for (int i = start; i < end; i++)
            {
                ref readonly var b = ref _bounds[_order[i]];
                if (b.Min[axis] + b.Max[axis] >= midpoint) continue;
                (_order[boundary], _order[i]) = (_order[i], _order[boundary]);
                boundary++;
            }
            int leftCount = boundary - start;
            if (leftCount < (count + 7) / 8 || count - leftCount < (count + 7) / 8)
                leftCount = count / 2;
            int left = Build(start, leftCount), right = Build(start + leftCount, count - leftCount);
            _nodes[index] = new(min, max, start, 0, left, right); return index;
        }
        public List<int> Box(Vector3 min, Vector3 max, out int tests) => Search((a, b) => Overlaps(a, b, min, max), out tests);
        public List<int> Ray(Vector3 origin, Vector3 direction, float distance, out int tests) => Search((a, b) => RayBox(origin, direction, a, b, distance), out tests);
        private List<int> Search(Func<Vector3, Vector3, bool> intersects, out int tests)
        {
            int tested = 0; var result = new List<int>(); if (_nodes.Count > 0) Visit(0); tests = tested; return result;
            void Visit(int index)
            {
                var n = _nodes[index]; if (!intersects(n.Min, n.Max)) return;
                if (n.Count == 0) { Visit(n.Left); Visit(n.Right); return; }
                for (int i = n.Start; i < n.Start + n.Count; i++)
                { int id = _order[i]; tested++; if (intersects(_bounds[id].Min, _bounds[id].Max)) result.Add(id); }
            }
        }
    }
}
