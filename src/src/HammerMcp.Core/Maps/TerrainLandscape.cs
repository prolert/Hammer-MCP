using System.Numerics;
using HammerMcp.Core.Assets;

namespace HammerMcp.Core.Maps;

/// <summary>Pure bounded landscape operations. All dimensions use Hammer units, all angles degrees.
/// Each operation returns independent grids and rejects new triangle or shared-edge defects.</summary>
public static class TerrainLandscape
{
    public static TerrainEditResult FitRoad(IReadOnlyList<TerrainFace> faces, IReadOnlyList<Vector3> centerline,
        float width, float transition, TerrainBrush brush, float bankDegrees = 0)
    {
        if (centerline is not { Count: >= 2 and <= 4096 } || centerline.Any(p => !Finite(p)) ||
            !float.IsFinite(width) || width <= 0 || !float.IsFinite(transition) || transition < 0 ||
            !float.IsFinite(bankDegrees) || MathF.Abs(bankDegrees) >= 80)
            throw Invalid("Road needs 2..4096 finite points, positive width, nonnegative transition and bank in (-80,80).");
        for (int i = 1; i < centerline.Count; i++)
            if (Vector2.Distance(new(centerline[i - 1].X, centerline[i - 1].Y), new(centerline[i].X, centerline[i].Y)) < .0001f)
                throw Invalid("Road centerline must have nonzero horizontal segments.");
        Budget(faces, centerline.Count - 1);
        var output = Copy(faces, brush);
        float half = width / 2, bank = MathF.Tan(bankDegrees * MathF.PI / 180);
        foreach (var face in output)
            for (int i = 0; i < face.Points.Length; i++)
            {
                if (brush.PreserveBorders && Border(face, i)) continue;
                var point = face.Points[i];
                float nearest = float.PositiveInfinity, height = point.Z;
                for (int segment = 1; segment < centerline.Count; segment++)
                {
                    var a = centerline[segment - 1]; var b = centerline[segment];
                    var delta = new Vector2(b.X - a.X, b.Y - a.Y);
                    var from = new Vector2(point.X - a.X, point.Y - a.Y);
                    float t = Math.Clamp(Vector2.Dot(from, delta) / delta.LengthSquared(), 0, 1);
                    var offset = from - delta * t;
                    float distance = offset.Length();
                    if (distance >= nearest) continue;
                    nearest = distance;
                    float signed = (delta.X * offset.Y - delta.Y * offset.X) / delta.Length();
                    height = a.Z + (b.Z - a.Z) * t + signed * bank;
                }
                float roadWeight = nearest <= half ? 1 : transition == 0 ? 0 : Smooth(1 - (nearest - half) / transition);
                float weight = roadWeight * Weight(point, brush);
                face.Points[i].Z += (height - point.Z) * weight;
            }
        return Finish(faces, output, brush);
    }

    public static TerrainEditResult FitProp(IReadOnlyList<TerrainFace> faces, Vector3[] triangles, TerrainBrush brush,
        float depth = 256, float offset = 0, string ray = "nearest", bool requireAll = false)
    {
        if (triangles is not { Length: > 0 and <= 1500000 } || triangles.Length % 3 != 0 || triangles.Any(p => !Finite(p)) ||
            !Enumerable.Range(0, triangles.Length / 3).Any(i => Vector3.Cross(triangles[i * 3 + 1] - triangles[i * 3], triangles[i * 3 + 2] - triangles[i * 3]).LengthSquared() > 1e-12f) ||
            !float.IsFinite(depth) || depth <= 0 || !float.IsFinite(offset) || ray is not ("nearest" or "up" or "down"))
            throw Invalid("Fit prop needs finite nondegenerate world triangles, positive depth, finite offset, and nearest/up/down ray.");
        var mesh = new TerrainTriangleIndex(triangles);
        var output = Copy(faces, brush);
        int missed = 0;
        foreach (var face in output)
            for (int i = 0; i < face.Points.Length; i++)
            {
                if (brush.PreserveBorders && Border(face, i)) continue;
                var point = face.Points[i];
                float weight = Weight(point, brush);
                if (weight == 0) continue;
                var up = ray == "down" ? null : mesh.Nearest(point, Vector3.UnitZ, depth);
                var down = ray == "up" ? null : mesh.Nearest(point, -Vector3.UnitZ, depth);
                float? move = up is { } u && (down is null || u <= down.Value) ? u : down is { } d ? -d : null;
                if (move is null) { missed++; continue; }
                face.Points[i].Z += (move.Value + offset) * weight;
            }
        if (requireAll && missed > 0) throw Invalid($"No prop surface within depth at {missed} affected vertices.");
        return Finish(faces, output, brush, missed);
    }

