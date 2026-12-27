using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using HammerMcp.Core.Maps;

namespace HammerMcp.Server;

/// <summary>Saved-data terrain previews. Does not use or change an editor, its camera or its selection.</summary>
[SupportedOSPlatform("windows")]
public static class TerrainPreview
{
    private static readonly Color Ink = Color.FromArgb(229, 239, 244);
    private static readonly Color Muted = Color.FromArgb(145, 169, 183);
    private static readonly Color Cyan = Color.FromArgb(74, 211, 217);
    private static readonly Color Coral = Color.FromArgb(255, 110, 108);
    private static readonly Color Amber = Color.FromArgb(255, 196, 94);

    /// <summary>Views: isometric/iso, perspective, top, front, side, alpha, seams. Size is total width, 640..4096.</summary>
    public static byte[] Render(IReadOnlyList<TerrainFace> before, IReadOnlyList<TerrainFace> after,
        string view, int size, IReadOnlyList<Vector3[]>? overlays = null)
    {
        view = (view ?? "isometric").ToLowerInvariant();
        if (view == "iso") view = "isometric";
        if (view is not ("isometric" or "perspective" or "top" or "front" or "side" or "alpha" or "seams"))
            throw new ArgumentException("View must be isometric, perspective, top, front, side, alpha or seams.", nameof(view));
        if (size is < 640 or > 4096) throw new ArgumentOutOfRangeException(nameof(size), "Preview width must be 640..4096 pixels.");
        Validate(before);
        Validate(after);
        var points = before.Concat(after).SelectMany(f => f.Points).ToArray();
        var min = points.Aggregate(Vector3.Min);
        var max = points.Aggregate(Vector3.Max);
        var camera = new Projection(min, max, view);
        var projected = points.Select(camera.Project).ToArray();
        float u0 = projected.Min(p => p.X), u1 = projected.Max(p => p.X), v0 = projected.Min(p => p.Y), v1 = projected.Max(p => p.Y);
        int height = (int)Math.Round(size * .64), margin = Math.Max(16, size / 40), gap = Math.Max(14, size / 80);
        int header = size / 13, footer = size / 15;
        int panelWidth = (size - 2 * margin - gap) / 2, panelHeight = height - header - footer - margin;
        var layout = new Layout(camera, panelWidth, panelHeight, u0, u1, v0, v1);
        var beforeSeams = TerrainSeams.Analyze(before);
        var afterSeams = TerrainSeams.Analyze(after);
        using var bitmap = new Bitmap(size, height, PixelFormat.Format32bppArgb);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        graphics.CompositingQuality = CompositingQuality.HighQuality;
        using (var background = new LinearGradientBrush(new Rectangle(0, 0, size, height), Color.FromArgb(9, 20, 30), Color.FromArgb(17, 35, 46), 40))
            graphics.FillRectangle(background, 0, 0, size, height);
        float unit = size / 1280f;
        using var titleFont = new Font("Segoe UI", 23 * unit, FontStyle.Bold, GraphicsUnit.Pixel);
        using var labelFont = new Font("Segoe UI", 12 * unit, FontStyle.Bold, GraphicsUnit.Pixel);
        using var bodyFont = new Font("Segoe UI", 12 * unit, FontStyle.Regular, GraphicsUnit.Pixel);
        using var smallFont = new Font("Segoe UI", 10 * unit, FontStyle.Regular, GraphicsUnit.Pixel);
        Text(graphics, "TERRAIN / CHANGE REVIEW", titleFont, Ink, margin, 17 * unit);
        Text(graphics, $"{view.ToUpperInvariant()}   ·   shared camera and scale   ·   world units (HU)", bodyFont, Muted, margin, 47 * unit);
        DrawPanel(before, beforeSeams, new(margin, header, panelWidth, panelHeight), "BEFORE", Muted);
        DrawPanel(after, afterSeams, new(margin + panelWidth + gap, header, panelWidth, panelHeight), "AFTER", Cyan);
        float footerY = header + panelHeight + 13 * unit;
        Text(graphics, $"XYZ bounds   {Format(min.X)} … {Format(max.X)}   /   {Format(min.Y)} … {Format(max.Y)}   /   {Format(min.Z)} … {Format(max.Z)}", smallFont, Muted, margin, footerY);
        if (view == "alpha")
        {
            int width = Math.Max(120, size / 7);
            var rectangle = new Rectangle(size - margin - width, (int)footerY, width, Math.Max(5, (int)(7 * unit)));
            using var ramp = new LinearGradientBrush(rectangle, AlphaColor(0), AlphaColor(255), 0f);
            graphics.FillRectangle(ramp, rectangle);
            Text(graphics, "ALPHA  0", smallFont, Muted, rectangle.Left, rectangle.Bottom + 3 * unit);
            Text(graphics, "255", smallFont, Muted, rectangle.Right - 22 * unit, rectangle.Bottom + 3 * unit);
        }
        else
        {
            float legendX = margin;
            Legend("XYZ seam gap", Coral);
            Legend("overlay / PLAYERCLIP", Amber);
            Text(graphics, "Geometry preview · saved triangle data · no baked lighting", smallFont, Muted,
                margin, height - 19 * unit);
            void Legend(string text, Color color)
            {
                using var pen = new Pen(color, Math.Max(1, 2 * unit));
                graphics.DrawLine(pen, legendX, footerY + 25 * unit, legendX + 18 * unit, footerY + 25 * unit);
                Text(graphics, text, smallFont, Muted, legendX + 24 * unit, footerY + 18 * unit);
                legendX += text.Length * 6 * unit + 48 * unit;
            }
        }
        using var output = new MemoryStream();
        bitmap.Save(output, ImageFormat.Png);
        return output.ToArray();

        void DrawPanel(IReadOnlyList<TerrainFace> faces, TerrainSeamAnalysis seams, Rectangle bounds, string heading, Color accent)
        {
            using var panelBackground = new LinearGradientBrush(bounds, Color.FromArgb(18, 35, 47), Color.FromArgb(12, 24, 35), 90);
            graphics.FillRectangle(panelBackground, bounds);
            using (var grid = new Pen(Color.FromArgb(16, 137, 171, 191)))
            {
                int step = Math.Max(20, (int)(42 * unit));
                for (int x = bounds.Left; x < bounds.Right; x += step) graphics.DrawLine(grid, x, bounds.Top, x, bounds.Bottom);
                for (int y = bounds.Top; y < bounds.Bottom; y += step) graphics.DrawLine(grid, bounds.Left, y, bounds.Right, y);
            }
            using var surface = Rasterize(faces, layout, view == "alpha", min.Z, max.Z);
            graphics.DrawImageUnscaled(surface, bounds.Location);
            var previousClip = graphics.Clip;
            graphics.SetClip(bounds);
            if (overlays is not null)
                foreach (var line in overlays)
                    DrawWorldLine(line, Amber, 1.6f * unit);
            DrawSeams(faces, seams);
            graphics.Clip = previousClip;
            previousClip.Dispose();
            using (var edge = new Pen(Color.FromArgb(58, 88, 106))) graphics.DrawRectangle(edge, bounds);
            using (var wash = new SolidBrush(Color.FromArgb(215, 12, 25, 36)))
                graphics.FillRectangle(wash, bounds.Left + 1, bounds.Top + 1, bounds.Width - 2, 67 * unit);
            using (var marker = new SolidBrush(accent)) graphics.FillRectangle(marker, bounds.Left + 16 * unit, bounds.Top + 15 * unit, 3 * unit, 15 * unit);
            Text(graphics, heading, labelFont, accent, bounds.Left + 27 * unit, bounds.Top + 14 * unit);
            int triangles = faces.Sum(f => 2 * (f.Size - 1) * (f.Size - 1));
            Text(graphics, $"{faces.Count:N0} faces  /  {triangles:N0} triangles  /  seam Δ {Format(seams.MaxGap)} HU", bodyFont,
                Muted, bounds.Left + 16 * unit, bounds.Top + 38 * unit);
            DrawAxes(bounds);
            if (view == "seams")
                Text(graphics, $"max components  X {Format(seams.Seams.Select(s => s.MaxXGap).DefaultIfEmpty().Max())}   Y {Format(seams.Seams.Select(s => s.MaxYGap).DefaultIfEmpty().Max())}   Z {Format(seams.Seams.Select(s => s.MaxZGap).DefaultIfEmpty().Max())}",
                    smallFont, Ink, bounds.Left + 16 * unit, bounds.Bottom - 26 * unit);

            void DrawWorldLine(IReadOnlyList<Vector3> world, Color color, float width)
            {
                if (world.Count < 2 || world.Any(p => !Finite(p))) return;
                var line = world.Select(p => layout.At(p)).Select(p => new PointF(bounds.X + p.X, bounds.Y + p.Y)).ToArray();
                using var pen = new Pen(color, Math.Max(1, width));
                graphics.DrawLines(pen, line);
            }

            void DrawSeams(IReadOnlyList<TerrainFace> selected, TerrainSeamAnalysis report)
            {
                var lookup = selected.ToDictionary(f => f.SideId);
                int labels = 0;
                foreach (var seam in report.Seams.OrderByDescending(s => s.MaxGap))
                {
                    if (seam.MaxGap < .001f) continue;
                    var a = lookup[seam.SideA];
                    var b = lookup[seam.SideB];
                    var edgeA = new List<Vector3>();
                    var edgeB = new List<Vector3>();
                    int steps = Math.Max(a.Size, b.Size) - 1;
                    Vector3 middle = default;
                    float largest = -1;
                    for (int k = 0; k <= steps; k++)
                    {
                        float t = (float)k / steps;
                        var pa = Sample(a, seam.EdgeA, seam.AStart + t * (seam.AEnd - seam.AStart));
                        var pb = Sample(b, seam.EdgeB, seam.BStart + t * (seam.BEnd - seam.BStart));
                        edgeA.Add(pa); edgeB.Add(pb);
                        float distance = Vector3.Distance(pa, pb);
                        if (distance > largest) { largest = distance; middle = (pa + pb) / 2; }
                        if (view == "seams" || k % 2 == 0) DrawWorldLine([pa, pb], Coral, 1.3f * unit);
                    }
                    DrawWorldLine(edgeA, Color.FromArgb(245, 113, 109), 1.6f * unit);
                    DrawWorldLine(edgeB, Color.FromArgb(245, 113, 109), 1.6f * unit);
                    if (labels++ >= 8) continue;
                    var spot = layout.At(middle);
                    string label = Format(seam.MaxGap) + " HU";
                    var textSize = graphics.MeasureString(label, smallFont);
                    var badge = new RectangleF(bounds.X + spot.X + 6 * unit, bounds.Y + spot.Y - textSize.Height - 5 * unit,
                        textSize.Width + 10 * unit, textSize.Height + 4 * unit);
                    using var badgeBackground = new SolidBrush(Color.FromArgb(230, 52, 24, 34));
                    graphics.FillRectangle(badgeBackground, badge);
                    Text(graphics, label, smallFont, Color.FromArgb(255, 172, 168), badge.X + 5 * unit, badge.Y + 1 * unit);
                }
            }

            void DrawAxes(Rectangle panel)
            {
                float x = panel.Right - 53 * unit, y = panel.Bottom - 40 * unit;
                foreach (var (axis, label, color) in new[] { (Vector3.UnitX, "X", Coral), (Vector3.UnitY, "Y", Cyan), (Vector3.UnitZ, "Z", Amber) })
                {
                    var projectedAxis = camera.Axis(axis);
                    if (projectedAxis.LengthSquared() < .001f) continue;
                    projectedAxis = Vector2.Normalize(projectedAxis) * 23 * unit;
                    using var pen = new Pen(color, Math.Max(1, 1.5f * unit));
                    graphics.DrawLine(pen, x, y, x + projectedAxis.X, y - projectedAxis.Y);
                    Text(graphics, label, smallFont, color, x + projectedAxis.X - 3 * unit, y - projectedAxis.Y - 12 * unit);
                }
            }
        }
    }

