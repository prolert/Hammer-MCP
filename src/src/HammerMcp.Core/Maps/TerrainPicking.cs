using System.Numerics;

namespace HammerMcp.Core.Maps;

public sealed record TerrainVertexHit(int SideId, int BrushId, int Row, int Column, float[] Position,
    float[] Basis, float Alpha, float Distance);

public static class TerrainPicking
{
    public static TerrainVertexHit At(TerrainFace face, int index, float distance = 0)
    {
        if ((uint)index >= face.Points.Length) throw new ArgumentOutOfRangeException(nameof(index));
        var p = face.Points[index];
        var b = face.Base[index];
        return new(face.SideId, face.BrushId, index / face.Size, index % face.Size,
            [p.X, p.Y, p.Z], [b.X, b.Y, b.Z], face.Alpha[index], distance);
    }

    /// <summary>Do not silently choose a side when several tiles share a vertex.</summary>
    public static IReadOnlyList<TerrainVertexHit> Nearest(IEnumerable<TerrainFace> faces, Vector3 position, float tolerance)
    {
        if (!float.IsFinite(tolerance) || tolerance < 0 || !float.IsFinite(position.X) ||
            !float.IsFinite(position.Y) || !float.IsFinite(position.Z))
            throw new ArgumentException("Expected a finite position and a nonnegative tolerance.");
        const float epsilon = .0001f;
        float best = tolerance;
        var hits = new List<TerrainVertexHit>();
        foreach (var face in faces)
            for (int i = 0; i < face.Points.Length; ++i)
            {
                float distance = Vector3.Distance(position, face.Points[i]);
                if (!float.IsFinite(distance) || distance > tolerance || distance > best + epsilon) continue;
                if (distance < best - epsilon) hits.Clear();
                best = Math.Min(best, distance);
                hits.Add(At(face, i, distance));
            }
        return hits.Where(h => h.Distance <= best + epsilon)
            .OrderBy(h => h.Distance).ThenBy(h => h.SideId).ThenBy(h => h.Row).ThenBy(h => h.Column).ToArray();
    }
}
