namespace HammerMcp.Core.Maps;

public readonly record struct BrushGeometryPoint(double X, double Y, double Z);
public sealed record BrushGeometryVertex(int Index, BrushGeometryPoint Position);
public sealed record BrushGeometryEdge(int Index, int A, int B, IReadOnlyList<int> SideIds);
public sealed record BrushGeometryFace(int SideId, string Material, IReadOnlyList<int> Vertices,
    IReadOnlyList<BrushGeometryPoint> Polygon, BrushGeometryPoint Normal, double Distance);
public sealed record BrushGeometryMesh(int BrushId, int? EntityId, IReadOnlyList<BrushGeometryVertex> Vertices,
    IReadOnlyList<BrushGeometryEdge> Edges, IReadOnlyList<BrushGeometryFace> Faces, double Volume);
public sealed record BrushVertexMove(int BrushId, int VertexIndex, BrushGeometryPoint Position);
public sealed record BrushEdgeMove(int BrushId, int EdgeIndex, BrushGeometryPoint Delta);
public sealed record BrushVertexSelection(int BrushId, int[]? VertexIndices = null);
public sealed record BrushGeometryReport(string Operation, IReadOnlyList<int> BrushIds, int ChangedVertices,
    IReadOnlyList<int> RemovedBrushIds);
public sealed record BrushGeometryEdit(string Text, BrushGeometryReport Report);

/// <summary>Atomic, in-memory editing of ordinary Source 1 VMF solids. Never writes files or modifies input text.</summary>
public static partial class BrushGeometry
{
    /// <summary>Stable zero-based indices for this exact input, actual bounded face polygons, outward planes and volume in HU³.</summary>
    public static BrushGeometryMesh Inspect(string vmf, int brushId) => Public(new Document(vmf).Read(brushId));

    /// <summary>Absolute vertex targets and edge translations are resolved against the same original document. Conflicting shared targets fail.</summary>
    public static BrushGeometryEdit Deform(string vmf, IReadOnlyList<BrushVertexMove> moves,
        IReadOnlyList<BrushEdgeMove>? edges = null)
    {
        ArgumentNullException.ThrowIfNull(moves);
        if (moves.Count + (edges?.Count ?? 0) > 100000) throw new ArgumentException("Supply at most 100000 vertex and edge operations.");
        var document = new Document(vmf);
        var brushes = new Dictionary<int, Brush>();
        var targets = new Dictionary<(int Brush, int Vertex), P>();
        Brush Get(int id)
        {
            if (!brushes.TryGetValue(id, out var brush)) brushes[id] = brush = document.Read(id);
            return brush;
        }
        void Set(int id, int index, P point)
        {
            var brush = Get(id);
            if (index < 0 || index >= brush.Body.Vertices.Length) throw new ArgumentException($"Vertex {index} is outside brush {id}.");
            var key = (id, index);
            if (targets.TryGetValue(key, out var existing) && !Near(existing, point)) throw new ArgumentException($"Conflicting targets for brush {id}, vertex {index}.");
            targets[key] = point;
        }
        foreach (var move in moves)
        {
            ArgumentNullException.ThrowIfNull(move);
            Set(move.BrushId, move.VertexIndex, Private(move.Position));
        }
        foreach (var edge in edges ?? [])
        {
            ArgumentNullException.ThrowIfNull(edge);
            var brush = Get(edge.BrushId);
            var mesh = Public(brush);
            if (edge.EdgeIndex < 0 || edge.EdgeIndex >= mesh.Edges.Count) throw new ArgumentException($"Edge {edge.EdgeIndex} is outside brush {edge.BrushId}.");
            var selected = mesh.Edges[edge.EdgeIndex];
            var delta = Private(edge.Delta);
            Set(brush.Id, selected.A, brush.Body.Vertices[selected.A] + delta);
            Set(brush.Id, selected.B, brush.Body.Vertices[selected.B] + delta);
        }
        var patches = new List<Patch>();
        var changed = new Dictionary<int, Shape>();
        int changedVertices = 0;
        foreach (var brush in brushes.Values)
        {
            var points = brush.Body.Vertices.Select((p, i) => targets.GetValueOrDefault((brush.Id, i), p)).ToArray();
            int count = points.Where((p, i) => !Near(p, brush.Body.Vertices[i])).Count();
            if (count == 0) continue;
            changedVertices += count;
            var faces = brush.Body.Faces.Select(face =>
            {
                var polygon = face.Polygon.Select(p => points[Array.FindIndex(brush.Body.Vertices, q => Near(p, q))]).ToArray();
                GPlane? plane = null;
                for (int i = 1; i + 1 < polygon.Length && plane is null; i++)
                    if (Cross(polygon[i] - polygon[0], polygon[i + 1] - polygon[0]).Length > Epsilon)
                        plane = Plane(polygon[0], polygon[i], polygon[i + 1]);
                if (plane is not { } valid || polygon.Any(p => Math.Abs(valid.Distance(p)) > Epsilon))
                    throw Invalid($"Deformation makes side {face.Source!.Id} degenerate or nonplanar.");
                if (points.Any(p => valid.Distance(p) > Epsilon)) throw Invalid("Deformation is nonconvex or inverts a face.");
                for (int i = 0; i < polygon.Length; i++)
                    if (Dot(Cross(polygon[(i + 1) % polygon.Length] - polygon[i],
                        polygon[(i + 2) % polygon.Length] - polygon[(i + 1) % polygon.Length]), valid.N) <= Epsilon * Epsilon)
                        throw Invalid("Deformation collapses an edge or makes a nonconvex face.");
                return face with { Plane = valid, Polygon = polygon };
            }).ToArray();
            var rebuilt = Build(faces);
            VerifyVertices(rebuilt, points);
            changed[brush.Id] = rebuilt;
            foreach (var face in faces)
            {
                if (!SamePlane(face.Plane, face.Source!.Plane)) Replace(patches, face.Source.Node.Required("plane"), PlaneText(face.Polygon));
                UpdateVerticesPlus(patches, face.Source.Node, face.Polygon,
                    brush.Body.Faces.Single(f => f.Source!.Id == face.Source.Id).Polygon);
            }
        }
        string text = document.Patch(patches);
        ValidateSerialization(text, changed);
        return new(text, new("deform", changed.Keys.ToArray(), changedVertices, []));
    }

