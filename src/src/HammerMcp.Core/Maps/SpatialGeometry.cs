using System.Numerics;

namespace HammerMcp.Core.Maps;

internal static class SpatialGeometry
{
    internal const float Epsilon = 1e-4f;
    internal readonly record struct Triangle(Vector3 A, Vector3 B, Vector3 C)
    {
        public Vector3 Min => Vector3.Min(A, Vector3.Min(B, C));
        public Vector3 Max => Vector3.Max(A, Vector3.Max(B, C));
    }

    internal static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
    internal static bool Overlaps(Vector3 a, Vector3 b, Vector3 c, Vector3 d) =>
        a.X <= d.X && b.X >= c.X && a.Y <= d.Y && b.Y >= c.Y && a.Z <= d.Z && b.Z >= c.Z;
    internal static float BoxDistanceSquared(Vector3 p, Vector3 min, Vector3 max) => Vector3.DistanceSquared(p, Vector3.Clamp(p, min, max));
    internal static float BoxDistance(Vector3 min, Vector3 max, Vector3 otherMin, Vector3 otherMax) =>
        Vector3.Max(Vector3.Zero, Vector3.Max(min - otherMax, otherMin - max)).Length();

    internal static bool RayBox(Vector3 origin, Vector3 direction, Vector3 min, Vector3 max, float distance)
    {
        double enter = 0, exit = distance;
        for (int i = 0; i < 3; i++)
        {
            if (direction[i] == 0)
            {
                if (origin[i] < min[i] - Epsilon || origin[i] > max[i] + Epsilon) return false;
                continue;
            }
            double a = ((double)min[i] - Epsilon - origin[i]) / direction[i];
            double b = ((double)max[i] + Epsilon - origin[i]) / direction[i];
            if (a > b) (a, b) = (b, a);
            enter = Math.Max(enter, a); exit = Math.Min(exit, b);
            if (enter > exit) return false;
        }
        return true;
    }

    internal static bool RayTriangle(Vector3 origin, Vector3 direction, Triangle t, out float distance, out Vector3 barycentric)
    {
        distance = 0; barycentric = default;
        var e1 = t.B - t.A; var e2 = t.C - t.A; var p = Vector3.Cross(direction, e2);
        float det = Vector3.Dot(e1, p);
        if (MathF.Abs(det) < 1e-7f) return false;
        float inverse = 1 / det; var from = origin - t.A;
        float u = Vector3.Dot(from, p) * inverse;
        if (u < -1e-5f || u > 1.00001f) return false;
        var q = Vector3.Cross(from, e1); float v = Vector3.Dot(direction, q) * inverse;
        if (v < -1e-5f || u + v > 1.00001f) return false;
        distance = Vector3.Dot(e2, q) * inverse; barycentric = new(1 - u - v, u, v);
        return true;
    }

    // Full triangle/AABB SAT: face normal, box axes and nine edge cross axes.
    internal static bool TriangleBox(Triangle triangle, Vector3 min, Vector3 max)
    {
        var center = (min + max) * .5f; var extent = (max - min) * .5f;
        var a = triangle.A - center; var b = triangle.B - center; var c = triangle.C - center;
        if (!Overlaps(Vector3.Min(a, Vector3.Min(b, c)), Vector3.Max(a, Vector3.Max(b, c)), -extent, extent)) return false;
        var e0 = b - a; var e1 = c - b; var e2 = a - c;
        if (Separated(Vector3.Cross(e0, e1))) return false;
        foreach (var edge in new[] { e0, e1, e2 })
            if (Separated(Vector3.Cross(edge, Vector3.UnitX)) || Separated(Vector3.Cross(edge, Vector3.UnitY)) || Separated(Vector3.Cross(edge, Vector3.UnitZ))) return false;
        return true;
        bool Separated(Vector3 axis)
        {
            var length = axis.Length(); if (length < 1e-9f) return false;
            float radius = Vector3.Dot(Vector3.Abs(axis), extent) + Epsilon * length;
            float x = Vector3.Dot(a, axis), y = Vector3.Dot(b, axis), z = Vector3.Dot(c, axis);
            return MathF.Min(x, MathF.Min(y, z)) > radius || MathF.Max(x, MathF.Max(y, z)) < -radius;
        }
    }