    /// <summary>True convex PLAYERCLIP edges near selected terrain. Coplanar triangulation diagonals are removed.</summary>
    public static IReadOnlyList<Vector3[]> BuildPlayerClipOverlays(string mapPath, IReadOnlyList<TerrainFace> faces, float padding = 128)
    {
        Validate(faces);
        if (!float.IsFinite(padding) || padding < 0) throw new ArgumentOutOfRangeException(nameof(padding));
        using var reader = File.OpenText(mapPath);
        var snapshot = VmfBrushSnapshot.Parse(reader);
        var ids = snapshot.Brushes.Where(b => b.Faces.Any(f => f.Material.Replace('\\', '/').EndsWith("/toolsplayerclip", StringComparison.OrdinalIgnoreCase)))
            .Select(b => b.Id).ToArray();
        if (ids.Length == 0) return [];
        var triangles = TerrainEdits.BuildTarget(mapPath, ids);
        var min = faces.SelectMany(f => f.Points).Aggregate(Vector3.Min) - new Vector3(padding);
        var max = faces.SelectMany(f => f.Points).Aggregate(Vector3.Max) + new Vector3(padding);
        var edges = new Dictionary<(VertexKey A, VertexKey B), Edge>();
        for (int t = 0; t < triangles.Length; t += 3)
        {
            var normal = Vector3.Cross(triangles[t + 1] - triangles[t], triangles[t + 2] - triangles[t]);
            if (normal.LengthSquared() < 1e-12f) continue;
            normal = Vector3.Normalize(normal);
            for (int k = 0; k < 3; k++)
            {
                var a = triangles[t + k]; var b = triangles[t + (k + 1) % 3];
                var low = Vector3.Min(a, b); var high = Vector3.Max(a, b);
                if (low.X > max.X || low.Y > max.Y || low.Z > max.Z || high.X < min.X || high.Y < min.Y || high.Z < min.Z) continue;
                var ka = Key(a); var kb = Key(b);
                if (Compare(ka, kb) > 0) (ka, kb) = (kb, ka);
                if (!edges.TryGetValue((ka, kb), out var old)) edges[(ka, kb)] = new(a, b, normal, 1, false);
                else edges[(ka, kb)] = old with { Count = old.Count + 1, Crease = old.Crease || MathF.Abs(Vector3.Dot(normal, old.Normal)) < .9999f };
            }
        }
        return edges.Values.Where(e => e.Count == 1 || e.Crease).Select(e => new[] { e.A, e.B }).ToArray();
    }