    /// <summary>Grid snap, then independent selected-axis alignment to neighboring brush face support planes within tolerance.
    /// The entire batch must retain planar convex faces; neighbors are read-only and selection indices refer to the original input.</summary>
    public static BrushGeometryEdit Snap(string vmf, IReadOnlyList<BrushVertexSelection> selections, double? grid = null,
        IReadOnlyList<int>? neighborBrushIds = null, double tolerance = 1, string axes = "xyz")
    {
        if (grid is { } size && (!double.IsFinite(size) || size <= 0)) throw new ArgumentException("Grid size must be finite and positive.");
        if (!double.IsFinite(tolerance) || tolerance < 0) throw new ArgumentException("Snap tolerance must be finite and nonnegative.");
        if (string.IsNullOrEmpty(axes) || axes.Any(c => c is not ('x' or 'y' or 'z')) || axes.Distinct().Count() != axes.Length)
            throw new ArgumentException("axes must be a nonempty selection of x, y, z without duplicates.");
        if (grid is null && neighborBrushIds is not { Count: > 0 }) throw new ArgumentException("Supply a grid or neighboring brush IDs.");
        var document = new Document(vmf);
        var selected = Select(document, selections);
        var neighbors = (neighborBrushIds ?? []).Distinct().Select(document.Read).ToArray();
        if (neighbors.Any(n => selected.Any(s => s.Brush.Id == n.Id))) throw new ArgumentException("Selected brushes cannot also be read-only snap neighbors.");
        var moves = new List<BrushVertexMove>();
        foreach (var (brush, indices) in selected)
            foreach (int index in indices)
            {
                var p = brush.Body.Vertices[index];
                var snapped = p;
                foreach (char axis in axes)
                {
                    double coordinate = Component(p, axis);
                    if (grid is { } step) coordinate = Math.Round(coordinate / step, MidpointRounding.AwayFromZero) * step;
                    var seed = With(snapped, axis, coordinate);
                    double distance = double.PositiveInfinity, target = coordinate;
                    foreach (var plane in neighbors.SelectMany(n => n.Body.Faces).Select(f => f.Plane))
                    {
                        double component = Component(plane.N, axis);
                        if (Math.Abs(component) < 1e-10) continue;
                        double delta = -plane.Distance(seed) / component;
                        if (Math.Abs(delta) <= tolerance && Math.Abs(delta) < distance)
                        {
                            distance = Math.Abs(delta);
                            target = coordinate + delta;
                        }
                    }
                    snapped = With(snapped, axis, target);
                }
                moves.Add(new(brush.Id, index, snapped.Public));
            }
        var edit = Deform(vmf, moves);
        return edit with { Report = edit.Report with { Operation = "snap" } };
    }