    // Closest point on a triangle, including its edges and vertices (Ericson regions).
    internal static float PointTriangleSquared(Vector3 p, Triangle t)
    {
        var ab = t.B - t.A; var ac = t.C - t.A; var ap = p - t.A;
        float d1 = Vector3.Dot(ab, ap), d2 = Vector3.Dot(ac, ap);
        if (d1 <= 0 && d2 <= 0) return ap.LengthSquared();
        var bp = p - t.B; float d3 = Vector3.Dot(ab, bp), d4 = Vector3.Dot(ac, bp);
        if (d3 >= 0 && d4 <= d3) return bp.LengthSquared();
        float vc = d1 * d4 - d3 * d2;
        if (vc <= 0 && d1 >= 0 && d3 <= 0) return Vector3.DistanceSquared(p, t.A + ab * (d1 / (d1 - d3)));
        var cp = p - t.C; float d5 = Vector3.Dot(ab, cp), d6 = Vector3.Dot(ac, cp);
        if (d6 >= 0 && d5 <= d6) return cp.LengthSquared();
        float vb = d5 * d2 - d1 * d6;
        if (vb <= 0 && d2 >= 0 && d6 <= 0) return Vector3.DistanceSquared(p, t.A + ac * (d2 / (d2 - d6)));
        float va = d3 * d6 - d5 * d4;
        if (va <= 0 && d4 - d3 >= 0 && d5 - d6 >= 0) return Vector3.DistanceSquared(p, t.B + (t.C - t.B) * ((d4 - d3) / ((d4 - d3) + (d5 - d6))));
        float denom = 1 / (va + vb + vc);
        return Vector3.DistanceSquared(p, t.A + ab * (vb * denom) + ac * (vc * denom));
    }

    internal static float TriangleDistanceSquared(Triangle a, Triangle b)
    {
        Vector3[] av = [a.A, a.B, a.C], bv = [b.A, b.B, b.C];
        float best = float.PositiveInfinity;
        for (int i = 0; i < 3; i++)
        {
            best = MathF.Min(best, MathF.Min(PointTriangleSquared(av[i], b), PointTriangleSquared(bv[i], a)));
            if (Crosses(av[i], av[(i + 1) % 3], b) || Crosses(bv[i], bv[(i + 1) % 3], a)) return 0;
            for (int j = 0; j < 3; j++) best = MathF.Min(best, SegmentDistanceSquared(av[i], av[(i + 1) % 3], bv[j], bv[(j + 1) % 3]));
        }
        return best;
        static bool Crosses(Vector3 p, Vector3 q, Triangle t)
        {
            float length = Vector3.Distance(p, q);
            return length > Epsilon && RayTriangle(p, (q - p) / length, t, out float d, out _) && d >= -Epsilon && d <= length + Epsilon;
        }
    }

    private static float SegmentDistanceSquared(Vector3 p, Vector3 q, Vector3 r, Vector3 u)
    {
        var d1 = q - p; var d2 = u - r; var delta = p - r;
        float a = Vector3.Dot(d1, d1), e = Vector3.Dot(d2, d2), f = Vector3.Dot(d2, delta), s, t;
        if (a <= 1e-12f && e <= 1e-12f) return delta.LengthSquared();
        if (a <= 1e-12f) { s = 0; t = Math.Clamp(f / e, 0, 1); }
        else
        {
            float c = Vector3.Dot(d1, delta);
            if (e <= 1e-12f) { t = 0; s = Math.Clamp(-c / a, 0, 1); }
            else
            {
                float b = Vector3.Dot(d1, d2), denom = a * e - b * b;
                s = denom > 0 ? Math.Clamp((b * f - c * e) / denom, 0, 1) : 0; t = (b * s + f) / e;
                if (t < 0) { t = 0; s = Math.Clamp(-c / a, 0, 1); } else if (t > 1) { t = 1; s = Math.Clamp((b - c) / a, 0, 1); }
            }
        }
        return Vector3.DistanceSquared(p + d1 * s, r + d2 * t);
    }
}