    private sealed record Edge(Vector3 A, Vector3 B, Vector3 Normal, int Count, bool Crease);
    private readonly record struct VertexKey(long X, long Y, long Z);
    private static VertexKey Key(Vector3 p) => new((long)Math.Round(p.X * 100d), (long)Math.Round(p.Y * 100d), (long)Math.Round(p.Z * 100d));
    private static int Compare(VertexKey a, VertexKey b) => a.X != b.X ? a.X.CompareTo(b.X) : a.Y != b.Y ? a.Y.CompareTo(b.Y) : a.Z.CompareTo(b.Z);

    private static Bitmap Rasterize(IReadOnlyList<TerrainFace> faces, Layout layout, bool alpha, float minZ, float maxZ)
    {
        int width = layout.Width, height = layout.Height;
        var pixels = new int[width * height];
        var depth = Enumerable.Repeat(float.NegativeInfinity, pixels.Length).ToArray();
        var edges = new List<(Vector3 A, Vector3 B)>();
        var light = Vector3.Normalize(new Vector3(-.25f, -.55f, .8f));
        foreach (var face in faces)
        {
            var projected = face.Points.Select(layout.At).ToArray();
            for (int row = 0; row + 1 < face.Size; row++)
                for (int col = 0; col + 1 < face.Size; col++)
                {
                    int a = row * face.Size + col, b = a + 1, c = a + face.Size, d = c + 1;
                    if (((row + col) & 1) == 0) { Triangle(a, b, d); Triangle(a, d, c); }
                    else { Triangle(a, b, c); Triangle(b, d, c); }
                }
            void Triangle(int ia, int ib, int ic)
            {
                var a = projected[ia]; var b = projected[ib]; var c = projected[ic];
                float area = Cross(b - a, c - a);
                if (MathF.Abs(area) < .001f) return;
                int x0 = Math.Clamp((int)MathF.Floor(MathF.Min(a.X, MathF.Min(b.X, c.X))), 0, width - 1);
                int x1 = Math.Clamp((int)MathF.Ceiling(MathF.Max(a.X, MathF.Max(b.X, c.X))), 0, width - 1);
                int y0 = Math.Clamp((int)MathF.Floor(MathF.Min(a.Y, MathF.Min(b.Y, c.Y))), 0, height - 1);
                int y1 = Math.Clamp((int)MathF.Ceiling(MathF.Max(a.Y, MathF.Max(b.Y, c.Y))), 0, height - 1);
                var normal = Vector3.Cross(face.Points[ib] - face.Points[ia], face.Points[ic] - face.Points[ia]);
                float shade = normal.LengthSquared() > 1e-12f ? .5f + .5f * MathF.Abs(Vector3.Dot(Vector3.Normalize(normal), light)) : .65f;
                for (int y = y0; y <= y1; y++)
                    for (int x = x0; x <= x1; x++)
                    {
                        var p = new Vector3(x + .5f, y + .5f, 0);
                        float wb = Cross(p - a, c - a) / area, wc = Cross(b - a, p - a) / area, wa = 1 - wb - wc;
                        if (wa < -1e-5f || wb < -1e-5f || wc < -1e-5f) continue;
                        float z = wa * a.Z + wb * b.Z + wc * c.Z;
                        int index = y * width + x;
                        if (z < depth[index]) continue;
                        depth[index] = z;
                        Color color;
                        if (alpha) color = AlphaColor(wa * face.Alpha[ia] + wb * face.Alpha[ib] + wc * face.Alpha[ic]);
                        else
                        {
                            float h = (wa * face.Points[ia].Z + wb * face.Points[ib].Z + wc * face.Points[ic].Z - minZ) / MathF.Max(1, maxZ - minZ);
                            color = Mix(Color.FromArgb(82, 133, 129), Color.FromArgb(189, 190, 143), h);
                        }
                        pixels[index] = Shade(color, alpha ? .95f : shade).ToArgb();
                    }
                edges.Add((a, b)); edges.Add((b, c)); edges.Add((c, a));
            }
        }
        foreach (var (a, b) in edges)
        {
            float length = Vector2.Distance(new(a.X, a.Y), new(b.X, b.Y));
            if (length < 2) continue;
            int steps = Math.Min(width + height, (int)MathF.Ceiling(length));
            for (int k = 0; k <= steps; k++)
            {
                var p = Vector3.Lerp(a, b, (float)k / steps);
                int x = (int)MathF.Round(p.X), y = (int)MathF.Round(p.Y);
                if (x < 0 || y < 0 || x >= width || y >= height) continue;
                int index = y * width + x;
                if (p.Z < depth[index] - layout.DepthTolerance || pixels[index] == 0) continue;
                pixels[index] = Mix(Color.FromArgb(pixels[index]), Color.FromArgb(20, 43, 48), .25f).ToArgb();
            }
        }
        var image = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        var locked = image.LockBits(new(0, 0, width, height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            for (int row = 0; row < height; row++) Marshal.Copy(pixels, row * width, locked.Scan0 + row * locked.Stride, width);
        }
        finally { image.UnlockBits(locked); }
        return image;
    }

    private sealed class Projection
    {
        private readonly Vector3 _center, _right, _up, _toward;
        private readonly bool _perspective;
        private readonly float _distance;
        public float Extent { get; }
        public Projection(Vector3 min, Vector3 max, string view)
        {
            _center = min + (max - min) / 2;
            Extent = MathF.Max(1, (max - min).Length());
            _perspective = view == "perspective";
            _distance = Extent * 2.5f;
            (_right, _up, _toward) = view switch
            {
                "top" or "alpha" or "seams" => (Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ),
                "front" => (Vector3.UnitX, Vector3.UnitZ, -Vector3.UnitY),
                "side" => (Vector3.UnitY, Vector3.UnitZ, Vector3.UnitX),
                _ => (Vector3.Normalize(new(1, 1, 0)), Vector3.Normalize(new(-1, 1, 2)), Vector3.Normalize(new(1, -1, 1))),
            };
        }
        public Vector3 Project(Vector3 point)
        {
            var p = point - _center;
            float depth = Vector3.Dot(p, _toward), factor = _perspective ? _distance / MathF.Max(_distance / 20, _distance - depth) : 1;
            return new(Vector3.Dot(p, _right) * factor, Vector3.Dot(p, _up) * factor, depth);
        }
        public Vector2 Axis(Vector3 axis) => new(Vector3.Dot(axis, _right), Vector3.Dot(axis, _up));
    }

    private sealed class Layout
    {
        private readonly Projection _projection;
        private readonly float _scale, _midX, _midY;
        public int Width { get; }
        public int Height { get; }
        public float DepthTolerance => _projection.Extent / Math.Max(Width, Height) * 2;
        public Layout(Projection projection, int width, int height, float u0, float u1, float v0, float v1)
        {
            (_projection, Width, Height) = (projection, width, height);
            _midX = (u0 + u1) / 2; _midY = (v0 + v1) / 2;
            _scale = MathF.Min((width - 52) / MathF.Max(1, u1 - u0), (height - 110) / MathF.Max(1, v1 - v0)) * .96f;
        }
        public Vector3 At(Vector3 point)
        {
            var p = _projection.Project(point);
            return new(Width / 2f + (p.X - _midX) * _scale, Height / 2f + 25 - (p.Y - _midY) * _scale, p.Z);
        }
    }

    private static Vector3 Sample(TerrainFace face, int edge, float t)
    {
        float at = Math.Clamp(t, 0, 1) * (face.Size - 1);
        int low = (int)MathF.Floor(at), high = Math.Min(face.Size - 1, low + 1);
        int Index(int i) => edge switch { 0 => i * face.Size, 1 => (face.Size - 1) * face.Size + i, 2 => (face.Size - 1 - i) * face.Size + face.Size - 1, _ => face.Size - 1 - i };
        return Vector3.Lerp(face.Points[Index(low)], face.Points[Index(high)], at - low);
    }
    private static Color AlphaColor(float alpha) => alpha < 127.5f
        ? Mix(Color.FromArgb(47, 91, 143), Color.FromArgb(86, 190, 185), alpha / 127.5f)
        : Mix(Color.FromArgb(86, 190, 185), Color.FromArgb(250, 195, 106), (alpha - 127.5f) / 127.5f);
    private static Color Shade(Color color, float factor) => Color.FromArgb((int)(color.R * factor), (int)(color.G * factor), (int)(color.B * factor));
    private static Color Mix(Color a, Color b, float t)
    {
        t = Math.Clamp(t, 0, 1);
        return Color.FromArgb((int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));
    }
    private static float Cross(Vector3 a, Vector3 b) => a.X * b.Y - a.Y * b.X;
    private static string Format(float value) => value.ToString(MathF.Abs(value) >= 10000 ? "0" : MathF.Abs(value) >= 10 ? "0.0" : "0.###", CultureInfo.InvariantCulture);
    private static void Text(Graphics g, string value, Font font, Color color, float x, float y)
    {
        using var brush = new SolidBrush(color);
        g.DrawString(value, font, brush, x, y);
    }
    private static bool Finite(Vector3 point) => float.IsFinite(point.X) && float.IsFinite(point.Y) && float.IsFinite(point.Z);
    private static void Validate(IReadOnlyList<TerrainFace> faces)
    {
        if (faces.Count == 0 || faces.Any(f => f.Power is < 2 or > 4 || f.Points.Length != f.Size * f.Size || f.Base.Length != f.Points.Length ||
            f.Alpha.Length != f.Points.Length || f.Points.Any(p => !Finite(p)) || f.Alpha.Any(a => !float.IsFinite(a))))
            throw new InvalidDataException("Preview requires valid nonempty terrain grids.");
    }
}