    /// <summary>Orthogonally project the selected vertices onto an arbitrary plane, rejecting any invalid resulting brush.</summary>
    public static BrushGeometryEdit Align(string vmf, IReadOnlyList<BrushVertexSelection> selections,
        BrushGeometryPoint planePoint, BrushGeometryPoint planeNormal)
    {
        var plane = Plane(planePoint, planeNormal);
        var document = new Document(vmf);
        var edit = Deform(vmf, Select(document, selections).SelectMany(s => s.Indices.Select(i =>
        {
            var p = s.Brush.Body.Vertices[i];
            return new BrushVertexMove(s.Brush.Id, i, (p - plane.N * plane.Distance(p)).Public);
        })).ToArray());
        return edit with { Report = edit.Report with { Operation = "align" } };
    }

    /// <summary>Keep both positive-volume halves. Negative half retains the solid ID and surviving side IDs; cloned and cap IDs are fresh.</summary>
    public static BrushGeometryEdit Split(string vmf, int brushId, BrushGeometryPoint planePoint,
        BrushGeometryPoint planeNormal, string? capMaterial = null)
    {
        if (capMaterial is not null && (string.IsNullOrWhiteSpace(capMaterial) || capMaterial.Any(char.IsControl)))
            throw new ArgumentException("Cap material must be a nonempty material name without control characters.");
        var plane = Plane(planePoint, planeNormal);
        var document = new Document(vmf);
        var brush = document.Read(brushId);
        if (!brush.Body.Vertices.Any(p => plane.Distance(p) < -Epsilon) || !brush.Body.Vertices.Any(p => plane.Distance(p) > Epsilon))
            throw Invalid("Split plane must cross the brush interior, producing two positive-volume halves.");
        var negative = Clip(brush.Body, plane, brush.Sides[0]) ?? throw Invalid("Empty negative split half.");
        var positive = Clip(brush.Body, plane.Reverse, brush.Sides[0]) ?? throw Invalid("Empty positive split half.");
        int secondId = document.AllocateId();
        var negativeFaces = negative.Faces.Select(f => (Face: f, Id: SamePlane(f.Plane, f.Source!.Plane) ? f.Source.Id : document.AllocateId(),
            Material: SamePlane(f.Plane, f.Source!.Plane) ? null : capMaterial)).ToArray();
        var positiveFaces = positive.Faces.Select(f => (Face: f, Id: document.AllocateId(),
            Material: SamePlane(f.Plane, f.Source!.Plane) ? null : capMaterial)).ToArray();
        string halves = document.Solid(brush, brush.Id, negativeFaces) + "\n" + document.Solid(brush, secondId, positiveFaces);
        string text = document.Patch([new(brush.Node.Start, brush.Node.End - brush.Node.Start, halves)]);
        ValidateSerialization(text, new Dictionary<int, Shape> { [brush.Id] = negative, [secondId] = positive });
        if (Math.Abs(negative.Volume + positive.Volume - brush.Body.Volume) > VolumeTolerance(brush.Body)) throw Invalid("Split failed volume conservation.");
        return new(text, new("split", [brush.Id, secondId], 0, []));
    }

