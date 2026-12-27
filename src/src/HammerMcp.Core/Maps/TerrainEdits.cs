using System.Globalization;
using System.Numerics;
using HammerMcp.Core.Assets;

namespace HammerMcp.Core.Maps;

/// <summary>A world-space circular brush. Radius is measured perpendicular to the operation's axis.</summary>
public sealed record TerrainBrush(Vector3 Center, float Radius, float Strength = 1,
    string Falloff = "smooth", bool PreserveBorders = true, float MaxMove = 256);

/// <summary>An exact change at a row-major vertex index; alpha-only changes keep Before equal to After.</summary>
public sealed record TerrainVertexDelta(int SideId, int Index, Vector3 Before, Vector3 After,
    float AlphaBefore, float AlphaAfter);

public sealed record TerrainEditResult(IReadOnlyList<TerrainFace> Faces,
    IReadOnlyList<TerrainVertexDelta> Deltas, int MissedVertices = 0);

/// <summary>Pure batched edits. Inputs are never changed, including when a later vertex fails validation.</summary>
public static class TerrainEdits
{
    /// <summary>Raise/lower along axis (default Z), smooth heights synchronously, or flatten to an axis coordinate.</summary>
    public static TerrainEditResult Sculpt(IReadOnlyList<TerrainFace> faces, string mode, TerrainBrush brush,
        float amount = 1, float? flattenHeight = null, int iterations = 1, Vector3? axis = null)
    {
        var direction = Direction(axis ?? Vector3.UnitZ);
        var output = Copies(faces, brush);
        mode = mode.ToLowerInvariant();
        if (mode is not ("raise" or "lower" or "smooth" or "flatten") || !float.IsFinite(amount) || amount < 0 ||
            iterations is < 1 or > 32 || (mode == "smooth" && amount > 1) ||
            (flattenHeight is { } height && !float.IsFinite(height)))
            throw Invalid("Sculpt needs raise, lower, smooth or flatten, finite nonnegative amount and 1..32 iterations; smooth amount is 0..1.");
        var level = flattenHeight ?? Vector3.Dot(brush.Center, direction);
        int passes = mode == "smooth" ? iterations : 1;
        for (int pass = 0; pass < passes; pass++)
        {
            // Coincident selected vertices share one neighborhood, so smoothing does not split their seam.
            var neighbors = mode == "smooth" ? Neighbors(output) : null;
            var changed = new List<(Vector3[] Points, int Index, Vector3 Value)>();
            foreach (var face in output)
                for (int index = 0; index < face.Points.Length; index++)
                {
                    if (brush.PreserveBorders && Border(face.Size, index)) continue;
                    var point = face.Points[index];
                    float weight = Weight(point, brush, direction);
                    if (weight <= 0) continue;
                    float distance = mode switch
                    {
                        "raise" => amount,
                        "lower" => -amount,
                        "flatten" => level - Vector3.Dot(point, direction),
                        _ => Vector3.Dot(Average(neighbors![point]) - point, direction) * amount,
                    };
                    changed.Add((face.Points, index, point + direction * (distance * weight)));
                }
            foreach (var change in changed) change.Points[change.Index] = change.Value;
        }
        return Finish(faces, output, brush);
    }

    /// <summary>Blend toward alpha 0..255. This API never changes geometry or a face's base grid.</summary>
    public static TerrainEditResult PaintAlpha(IReadOnlyList<TerrainFace> faces, TerrainBrush brush, float alpha)
    {
        if (!float.IsFinite(alpha) || alpha is < 0 or > 255) throw Invalid("Alpha must be finite and between 0 and 255.");
        var output = Copies(faces, brush);
        foreach (var face in output)
            for (int index = 0; index < face.Points.Length; index++)
                if (!brush.PreserveBorders || !Border(face.Size, index))
                {
                    float weight = Weight(face.Points[index], brush, Vector3.UnitZ);
                    face.Alpha[index] += (alpha - face.Alpha[index]) * weight;
                }
        return Finish(faces, output, brush);
    }

    /// <summary>Project onto the nearest real triangle along a finite ray. Offset is opposite the ray direction.</summary>
    public static TerrainEditResult Conform(IReadOnlyList<TerrainFace> faces, Vector3[] triangles, TerrainBrush brush,
        Vector3? direction = null, float depth = 256, float offset = 0, bool requireAll = false)
    {
        if (!float.IsFinite(depth) || depth <= 0 || !float.IsFinite(offset))
            throw Invalid("Conform needs a finite positive depth and finite offset.");
        var ray = Direction(direction ?? -Vector3.UnitZ);
        var mesh = new TerrainTriangleIndex(ValidateTriangles(triangles));
        var output = Copies(faces, brush);
        int missed = 0;
        foreach (var face in output)
            for (int index = 0; index < face.Points.Length; index++)
            {
                if (brush.PreserveBorders && Border(face.Size, index)) continue;
                var point = face.Points[index];
                float weight = Weight(point, brush, ray);
                if (weight <= 0) continue;
                var distance = mesh.Nearest(point, ray, depth);
                if (distance is null)
                {
                    missed++;
                    continue;
                }
                face.Points[index] = point + ray * ((distance.Value - offset) * weight);
            }
        if (requireAll && missed != 0) throw Invalid($"Conform found no target within depth for {missed} affected vertices.");
        return Finish(faces, output, brush, missed);
    }

