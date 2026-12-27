using System.Numerics;

namespace HammerMcp.Core.Maps;

public sealed record SceneTriangle(int SolidId, int SideId, int? EntityId, string Material,
    Vector3 A, Vector3 B, Vector3 C, bool Displacement = false)
{
    public SceneTexture? Texture { get; init; }
    public Vector3 UAxis { get; init; } = Vector3.UnitX;
    public Vector3 VAxis { get; init; } = -Vector3.UnitY;
    public float UOffset { get; init; }
    public float VOffset { get; init; }
    public float UScale { get; init; } = .25f;
    public float VScale { get; init; } = .25f;
}
public sealed record SceneLine(Vector3 A, Vector3 B, uint Color);
public sealed record SceneView(Vector3 Eye, Vector3 Target, int Width = 960, int Height = 640,
    float Fov = 75, float Near = 1, float Far = 65536)
{
    public Vector3? Up { get; init; }
    public Vector3? ClipMin { get; init; }
    public Vector3? ClipMax { get; init; }
    public int[] HighlightIds { get; init; } = [];
}
public sealed record ScenePixel(int SolidId, int SideId, int? EntityId, string Material, bool Displacement,
    Vector3 Position, Vector3 Normal, float Depth, float Distance, int TriangleIndex);
public sealed class SceneFrame
{
    public byte[] Png { get; }
    public uint[] Colors { get; }
    public int Width => View.Width;
    public int Height => View.Height;
    public SceneView View { get; }
    private readonly float[] _depth;
    private readonly int[] _ids;
    private readonly SceneTriangle[] _triangles;
    private readonly SceneBasis _camera;
    internal SceneFrame(SceneTriangle[] triangles, SceneView view, SceneBasis camera, uint[] colors, float[] depth, int[] ids)
    {
        (_triangles, View, _camera, Colors, _depth, _ids) = (triangles, view, camera, colors, depth, ids);
        Png = ScenePng.Encode(view.Width, view.Height, colors);
    }
    public ScenePixel? Pick(int x, int y)
    {
        if (x < 0 || y < 0 || x >= Width || y >= Height)
            throw new ArgumentOutOfRangeException(nameof(x), "Pixel coordinates must be inside the rendered image.");
        var index = y * Width + x;
        if (_ids[index] < 0) return null;
        var triangle = _triangles[_ids[index]];
        var position = _camera.World(x + .5f, y + .5f, _depth[index]);
        var normal = Vector3.Normalize(Vector3.Cross(triangle.B - triangle.A, triangle.C - triangle.A));
        return new(triangle.SolidId, triangle.SideId, triangle.EntityId, triangle.Material, triangle.Displacement,
            position, normal, _depth[index], Vector3.Distance(View.Eye, position), _ids[index]);
    }
}
internal sealed class SceneBasis
{
    public readonly SceneView View;
    public readonly Vector3 Forward, Right, Up;
    public readonly float Tangent, Aspect;
    public SceneBasis(SceneView view)
    {
        View = view;
        Forward = Vector3.Normalize(view.Target - view.Eye);
        var reference = view.Up ?? Vector3.UnitZ;
        if (!SceneRenderer.Finite(reference) || reference.LengthSquared() < 1e-10f) throw new ArgumentException("Camera up must be finite and nonzero.");
        var right = Vector3.Cross(Forward, reference);
        if (right.LengthSquared() < 1e-8f) right = Vector3.Cross(Forward, Vector3.UnitY);
        if (right.LengthSquared() < 1e-8f) right = Vector3.Cross(Forward, Vector3.UnitX);
        Right = Vector3.Normalize(right);
        Up = Vector3.Normalize(Vector3.Cross(Right, Forward));
        Tangent = MathF.Tan(view.Fov * MathF.PI / 360);
        Aspect = (float)view.Width / view.Height;
    }
    public Vector3 Project(Vector3 point)
    {
        var from = point - View.Eye;
        var z = Vector3.Dot(from, Forward);
        return new((Vector3.Dot(from, Right) / (z * Tangent) + 1) * View.Width / 2,
            (1 - Vector3.Dot(from, Up) * Aspect / (z * Tangent)) * View.Height / 2, z);
    }
    public Vector3 World(float x, float y, float z) => View.Eye + Forward * z +
        Right * ((2 * x / View.Width - 1) * z * Tangent) +
        Up * ((1 - 2 * y / View.Height) * z * Tangent / Aspect);
}
public static class SceneRenderer
{
    public static SceneFrame Render(IReadOnlyList<SceneTriangle> triangles, SceneView view,
        IReadOnlyList<SceneLine>? lines = null, CancellationToken cancellationToken = default)
    {
        if (view.Width is < 16 or > 2048 || view.Height is < 16 or > 2048 || (long)view.Width * view.Height > 2_100_000)
            throw new ArgumentOutOfRangeException(nameof(view), "Render dimensions must be 16..2048 with at most 2.1 million pixels.");
        if (!Finite(view.Eye) || !Finite(view.Target) || !float.IsFinite(Vector3.DistanceSquared(view.Eye, view.Target)) ||
            Vector3.DistanceSquared(view.Eye, view.Target) < 1e-8f ||
            !float.IsFinite(view.Fov) || view.Fov is <= 1 or >= 179 || !float.IsFinite(view.Near) || !float.IsFinite(view.Far) ||
            view.Near <= 0 || view.Far <= view.Near || view.Far > 262144)
            throw new ArgumentException("Camera requires finite distinct eye/target, horizontal FOV 1..179, and 0 < near < far <= 262144.");
        if (triangles.Count > 1_250_000) throw new ArgumentException("Scene exceeds the 1.25 million triangle limit.");
        if (view.ClipMin is { } min && !Finite(min) || view.ClipMax is { } max && !Finite(max) ||
            view.ClipMin is { } a && view.ClipMax is { } b && (a.X > b.X || a.Y > b.Y || a.Z > b.Z))
            throw new ArgumentException("Clip bounds must be finite and ordered.");
        var camera = new SceneBasis(view);
        var colors = Enumerable.Repeat(0x152330u, view.Width * view.Height).ToArray();
        var depth = Enumerable.Repeat(float.PositiveInfinity, colors.Length).ToArray();
        var ids = Enumerable.Repeat(-1, colors.Length).ToArray();
        var source = triangles.ToArray();
        var selected = view.HighlightIds.ToHashSet();
        var materialColors = new Dictionary<string, uint>(StringComparer.Ordinal);
        var planes = Planes(camera);
        var light = Vector3.Normalize(new Vector3(-.4f, -.6f, 1));
        // Clipping a convex triangle adds at most one vertex per plane. There
        // are at most twelve planes, including the optional world bounds.
        Span<Vector3> first = stackalloc Vector3[16];
        Span<Vector3> second = stackalloc Vector3[16];
        for (var index = 0; index < source.Length; index++)
        {
            if ((index & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            var triangle = source[index];
            if (!Finite(triangle.A) || !Finite(triangle.B) || !Finite(triangle.C)) throw new ArgumentException("Scene vertices must be finite.");
            bool outside = false, crossing = false;
            foreach (var plane in planes)
            {
                float da = Vector3.Dot(plane.Normal, triangle.A) + plane.Offset,
                    db = Vector3.Dot(plane.Normal, triangle.B) + plane.Offset,
                    dc = Vector3.Dot(plane.Normal, triangle.C) + plane.Offset;
                if (da < 0 && db < 0 && dc < 0) { outside = true; break; }
                crossing |= !(da >= 0 && db >= 0 && dc >= 0);
            }
            if (outside) continue;
            var normal = Vector3.Cross(triangle.B - triangle.A, triangle.C - triangle.A);
            if (normal.LengthSquared() < 1e-10f || !float.IsFinite(normal.LengthSquared()) || !Finite(normal)) continue;
            var polygon = first;
            var scratch = second;
            polygon[0] = triangle.A; polygon[1] = triangle.B; polygon[2] = triangle.C;
            int count = 3;
            if (crossing)
                foreach (var plane in planes)
                {
                    int clipped = Clip(polygon[..count], scratch, plane);
                    if (clipped < 0) continue;
                    var previous = polygon;
                    polygon = scratch;
                    scratch = previous;
                    count = clipped;
                    if (count < 3) break;
                }
            if (count < 3) continue;
            normal = Vector3.Normalize(normal);
            var faceNormal = Vector3.Dot(normal, view.Eye - triangle.A) < 0 ? -normal : normal;
            var shade = .28f + .72f * MathF.Max(0, Vector3.Dot(faceNormal, light));
            var highlighted = selected.Contains(triangle.SolidId) || selected.Contains(triangle.SideId) ||
                triangle.EntityId is { } entity && selected.Contains(entity);
            if (!materialColors.TryGetValue(triangle.Material, out var materialColor))
                materialColors[triangle.Material] = materialColor = MaterialColor(triangle.Material);
            for (var fan = 1; fan + 1 < count; fan++)
                DrawTriangle(camera.Project(polygon[0]), camera.Project(polygon[fan]), camera.Project(polygon[fan + 1]));

            void DrawTriangle(Vector3 p, Vector3 q, Vector3 r)
            {
                var area = Edge(p, q, r.X, r.Y);
                if (MathF.Abs(area) < 1e-7f || !float.IsFinite(area)) return;
                int x0 = Math.Clamp((int)MathF.Floor(MathF.Min(p.X, MathF.Min(q.X, r.X))), 0, view.Width - 1),
                    x1 = Math.Clamp((int)MathF.Ceiling(MathF.Max(p.X, MathF.Max(q.X, r.X))), 0, view.Width - 1),
                    y0 = Math.Clamp((int)MathF.Floor(MathF.Min(p.Y, MathF.Min(q.Y, r.Y))), 0, view.Height - 1),
                    y1 = Math.Clamp((int)MathF.Ceiling(MathF.Max(p.Y, MathF.Max(q.Y, r.Y))), 0, view.Height - 1);
                for (var y = y0; y <= y1; y++)
                    for (var x = x0; x <= x1; x++)
                    {
                        float u = Edge(q, r, x + .5f, y + .5f) / area,
                            v = Edge(r, p, x + .5f, y + .5f) / area, w = 1 - u - v;
                        if (u < -1e-5f || v < -1e-5f || w < -1e-5f) continue;
                        var z = 1 / (u / p.Z + v / q.Z + w / r.Z);
                        var pixel = y * view.Width + x;
                        if (!float.IsFinite(z) || z >= depth[pixel]) continue;
                        var color = materialColor;
                        if (triangle.Texture is { } texture)
                        {
                            var world = camera.World(x + .5f, y + .5f, z);
                            float tu = (Vector3.Dot(world, triangle.UAxis) / triangle.UScale + triangle.UOffset) / texture.SourceWidth,
                                tv = (Vector3.Dot(world, triangle.VAxis) / triangle.VScale + triangle.VOffset) / texture.SourceHeight;
                            var tx = Math.Clamp((int)((tu - MathF.Floor(tu)) * texture.Width), 0, texture.Width - 1);
                            var ty = Math.Clamp((int)((tv - MathF.Floor(tv)) * texture.Height), 0, texture.Height - 1);
                            color = texture.Rgb[ty * texture.Width + tx];
                        }
                        if (highlighted) color = Blend(color, 0xffc15au, .65f);
                        colors[pixel] = Scale(color, shade);
                        depth[pixel] = z;
                        ids[pixel] = index;
                    }
            }
        }
        if (lines is not null)
            foreach (var line in lines.Take(100000))
            {
                var start = line.A; var end = line.B;
                var visible = true;
                foreach (var plane in planes)
                {
                    var da = Vector3.Dot(plane.Normal, start) + plane.Offset;
                    var db = Vector3.Dot(plane.Normal, end) + plane.Offset;
                    if (da < 0 && db < 0) { visible = false; break; }
                    if (da < 0) start = Vector3.Lerp(start, end, da / (da - db));
                    else if (db < 0) end = Vector3.Lerp(start, end, da / (da - db));
                }
                if (!visible) continue;
                var p = camera.Project(start); var q = camera.Project(end);
                var steps = Math.Max(1, (int)MathF.Ceiling(MathF.Max(MathF.Abs(q.X - p.X), MathF.Abs(q.Y - p.Y))));
                for (var s = 0; s <= steps; s++)
                {
                    var t = (float)s / steps;
                    int x = (int)float.Lerp(p.X, q.X, t), y = (int)float.Lerp(p.Y, q.Y, t);
                    if (x < 0 || y < 0 || x >= view.Width || y >= view.Height) continue;
                    var z = 1 / float.Lerp(1 / p.Z, 1 / q.Z, t);
                    var pixel = y * view.Width + x;
                    if (z <= depth[pixel] + MathF.Max(.1f, z * .002f)) colors[pixel] = line.Color;
                }
            }
        cancellationToken.ThrowIfCancellationRequested();
        return new(source, view, camera, colors, depth, ids);
    }
    private readonly record struct Plane(Vector3 Normal, float Offset);
    private static Plane[] Planes(SceneBasis camera)
    {
        var v = camera.View;
        var normals = new List<(Vector3 N, float D)>
        {
            (camera.Forward, -Vector3.Dot(camera.Forward, v.Eye) - v.Near),
            (-camera.Forward, Vector3.Dot(camera.Forward, v.Eye) + v.Far),
        };
        foreach (var n in new[] { camera.Forward * camera.Tangent + camera.Right, camera.Forward * camera.Tangent - camera.Right,
                     camera.Forward * (camera.Tangent / camera.Aspect) + camera.Up, camera.Forward * (camera.Tangent / camera.Aspect) - camera.Up })
            normals.Add((n, -Vector3.Dot(n, v.Eye)));
        if (v.ClipMin is { } lo) { normals.Add((Vector3.UnitX, -lo.X)); normals.Add((Vector3.UnitY, -lo.Y)); normals.Add((Vector3.UnitZ, -lo.Z)); }
        if (v.ClipMax is { } hi) { normals.Add((-Vector3.UnitX, hi.X)); normals.Add((-Vector3.UnitY, hi.Y)); normals.Add((-Vector3.UnitZ, hi.Z)); }
        return normals.Select(p => new Plane(p.N, p.D)).ToArray();
    }
    // -1 preserves the input span when no vertex needs clipping. Fully
    // outside polygons return before generating any intersections.
    private static int Clip(ReadOnlySpan<Vector3> polygon, Span<Vector3> result, Plane plane)
    {
        bool inside = true, outside = true;
        foreach (var point in polygon)
        {
            var distance = Vector3.Dot(plane.Normal, point) + plane.Offset;
            inside &= distance >= 0;
            outside &= distance < 0;
        }
        if (inside) return -1;
        if (outside) return 0;
        int count = 0;
        var previous = polygon[^1]; var a = Vector3.Dot(plane.Normal, previous) + plane.Offset;
        foreach (var point in polygon)
        {
            var b = Vector3.Dot(plane.Normal, point) + plane.Offset;
            if (a < 0 != b < 0) result[count++] = Vector3.Lerp(previous, point, a / (a - b));
            if (b >= 0) result[count++] = point;
            (previous, a) = (point, b);
        }
        return count;
    }
    private static float Edge(Vector3 a, Vector3 b, float x, float y) => (x - a.X) * (b.Y - a.Y) - (y - a.Y) * (b.X - a.X);
    internal static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
    public static uint MaterialColor(string material)
    {
        uint hash = 2166136261;
        foreach (var c in material.ToUpperInvariant()) hash = unchecked((hash ^ c) * 16777619);
        return (uint)((80 + hash % 116) << 16 | (80 + (hash >> 8) % 116) << 8 | (80 + (hash >> 16) % 116));
    }
    private static uint Blend(uint a, uint b, float t) => (uint)((int)float.Lerp((a >> 16) & 255, (b >> 16) & 255, t) << 16 |
        (int)float.Lerp((a >> 8) & 255, (b >> 8) & 255, t) << 8 | (int)float.Lerp(a & 255, b & 255, t));
    private static uint Scale(uint color, float value) => (uint)((int)(((color >> 16) & 255) * value) << 16 |
        (int)(((color >> 8) & 255) * value) << 8 | (int)((color & 255) * value));
}