    /// <summary>Merge only when the exact union is convex. A convex coverage subtraction rejects gaps, concavity and newly filled space.
    /// Retains the first brush's owner/metadata and each chosen boundary face's original ID, UV and metadata.</summary>
    public static BrushGeometryEdit Merge(string vmf, IReadOnlyList<int> brushIds)
    {
        ArgumentNullException.ThrowIfNull(brushIds);
        if (brushIds.Count is < 2 or > 32 || brushIds.Distinct().Count() != brushIds.Count) throw new ArgumentException("Supply 2..32 distinct brush IDs.");
        var document = new Document(vmf);
        var brushes = brushIds.Select(document.Read).ToArray();
        var first = brushes[0];
        if (brushes.Any(b => b.Owner != first.Owner || b.Node.Parent != first.Node.Parent))
            throw Invalid("Merged brushes must have the same world/entity owner and hidden container.");
        var vertices = brushes.SelectMany(b => b.Body.Vertices).ToArray();
        var supports = new List<ShapeFace>();
        foreach (var face in brushes.SelectMany(b => b.Body.Faces))
        {
            if (vertices.Any(p => face.Plane.Distance(p) > Epsilon)) continue;
            var existing = supports.FirstOrDefault(f => SamePlane(f.Plane, face.Plane));
            if (existing is null) supports.Add(face);
            else if (Metadata(existing.Source!.Node) != Metadata(face.Source!.Node))
                throw Invalid("Coplanar boundary faces have incompatible materials, UV or side metadata; a single merged face cannot preserve both.");
        }
        var hull = Build(supports.ToArray());
        List<Shape> uncovered = [hull];
        foreach (var brush in brushes)
        {
            var remaining = new List<Shape>();
            foreach (var cell in uncovered)
            {
                Shape? inside = cell;
                foreach (var face in brush.Body.Faces)
                {
                    if (inside is null) break;
                    var outside = Clip(inside, face.Plane.Reverse);
                    if (outside is not null) remaining.Add(outside);
                    inside = Clip(inside, face.Plane);
                    if (remaining.Count > 4096) throw Invalid("Merge coverage exceeds 4096 convex cells; use a smaller brush batch.");
                }
            }
            uncovered = remaining;
            if (uncovered.Count == 0) break;
        }
        if (uncovered.Sum(c => c.Volume) > VolumeTolerance(hull)) throw Invalid("The union is nonconvex or separated; merging would fill previously empty space.");
        var merged = document.Solid(first, first.Id, hull.Faces.Select(f => (f, f.Source!.Id, (string?)null)).ToArray());
        var patches = brushes.Select(b => new Patch(b.Node.Start, b.Node.End - b.Node.Start, b == first ? merged : "")).ToArray();
        string text = document.Patch(patches);
        ValidateSerialization(text, new Dictionary<int, Shape> { [first.Id] = hull });
        return new(text, new("merge", [first.Id], 0, brushes.Skip(1).Select(b => b.Id).ToArray()));
    }

    private static double VolumeTolerance(Shape shape) => Math.Max(1e-7, shape.Volume * 1e-10);
    private static string Metadata(Node node) => string.Join(";", node.Values.Where(v => v.Key is not ("id" or "plane"))
        .OrderBy(v => v.Key, StringComparer.Ordinal).Select(v => v.Key + "=" + v.Text)) + "{" +
        string.Join(";", node.Children.Where(c => c.Name != "vertices_plus").Select(c => c.Name + Metadata(c))) + "}";
    private static double Component(P p, char axis) => axis switch { 'x' => p.X, 'y' => p.Y, _ => p.Z };
    private static P With(P p, char axis, double value) => axis switch { 'x' => p with { X = value }, 'y' => p with { Y = value }, _ => p with { Z = value } };

    private static (Brush Brush, int[] Indices)[] Select(Document document, IReadOnlyList<BrushVertexSelection> selections)
    {
        ArgumentNullException.ThrowIfNull(selections);
        if (selections.Count is < 1 or > 1000) throw new ArgumentException("Supply 1..1000 brush vertex selections.");
        if (selections.Any(s => s is null) || selections.Select(s => s.BrushId).Distinct().Count() != selections.Count)
            throw new ArgumentException("Brush selections must be nonnull and unique.");
        return selections.Select(s =>
        {
            var brush = document.Read(s.BrushId);
            var indices = s.VertexIndices ?? Enumerable.Range(0, brush.Body.Vertices.Length).ToArray();
            if (indices.Length == 0 || indices.Distinct().Count() != indices.Length || indices.Any(i => i < 0 || i >= brush.Body.Vertices.Length))
                throw new ArgumentException("Vertex indices must be nonempty, unique and within the inspected brush.");
            return (brush, indices);
        }).ToArray();
    }

    private static void VerifyVertices(Shape shape, IReadOnlyList<P> points)
    {
        if (shape.Vertices.Length != points.Count || points.Any(p => !shape.Vertices.Any(q => Near(p, q))))
            throw Invalid("Deformation changes topology or creates unintended intersection vertices.");
    }
    private static void ValidateSerialization(string text, IReadOnlyDictionary<int, Shape> expected)
    {
        if (expected.Count == 0) return;
        var parsed = new Document(text);
        foreach (var (id, shape) in expected)
        {
            var actual = parsed.Read(id).Body;
            VerifyVertices(actual, shape.Vertices);
            if (actual.Faces.Length != shape.Faces.Length || Math.Abs(actual.Volume - shape.Volume) > VolumeTolerance(shape))
                throw Invalid("Serialized brush differs from the validated geometry.");
        }
    }
}