    /// <summary>Combine explicit world triangles with saved brush/face/entity IDs. Props use their actual LOD-0 mesh, never their bounds.</summary>
    public static Vector3[] BuildTarget(string mapPath, IReadOnlyList<int>? targetIds, AssetResolver? assets = null,
        IReadOnlyList<Vector3>? triangles = null)
    {
        var result = new List<Vector3>();
        if (triangles is { Count: > 0 }) result.AddRange(ValidateTriangles(triangles));
        if (targetIds is { Count: > 0 })
        {
            if (targetIds.Any(id => id <= 0) || targetIds.Distinct().Count() != targetIds.Count)
                throw Invalid("Target IDs must be positive and distinct.");
            using var reader = File.OpenText(mapPath);
            var snapshot = VmfBrushSnapshot.Parse(reader);
            var entities = VmfEntities.Read(mapPath);
            var usedBrushes = new HashSet<int>();
            var usedFaces = new HashSet<int>();
            foreach (int id in targetIds)
            {
                var brushes = snapshot.Brushes.Where(b => b.Id == id || b.EntityId == id || b.Faces.Any(f => f.Id == id)).ToArray();
                if (brushes.Length != 0)
                {
                    foreach (var brush in brushes)
                    {
                        bool whole = brush.Id == id || brush.EntityId == id;
                        if (whole && !usedBrushes.Add(brush.Id)) continue;
                        var body = ConvexSolid.FromBrush(brush) ?? throw Invalid($"Target brush {brush.Id} is not a closed convex solid.");
                        var sheets = brush.Faces.Any(f => f.HasDisplacement) ? DisplacementSheet.FromBrush(brush) : null;
                        if (brush.Faces.Any(f => f.HasDisplacement) && sheets is null)
                            throw Invalid($"Target brush {brush.Id} has unreadable displacement geometry.");
                        int sheet = 0;
                        for (int i = 0; i < brush.Faces.Length; i++)
                        {
                            var face = brush.Faces[i];
                            var displaced = face.HasDisplacement ? sheets![sheet++].Mesh : null;
                            if ((!whole && face.Id != id) || !usedFaces.Add(face.Id)) continue;
                            if (displaced is not null) result.AddRange(displaced);
                            else if (sheets is null)
                                for (int p = 1; p + 1 < body.Faces[i].Length; p++)
                                    result.AddRange([body.Faces[i][0], body.Faces[i][p], body.Faces[i][p + 1]]);
                        }
                    }
                    continue;
                }
                var matches = entities.Where(e => e.Id == id).ToArray();
                if (matches.Length != 1 || !matches[0].ClassName.StartsWith("prop_", StringComparison.OrdinalIgnoreCase))
                    throw Invalid($"Target ID {id} is not a supported brush, displacement face or prop.");
                if (assets is null) throw Invalid("Prop targets require the game's asset resolver.");
                result.AddRange(PropMesh(matches[0], assets));
            }
        }
        return ValidateTriangles(result);
    }