    /// <summary>Load the actual LOD-0 Source model, not an axis-aligned bounding box.</summary>
    public static Vector3[] PropTriangles(AssetResolver assets, string model, Vector3 origin, Vector3 angles,
        float scale = 1, int body = 0)
    {
        model = model.Replace('\\', '/');
        if (!model.StartsWith("models/", StringComparison.OrdinalIgnoreCase) || !model.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase) ||
            model.Contains(':') || model.Split('/').Any(s => s is "" or "." or "..") || !Finite(origin) || !Finite(angles) ||
            !float.IsFinite(scale) || scale <= 0 || scale > 1000 || body < 0)
            throw Invalid("Model needs a relative models/*.mdl path, finite transform, positive scale <=1000 and nonnegative body.");
        string stem = model[..^4];
        var mdl = assets.Read(model)?.Data ?? throw Invalid($"Model not found: {model}");
        var vvd = assets.Read(stem + ".vvd")?.Data ?? throw Invalid($"Model vertices not found: {model}");
        var vtx = (assets.Read(stem + ".dx90.vtx") ?? assets.Read(stem + ".vtx"))?.Data ?? throw Invalid($"Model topology not found: {model}");
        return StudioMesh.Read(mdl, vvd, vtx, StudioMesh.Transform(origin, angles, scale), body);
    }

    /// <summary>Deterministic thermal erosion. Transfers height between unique graph vertices;
    /// total discrete height is conserved, not a hydraulic or physical-volume simulation.</summary>
    public static TerrainEditResult Erode(IReadOnlyList<TerrainFace> faces, TerrainBrush brush,
        int iterations = 16, float talusDegrees = 30, float rate = .25f)
    {
        if (iterations is < 1 or > 128 || !float.IsFinite(talusDegrees) || talusDegrees is < 0 or >= 89 ||
            !float.IsFinite(rate) || rate is < 0 or > .5f) throw Invalid("Erosion needs 1..128 iterations, talus 0..89 exclusive and rate 0..0.5.");
        Budget(faces, iterations);
        var output = Copy(faces, brush);
        var graph = Graph(output);
        float talus = MathF.Tan(talusDegrees * MathF.PI / 180);
        var heights = graph.Nodes.Select(n => n.Point.Z).ToArray();
        var locked = graph.Nodes.Select(n => brush.PreserveBorders && n.Members.Any(m => Border(output[m.Face], m.Index))).ToArray();
        for (int pass = 0; pass < iterations; pass++)
        {
            var change = new double[heights.Length];
            for (int n = 0; n < heights.Length; n++)
            {
                if (locked[n]) continue;
                int lowest = -1; float excess = 0;
                foreach (int neighbor in graph.Nodes[n].Neighbors)
                {
                    if (locked[neighbor]) continue;
                    float distance = Vector2.Distance(new(graph.Nodes[n].Point.X, graph.Nodes[n].Point.Y), new(graph.Nodes[neighbor].Point.X, graph.Nodes[neighbor].Point.Y));
                    float candidate = heights[n] - heights[neighbor] - talus * distance;
                    if (candidate > excess) { excess = candidate; lowest = neighbor; }
                }
                if (lowest < 0) continue;
                float weight = MathF.Min(Weight(graph.Nodes[n].Point, brush), Weight(graph.Nodes[lowest].Point, brush));
                // Bound cumulative incoming flux even when several higher neighbors choose
                // the same low vertex, preventing a new overshoot above its donors.
                double transfer = excess * rate * weight / Math.Max(1, graph.Nodes[lowest].Neighbors.Count);
                change[n] -= transfer; change[lowest] += transfer;
            }
            for (int n = 0; n < heights.Length; n++) heights[n] += (float)change[n];
        }
        for (int n = 0; n < graph.Nodes.Count; n++)
            foreach (var member in graph.Nodes[n].Members) output[member.Face].Points[member.Index].Z = heights[n];
        return Finish(faces, output, brush);
    }

    /// <summary>Alpha is a weighted membership in increasing slope/height and proximity to explicit
    /// environment sample points. This changes VMF alpha only, not materials or shader definitions.</summary>
    public static TerrainEditResult AutoBlend(IReadOnlyList<TerrainFace> faces, TerrainBrush brush,
        float slopeMin = 15, float slopeMax = 60, float heightMin = 0, float heightMax = 512,
        float slopeWeight = 1, float heightWeight = 0, IReadOnlyList<Vector3>? environmentPoints = null,
        float environmentRadius = 128, float environmentWeight = 0)
    {
        if (!float.IsFinite(slopeMin) || !float.IsFinite(slopeMax) || slopeMin < 0 || slopeMax > 90 || slopeMin >= slopeMax ||
            !float.IsFinite(heightMin) || !float.IsFinite(heightMax) || heightMin >= heightMax ||
            !float.IsFinite(slopeWeight) || !float.IsFinite(heightWeight) || !float.IsFinite(environmentWeight) ||
            slopeWeight < 0 || heightWeight < 0 || environmentWeight < 0 || slopeWeight + heightWeight + environmentWeight <= 0 ||
            !float.IsFinite(environmentRadius) || environmentRadius <= 0 ||
            environmentPoints is { Count: > 10000 } || environmentPoints?.Any(p => !Finite(p)) == true ||
            environmentWeight > 0 && environmentPoints is not { Count: > 0 })
            throw Invalid("Blend needs valid ordered slope/height ranges, nonnegative weights with positive sum, and finite environment samples/radius when weighted.");
        if (!float.IsFinite(slopeWeight + heightWeight + environmentWeight)) throw Invalid("Blend weight sum must be finite.");
        Budget(faces, environmentWeight > 0 ? environmentPoints!.Count : 1);
        var output = Copy(faces, brush);
        float sum = slopeWeight + heightWeight + environmentWeight;
        foreach (var face in output)
            for (int i = 0; i < face.Points.Length; i++)
            {
                if (brush.PreserveBorders && Border(face, i)) continue;
                int row = i / face.Size, col = i % face.Size;
                var horizontal = face.Points[row * face.Size + Math.Min(face.Size - 1, col + 1)] - face.Points[row * face.Size + Math.Max(0, col - 1)];
                var vertical = face.Points[Math.Min(face.Size - 1, row + 1) * face.Size + col] - face.Points[Math.Max(0, row - 1) * face.Size + col];
                var normal = Vector3.Cross(horizontal, vertical);
                float slope = normal.LengthSquared() <= 1e-12f ? 90 : MathF.Acos(Math.Clamp(MathF.Abs(normal.Z) / normal.Length(), 0, 1)) * 180 / MathF.PI;
                var point = face.Points[i];
                float environment = 0;
                if (environmentWeight > 0)
                    environment = Smooth(1 - environmentPoints!.Min(p => Vector3.Distance(p, point)) / environmentRadius);
                float alpha = 255 * (slopeWeight * Smooth((slope - slopeMin) / (slopeMax - slopeMin)) +
                    heightWeight * Smooth((point.Z - heightMin) / (heightMax - heightMin)) + environmentWeight * environment) / sum;
                face.Alpha[i] += (alpha - face.Alpha[i]) * Weight(point, brush);
            }
        return Finish(faces, output, brush);
    }

    public static TerrainEditResult ContinuousSmooth(IReadOnlyList<TerrainFace> faces, TerrainBrush brush,
        int iterations = 4, float amount = .5f)
    {
        if (iterations is < 1 or > 32 || !float.IsFinite(amount) || amount is < 0 or > 1)
            throw Invalid("Continuous smooth needs 1..32 iterations and amount 0..1.");
        Budget(faces, iterations);
        var output = Copy(faces, brush);
        var analysis = TerrainSeams.Analyze(faces);
        if (analysis.MaxGap > .01f) throw Invalid("Continuous smooth requires sewn selected edges; run terrain_sew first.");
        var exposed = Exposed(faces, analysis);
        for (int pass = 0; pass < iterations; pass++)
        {
            var result = TerrainEdits.Sculpt(output, "smooth", brush with { PreserveBorders = false }, amount, iterations: 1);
            var next = result.Faces.ToArray();
            for (int f = 0; f < next.Length; f++)
                for (int i = 0; i < next[f].Points.Length; i++)
                    if (brush.PreserveBorders && exposed[f][i]) next[f].Points[i] = output[f].Points[i];
            output = next.Length > 1 ? TerrainSeams.Sew(next, next.Select(f => f.SideId).ToArray(),
                new(MaxMovement: brush.MaxMove)).Faces.ToArray() : next;
        }
        return Finish(faces, output, brush);
    }

    private static TerrainFace[] Copy(IReadOnlyList<TerrainFace> faces, TerrainBrush brush)
    {
        if (!Finite(brush.Center) || !float.IsFinite(brush.Radius) || brush.Radius <= 0 ||
            !float.IsFinite(brush.Strength) || brush.Strength is < 0 or > 1 || !float.IsFinite(brush.MaxMove) || brush.MaxMove < 0 ||
            brush.Falloff is not ("constant" or "smooth" or "linear" or "gaussian") || faces.Count is < 1 or > 8192 ||
            faces.Sum(f => (long)f.Points.Length) > 500000)
            throw Invalid("Invalid landscape brush or face count (1..8192).");
        _ = TerrainSeams.Analyze(faces);
        return faces.Select(f => f with { Points = (Vector3[])f.Points.Clone(), Alpha = (float[])f.Alpha.Clone() }).ToArray();
    }

    private static TerrainEditResult Finish(IReadOnlyList<TerrainFace> before, TerrainFace[] after, TerrainBrush brush, int missed = 0)
    {
        var deltas = new List<TerrainVertexDelta>();
        for (int f = 0; f < after.Length; f++)
            for (int i = 0; i < after[f].Points.Length; i++)
            {
                var a = before[f].Points[i]; var b = after[f].Points[i];
                if (!Finite(b) || Vector3.Distance(a, b) > brush.MaxMove + 1e-5f || !float.IsFinite(after[f].Alpha[i]) || after[f].Alpha[i] is < 0 or > 255)
                    throw Invalid($"Landscape edit exceeds maxMove or valid alpha at side {after[f].SideId}, vertex {i}.");
                if (a != b || before[f].Alpha[i] != after[f].Alpha[i])
                    deltas.Add(new(after[f].SideId, i, a, b, before[f].Alpha[i], after[f].Alpha[i]));
            }
        var validation = TerrainSeams.Validate(after, before);
        if (!validation.IsValid) throw Invalid("Landscape edit rejected: " + string.Join(" ", validation.Issues.Take(4).Select(i => i.Message)));
        return new(after, deltas, missed);
    }

    private static float Weight(Vector3 point, TerrainBrush brush)
    {
        float t = Vector2.Distance(new(point.X, point.Y), new(brush.Center.X, brush.Center.Y)) / brush.Radius;
        if (t > 1) return 0;
        float x = 1 - t;
        return brush.Strength * (brush.Falloff switch
        {
            "constant" => 1,
            "linear" => x,
            "gaussian" => (MathF.Exp(-4 * t * t) - MathF.Exp(-4)) / (1 - MathF.Exp(-4)),
            _ => Smooth(x)
        });
    }
    private static float Smooth(float value) { value = Math.Clamp(value, 0, 1); return value * value * (3 - 2 * value); }
    private static void Budget(IReadOnlyList<TerrainFace> faces, int multiplier)
    {
        if (faces.Sum(f => (long)f.Points.Length) * multiplier > 50000000)
            throw Invalid("Landscape batch exceeds 50 million vertex-work units. Select a smaller region or reduce segments, samples or iterations.");
    }
    private static bool Border(TerrainFace face, int i) => i / face.Size == 0 || i / face.Size == face.Size - 1 || i % face.Size == 0 || i % face.Size == face.Size - 1;
    private static bool Finite(Vector3 point) => float.IsFinite(point.X) && float.IsFinite(point.Y) && float.IsFinite(point.Z);
    private static InvalidDataException Invalid(string message) => new(message);

    private sealed record Member(int Face, int Index);
    private sealed record GraphNode(Vector3 Point, List<Member> Members, SortedSet<int> Neighbors);
    private sealed record VertexGraph(List<GraphNode> Nodes);
    private static VertexGraph Graph(IReadOnlyList<TerrainFace> faces)
    {
        var nodes = new List<GraphNode>();
        var ids = new Dictionary<Vector3, int>();
        var indices = faces.Select(f => new int[f.Points.Length]).ToArray();
        for (int f = 0; f < faces.Count; f++)
            for (int i = 0; i < faces[f].Points.Length; i++)
            {
                var point = faces[f].Points[i];
                if (!ids.TryGetValue(point, out int id)) { id = nodes.Count; ids.Add(point, id); nodes.Add(new(point, [], [])); }
                nodes[id].Members.Add(new(f, i)); indices[f][i] = id;
            }
        for (int f = 0; f < faces.Count; f++)
            for (int i = 0; i < faces[f].Points.Length; i++)
            {
                int id = indices[f][i], size = faces[f].Size;
                if (i % size + 1 < size) Join(id, indices[f][i + 1]);
                if (i / size + 1 < size) Join(id, indices[f][i + size]);
            }
        return new(nodes);
        void Join(int a, int b) { if (a == b) return; nodes[a].Neighbors.Add(b); nodes[b].Neighbors.Add(a); }
    }

    private static bool[][] Exposed(IReadOnlyList<TerrainFace> faces, TerrainSeamAnalysis analysis)
    {
        return faces.Select(face => Enumerable.Range(0, face.Points.Length).Select(i =>
        {
            if (!Border(face, i)) return false;
            int row = i / face.Size, col = i % face.Size, last = face.Size - 1;
            return col == 0 && Open(0, row / (float)last) || row == last && Open(1, col / (float)last) ||
                col == last && Open(2, 1 - row / (float)last) || row == 0 && Open(3, 1 - col / (float)last);
            bool Open(int edge, float t)
            {
                float half = .49f / last, low = MathF.Max(0, t - half), high = MathF.Min(1, t + half);
                return !analysis.Seams.Any(s => s.SideA == face.SideId && s.EdgeA == edge && s.AStart <= low + 1e-5 && s.AEnd >= high - 1e-5 ||
                    s.SideB == face.SideId && s.EdgeB == edge && MathF.Min(s.BStart, s.BEnd) <= low + 1e-5 && MathF.Max(s.BStart, s.BEnd) >= high - 1e-5);
            }
        }).ToArray()).ToArray();
    }
}
