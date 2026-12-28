using System.Numerics;

namespace HammerMcp.Core.Maps;

public sealed record ModelPickHit(int EntityId, string Model, float Distance, Vector3 Position, Vector3 Normal, int TriangleIndex);
public sealed record ModelPickResult(IReadOnlyList<ModelPickHit> Candidates, ModelPickHit? Hit, bool? Occluded, int[] CoincidentIds);

public static class ModelPicking
{
    public static ModelPickResult Cast(EditorProjection projection, float screenX, float screenY,
        IReadOnlyList<SceneTriangle> models, MapPicking.Hit? brush = null, bool occlusionChecked = false,
        float maxDistance = 32768, float tolerance = .03125f, int limit = 8)
    {
        ArgumentNullException.ThrowIfNull(projection);
        ArgumentNullException.ThrowIfNull(models);
        if (!float.IsFinite(maxDistance) || maxDistance is <= 0 or > 262144 || !float.IsFinite(tolerance) ||
            tolerance is < 0 or > 1 || limit is < 1 or > 32 || models.Count > 1_000_000)
            throw new ArgumentException("Use maxDistance (0,262144], tolerance 0..1, limit 1..32 and at most 1000000 triangles.");
        var origin = projection.Origin; var direction = projection.Ray(screenX, screenY);
        if (!ModelCollisionGeometry.Finite(origin)) throw new InvalidDataException("Captured camera origin exceeds Source map bounds.");
        if (brush != null && (!float.IsFinite(brush.Distance) || brush.Distance < 0 || brush.Distance > maxDistance))
            throw new ArgumentException("Brush intersection must be finite and inside the ray range.");
        var hits = new Dictionary<int, ModelPickHit>();
        for (int i = 0; i < models.Count; i++)
        {
            var triangle = models[i];
            if (triangle.EntityId is not > 0 || !ModelCollisionGeometry.Finite(triangle.A) ||
                !ModelCollisionGeometry.Finite(triangle.B) || !ModelCollisionGeometry.Finite(triangle.C))
                throw new InvalidDataException("Model triangles need an entity ID and finite world coordinates.");
            var edge1 = triangle.B - triangle.A; var edge2 = triangle.C - triangle.A;
            var cross = Vector3.Cross(direction, edge2); double det = Vector3.Dot(edge1, cross);
            if (Math.Abs(det) < 1e-9) continue;
            var from = origin - triangle.A; double u = Vector3.Dot(from, cross) / det;
            if (u < -1e-7 || u > 1 + 1e-7) continue;
            var q = Vector3.Cross(from, edge1); double v = Vector3.Dot(direction, q) / det;
            if (v < -1e-7 || u + v > 1 + 1e-7) continue;
            float distance = (float)(Vector3.Dot(edge2, q) / det);
            if (distance < .001f || distance > maxDistance ||
                hits.TryGetValue(triangle.EntityId.Value, out var previous) && previous.Distance <= distance) continue;
            var normal = Vector3.Normalize(Vector3.Cross(edge1, edge2));
            if (Vector3.Dot(normal, direction) > 0) normal = -normal;
            hits[triangle.EntityId.Value] = new(triangle.EntityId.Value, triangle.Material, distance,
                origin + direction * distance, normal, i);
        }
        var sorted = hits.Values.OrderBy(h => h.Distance).ThenBy(h => h.EntityId).ToArray();
        var nearest = sorted.FirstOrDefault();
        int[] coincident = nearest == null ? [] : sorted.Where(h => h.Distance - nearest.Distance <= tolerance)
            .Select(h => h.EntityId).Order().ToArray();
        bool? occluded = occlusionChecked ? nearest != null && brush != null && brush.Distance + tolerance < nearest.Distance : null;
        return new(sorted.Take(limit).ToArray(), occluded == true || coincident.Length > 1 ? null : nearest, occluded,
            coincident.Length > 1 ? coincident : []);
    }
}