    private static Vector3[] PropMesh(VmfEntity entity, AssetResolver assets)
    {
        var kv = entity.KeyValues;
        string model = (kv.GetValueOrDefault("model") ?? "").Replace('\\', '/');
        if (!model.StartsWith("models/", StringComparison.OrdinalIgnoreCase) || !model.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase) ||
            model.Contains(':') || model.Split('/').Any(s => s is "" or "." or ".."))
            throw Invalid($"Prop {entity.Id} has an invalid model path.");
        string stem = model[..^4];
        var mdl = assets.Read(model)?.Data ?? throw Invalid($"Model not found: {model}");
        var vvd = assets.Read(stem + ".vvd")?.Data ?? throw Invalid($"Model vertices not found: {model}");
        var vtx = (assets.Read(stem + ".dx90.vtx") ?? assets.Read(stem + ".vtx"))?.Data ?? throw Invalid($"Model topology not found: {model}");
        var scaleText = kv.GetValueOrDefault("uniformscale") ?? kv.GetValueOrDefault("modelscale") ?? "1";
        if (entity.Origin is not { } origin || VmfEntities.ParseVector(kv.GetValueOrDefault("angles") ?? "0 0 0") is not { } angles ||
            !float.TryParse(scaleText, NumberStyles.Float, CultureInfo.InvariantCulture, out float scale) ||
            !int.TryParse(kv.GetValueOrDefault("body") ?? "0", NumberStyles.Integer, CultureInfo.InvariantCulture, out int body))
            throw Invalid($"Prop {entity.Id} has invalid position, angles, scale or body.");
        return StudioMesh.Read(mdl, vvd, vtx, StudioMesh.Transform(origin, angles, scale), body);
    }

    private static TerrainFace[] Copies(IReadOnlyList<TerrainFace> faces, TerrainBrush brush)
    {
        if (!Finite(brush.Center) || !float.IsFinite(brush.Radius) || brush.Radius <= 0 ||
            !float.IsFinite(brush.Strength) || brush.Strength is < 0 or > 1 || !float.IsFinite(brush.MaxMove) || brush.MaxMove < 0 ||
            brush.Falloff is not ("constant" or "linear" or "smooth" or "gaussian"))
            throw Invalid("Brush needs a finite center, positive radius, strength 0..1, nonnegative maxMove and a supported falloff.");
        if (faces.Count == 0 || faces.Select(f => f.SideId).Distinct().Count() != faces.Count)
            throw Invalid("Supply at least one distinct terrain face.");
        foreach (var face in faces)
            if (face.Power is < 2 or > 4 || face.Points.Length != face.Size * face.Size ||
                face.Base.Length != face.Points.Length || face.Alpha.Length != face.Points.Length ||
                face.Points.Any(p => !Finite(p)) || face.Base.Any(p => !Finite(p)) || face.Alpha.Any(a => !float.IsFinite(a) || a is < 0 or > 255))
                throw Invalid($"Terrain side {face.SideId} has invalid grid or vertex data.");
        return faces.Select(f => f with { Base = (Vector3[])f.Base.Clone(), Points = (Vector3[])f.Points.Clone(), Alpha = (float[])f.Alpha.Clone() }).ToArray();
    }

    private static TerrainEditResult Finish(IReadOnlyList<TerrainFace> original, TerrainFace[] output, TerrainBrush brush, int missed = 0)
    {
        var deltas = new List<TerrainVertexDelta>();
        for (int f = 0; f < output.Length; f++)
            for (int i = 0; i < output[f].Points.Length; i++)
            {
                var before = original[f].Points[i];
                var after = output[f].Points[i];
                if (!Finite(after) || Vector3.Distance(before, after) > brush.MaxMove + 1e-5f)
                    throw Invalid($"Movement of side {output[f].SideId}, vertex {i} exceeds maxMove={brush.MaxMove} or is nonfinite.");
                if (!float.IsFinite(output[f].Alpha[i]) || output[f].Alpha[i] is < 0 or > 255)
                    throw Invalid($"Alpha of side {output[f].SideId}, vertex {i} is outside 0..255 or nonfinite.");
                if (before != after || original[f].Alpha[i] != output[f].Alpha[i])
                    deltas.Add(new(output[f].SideId, i, before, after, original[f].Alpha[i], output[f].Alpha[i]));
            }
        return new(output, deltas, missed);
    }

    private static Dictionary<Vector3, HashSet<Vector3>> Neighbors(TerrainFace[] faces)
    {
        var result = new Dictionary<Vector3, HashSet<Vector3>>();
        foreach (var face in faces)
            for (int i = 0; i < face.Points.Length; i++)
            {
                var point = face.Points[i];
                if (!result.TryGetValue(point, out var adjacent)) result[point] = adjacent = [];
                int row = i / face.Size, col = i % face.Size;
                if (row > 0) adjacent.Add(face.Points[i - face.Size]);
                if (row + 1 < face.Size) adjacent.Add(face.Points[i + face.Size]);
                if (col > 0) adjacent.Add(face.Points[i - 1]);
                if (col + 1 < face.Size) adjacent.Add(face.Points[i + 1]);
            }
        return result;
    }

    private static Vector3 Average(HashSet<Vector3> points)
    {
        // Difference from a nearby origin avoids adding large world coordinates many times.
        var origin = points.First();
        var sum = Vector3.Zero;
        foreach (var point in points) sum += (point - origin) / points.Count;
        return origin + sum;
    }

    private static float Weight(Vector3 point, TerrainBrush brush, Vector3 axis)
    {
        var delta = point - brush.Center;
        float distance = (delta - axis * Vector3.Dot(delta, axis)).Length();
        if (distance > brush.Radius) return 0;
        float t = Math.Clamp(distance / brush.Radius, 0, 1), value = 1 - t;
        return brush.Strength * (brush.Falloff switch
        {
            "constant" => 1,
            "linear" => value,
            "gaussian" => (MathF.Exp(-4 * t * t) - MathF.Exp(-4)) / (1 - MathF.Exp(-4)),
            _ => value * value * (3 - 2 * value),
        });
    }

    private static Vector3[] ValidateTriangles(IReadOnlyList<Vector3> triangles)
    {
        if (triangles.Count == 0 || triangles.Count % 3 != 0 || triangles.Any(p => !Finite(p)))
            throw Invalid("Target must contain finite world coordinates, three vertices per triangle.");
        if (!Enumerable.Range(0, triangles.Count / 3).Any(i => Vector3.Cross(triangles[3 * i + 1] - triangles[3 * i], triangles[3 * i + 2] - triangles[3 * i]).LengthSquared() > 1e-16f))
            throw Invalid("Target contains no nondegenerate triangles.");
        return triangles.ToArray();
    }

    private static bool Border(int size, int i) => i / size == 0 || i / size == size - 1 || i % size == 0 || i % size == size - 1;
    private static bool Finite(Vector3 point) => float.IsFinite(point.X) && float.IsFinite(point.Y) && float.IsFinite(point.Z);
    private static Vector3 Direction(Vector3 value) => Finite(value) && float.IsFinite(value.Length()) && value.LengthSquared() > 1e-12f
        ? Vector3.Normalize(value) : throw Invalid("Direction must be finite and nonzero.");
    private static InvalidDataException Invalid(string message) => new(message);
}

/// <summary>A compact median-split BVH, built once per batch instead of scanning a prop for every terrain vertex.</summary>
internal sealed class TerrainTriangleIndex
{
    private sealed record Node(Vector3 Min, Vector3 Max, int Start, int Count, Node? Left = null, Node? Right = null);
    private readonly Vector3[] _triangles;
    private readonly int[] _order;
    private readonly Node _root;

    public TerrainTriangleIndex(Vector3[] triangles)
    {
        _triangles = triangles;
        _order = Enumerable.Range(0, triangles.Length / 3).ToArray();
        _root = Build(0, _order.Length);
    }

    private Node Build(int start, int count)
    {
        var min = new Vector3(float.PositiveInfinity);
        var max = new Vector3(float.NegativeInfinity);
        for (int i = start; i < start + count; i++)
            for (int k = 0; k < 3; k++)
                (min, max) = (Vector3.Min(min, _triangles[3 * _order[i] + k]), Vector3.Max(max, _triangles[3 * _order[i] + k]));
        if (count <= 12) return new(min, max, start, count);
        var extent = max - min;
        int axis = extent.X >= extent.Y && extent.X >= extent.Z ? 0 : extent.Y >= extent.Z ? 1 : 2;
        float Center(int triangle) => (_triangles[3 * triangle][axis] + _triangles[3 * triangle + 1][axis] + _triangles[3 * triangle + 2][axis]) / 3;
        Array.Sort(_order, start, count, Comparer<int>.Create((a, b) => Center(a).CompareTo(Center(b))));
        int half = count / 2;
        return new(min, max, start, count, Build(start, half), Build(start + half, count - half));
    }

    public float? Nearest(Vector3 origin, Vector3 direction, float maximum)
    {
        float best = maximum;
        bool hit = false;
        Visit(_root);
        return hit ? best : null;

        void Visit(Node node)
        {
            float low = 0, high = best;
            for (int axis = 0; axis < 3; axis++)
            {
                if (MathF.Abs(direction[axis]) < 1e-12f)
                {
                    if (origin[axis] < node.Min[axis] - 1e-5f || origin[axis] > node.Max[axis] + 1e-5f) return;
                    continue;
                }
                float a = (node.Min[axis] - origin[axis]) / direction[axis], b = (node.Max[axis] - origin[axis]) / direction[axis];
                low = MathF.Max(low, MathF.Min(a, b));
                high = MathF.Min(high, MathF.Max(a, b));
                if (low > high) return;
            }
            if (node.Left is not null)
            {
                Visit(node.Left);
                Visit(node.Right!);
                return;
            }
            for (int i = node.Start; i < node.Start + node.Count; i++)
            {
                int p = 3 * _order[i];
                var edge1 = _triangles[p + 1] - _triangles[p];
                var edge2 = _triangles[p + 2] - _triangles[p];
                var cross = Vector3.Cross(direction, edge2);
                float determinant = Vector3.Dot(edge1, cross);
                if (MathF.Abs(determinant) < 1e-9f) continue;
                float inverse = 1 / determinant;
                var from = origin - _triangles[p];
                float u = Vector3.Dot(from, cross) * inverse;
                var q = Vector3.Cross(from, edge1);
                float v = Vector3.Dot(direction, q) * inverse;
                if (u < -1e-6f || v < -1e-6f || u + v > 1.000001f) continue;
                float distance = Vector3.Dot(edge2, q) * inverse;
                if (distance < -1e-5f || distance > best) continue;
                best = MathF.Max(0, distance);
                hit = true;
            }
        }
    }
}
