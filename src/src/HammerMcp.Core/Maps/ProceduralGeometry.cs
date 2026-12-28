using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HammerMcp.Core.Maps;

public sealed record ProceduralReport(int Shapes, int Brushes, int Sides, BrushPoint Min, BrushPoint Max, int FirstId, int LastId);

public static class ProceduralGeometry
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 16,
    };

    /// <summary>Adds ordinary, closed, convex world brushes without changing any existing VMF text.</summary>
    public static (string Text, ProceduralReport Report) Generate(string text, string primitivesJson,
        int maxBrushes = 256, double coordinateLimit = 16384)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(primitivesJson);
        if (maxBrushes is < 1 or > 1024) throw new ArgumentOutOfRangeException(nameof(maxBrushes), "Use 1..1024 brushes.");
        if (!double.IsFinite(coordinateLimit) || coordinateLimit is < 1 or > 65536)
            throw new ArgumentOutOfRangeException(nameof(coordinateLimit), "Use a finite map coordinate limit in 1..65536; 16384 is the conservative Source 1 default.");
        if (primitivesJson.Length > 1_048_576) throw new ArgumentException("The shape request exceeds 1 MiB.", nameof(primitivesJson));
        Shape?[] shapes;
        try { shapes = JsonSerializer.Deserialize<Shape?[]>(primitivesJson, JsonOptions) ?? throw new ArgumentException("Supply a JSON shape array."); }
        catch (JsonException ex) { throw new ArgumentException("Invalid shape JSON: " + ex.Message, nameof(primitivesJson), ex); }
        if (shapes.Length is < 1 or > 64 || shapes.Any(s => s is null)) throw new ArgumentException("Supply 1..64 non-null shapes.", nameof(primitivesJson));
        var (insertAt, maximumId) = ProceduralVmf.Insertion(text);
        var brushes = new List<Brush>();
        foreach (var shape in shapes)
        {
            Build(shape!, brushes, maxBrushes, coordinateLimit);
            if (brushes.Sum(b => b.Faces.Length) > 16384) throw new ArgumentOutOfRangeException(nameof(primitivesJson), "The package exceeds 16384 sides.");
        }
        int sides = brushes.Sum(b => b.Faces.Length);
        if ((long)maximumId + brushes.Count + sides > int.MaxValue)
            throw new InvalidDataException("There are not enough available positive VMF IDs.");
        int id = maximumId;
        var output = new StringBuilder();
        var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        output.Append(newline);
        foreach (var brush in brushes)
        {
            output.Append("\tsolid").Append(newline).Append("\t{").Append(newline);
            Property(output, "id", (++id).ToString(CultureInfo.InvariantCulture), 2, newline);
            var validation = new List<VmfBrushFace>();
            foreach (var face in brush.Faces)
            {
                var plane = string.Join(" ", face.Points.Take(3).Select(p => "(" + p.Text + ")"));
                var normal = Normal(face.Points[0], face.Points[1], face.Points[2]);
                var material = normal.Z > 0.5 && brush.TopMaterial is not null ? brush.TopMaterial : brush.Material;
                int sideId = ++id;
                validation.Add(new(sideId, plane, material));
                var u = Math.Abs(normal.Z) > 0.999 ? new P(1, 0, 0) : P.Cross(new P(0, 0, 1), normal).Unit;
                var v = P.Cross(u, normal).Unit;
                output.Append("\t\tside").Append(newline).Append("\t\t{").Append(newline);
                Property(output, "id", sideId.ToString(CultureInfo.InvariantCulture), 3, newline);
                Property(output, "plane", plane, 3, newline);
                Property(output, "material", material, 3, newline);
                Property(output, "uaxis", "[" + u.Text + " 0] 0.25", 3, newline);
                Property(output, "vaxis", "[" + v.Text + " 0] 0.25", 3, newline);
                Property(output, "rotation", "0", 3, newline);
                Property(output, "lightmapscale", "16", 3, newline);
                Property(output, "smoothing_groups", "0", 3, newline);
                output.Append("\t\t}").Append(newline);
            }
            if (VmfBrushBounds.FromFaces(validation.ToArray()) is null)
                throw new ArgumentException("A generated brush failed the closed convex plane check; increase dimensions or reduce segmentation.");
            output.Append("\t}").Append(newline);
        }
        var points = brushes.SelectMany(b => b.Faces).SelectMany(f => f.Points).ToArray();
        var min = new BrushPoint((float)points.Min(p => p.X), (float)points.Min(p => p.Y), (float)points.Min(p => p.Z));
        var max = new BrushPoint((float)points.Max(p => p.X), (float)points.Max(p => p.Y), (float)points.Max(p => p.Z));
        return (text.Insert(insertAt, output.ToString()), new(shapes.Length, brushes.Count, sides, min, max, maximumId + 1, id));
    }

    private static void Build(Shape s, List<Brush> brushes, int budget, double limit)
    {
        var origin = Point(s.Origin, "origin");
        var size = Point(s.Size, "size");
        if (size.X < 0.125 || size.Y < 0.125 || size.Z < 0.125) throw new ArgumentException("size requires three dimensions of at least 0.125 units.");
        if (!double.IsFinite(s.Yaw)) throw new ArgumentException("yaw must be finite.");
        var material = Material(s.Material);
        var topMaterial = s.TopMaterial is null ? null : Material(s.TopMaterial);
        double radians = Math.IEEERemainder(s.Yaw, 360) * Math.PI / 180;
        double cos = Math.Cos(radians), sin = Math.Sin(radians);
        string kind = s.Kind?.ToLowerInvariant() ?? throw new ArgumentException("kind is required.");
        switch (kind)
        {
            case "box": Box(new(0, 0, 0), size); break;
            case "stairs":
                if (s.Steps is < 1 or > 256 || size.X / s.Steps < 0.125 || size.Z / s.Steps < 0.125)
                    throw new ArgumentException("stairs requires 1..256 steps and a run and rise of at least 0.125 per step.");
                for (int i = 0; i < s.Steps; i++) Box(new(i * size.X / s.Steps, 0, 0), new((i + 1) * size.X / s.Steps, size.Y, (i + 1) * size.Z / s.Steps));
                break;
            case "arch":
            case "tunnel":
            case "pipe":
                Ring();
                break;
            case "road": Road(); break;
            case "rock":
            case "cliff": Rock(); break;
            default: throw new ArgumentException("Unknown kind. Use box, stairs, arch, tunnel, road, pipe, rock or cliff.");
        }

        P World(P point) => new P(origin.X + point.X * cos - point.Y * sin, origin.Y + point.X * sin + point.Y * cos, origin.Z + point.Z).Rounded;

        void Add(IEnumerable<P[]> localFaces)
        {
            if (brushes.Count >= budget) throw new ArgumentOutOfRangeException(nameof(budget), "The package exceeds maxBrushes; no output was generated.");
            var faces = localFaces.Select(p => new Face(p.Select(World).ToArray())).ToArray();
            if (faces.Length is < 4 or > 128) throw new ArgumentException("A brush must have 4..128 faces.");
            var vertices = faces.SelectMany(f => f.Points).Distinct().ToArray();
            if (vertices.Any(p => Math.Abs(p.X) > limit || Math.Abs(p.Y) > limit || Math.Abs(p.Z) > limit))
                throw new ArgumentOutOfRangeException(nameof(limit), "A generated vertex exceeds coordinateLimit.");
            var center = vertices.Aggregate(new P(), (a, b) => a + b) / vertices.Length;
            foreach (var face in faces)
            {
                var n = Normal(face.Points[0], face.Points[1], face.Points[2]);
                if (P.Dot(n, center - face.Points[0]) > 0)
                {
                    Array.Reverse(face.Points);
                    n = -n;
                }
                if (vertices.Any(p => P.Dot(n, p - face.Points[0]) > 0.00001))
                    throw new ArgumentException("The shape contains a concave or nonplanar face; simplify its path or dimensions.");
            }
            brushes.Add(new(faces, material, topMaterial));
        }

        void Prism(P[] polygon, P extrusion)
        {
            var end = polygon.Select(p => p + extrusion).ToArray();
            var faces = new List<P[]> { polygon, end };
            for (int i = 0; i < polygon.Length; i++)
            {
                int j = (i + 1) % polygon.Length;
                faces.Add([polygon[i], polygon[j], end[j], end[i]]);
            }
            Add(faces);
        }

        void Box(P low, P high) => Prism([low, new(high.X, low.Y, low.Z), new(high.X, high.Y, low.Z), new(low.X, high.Y, low.Z)], new(0, 0, high.Z - low.Z));

        void Ring()
        {
            if (s.Segments is < 3 or > 64 || !double.IsFinite(s.Radius) || !double.IsFinite(s.InnerRadius) ||
                s.InnerRadius < 0.125 || s.Radius - s.InnerRadius < 0.125)
                throw new ArgumentException("Rings require 3..64 segments, innerRadius >= 0.125, and radius >= innerRadius + 0.125.");
            double sweep = kind == "arch" ? s.SweepAngle : 360;
            if (!double.IsFinite(sweep) || sweep is <= 0 or > 360 || sweep / s.Segments >= 180 || !double.IsFinite(s.StartAngle))
                throw new ArgumentException("Use a sweepAngle in (0,360] with less than 180 degrees per segment and a finite startAngle.");
            bool pipe = kind == "pipe";
            double depth = pipe ? size.Z : size.Y;
            if (s.CapEnds && (s.Thickness < 0.125 || !double.IsFinite(s.Thickness) || s.Thickness * 2 >= depth))
                throw new ArgumentException("Caps require finite thickness >= 0.125 and depth greater than twice thickness.");
            P Radial(double radius, double angle, double axis = 0) => pipe
                ? new(radius * Math.Cos(angle), radius * Math.Sin(angle), axis)
                : new(radius * Math.Cos(angle), axis, radius * Math.Sin(angle));
            var extrusion = pipe ? new P(0, 0, depth) : new P(0, depth, 0);
            double start = Math.IEEERemainder(s.StartAngle, 360) * Math.PI / 180;
            double Angle(int i) => i == s.Segments && sweep == 360 ? start : start + sweep * Math.PI / 180 * i / s.Segments;
            for (int i = 0; i < s.Segments; i++)
                Prism([Radial(s.Radius, Angle(i)), Radial(s.Radius, Angle(i + 1)), Radial(s.InnerRadius, Angle(i + 1)), Radial(s.InnerRadius, Angle(i))], extrusion);
            if (!s.CapEnds) return;
            if (sweep != 360) throw new ArgumentException("capEnds is supported for a full ring (pipe or tunnel), not an open arch.");
            for (int cap = 0; cap < 2; cap++)
            {
                var axis = cap == 0 ? 0 : depth - s.Thickness;
                Prism(Enumerable.Range(0, s.Segments).Select(i => Radial(s.Radius, Angle(i), axis)).ToArray(),
                    pipe ? new P(0, 0, s.Thickness) : new P(0, s.Thickness, 0));
            }
        }

        void Road()
        {
            if (s.Path is null || s.Path.Length is < 2 or > 128 || !double.IsFinite(s.Width) || !double.IsFinite(s.Thickness) || s.Width < 0.125 || s.Thickness < 0.125)
                throw new ArgumentException("road requires 2..128 path points, width >= 0.125 and thickness >= 0.125.");
            var path = s.Path.Select(p => Point(p, "path point")).ToArray();
            var normals = new P[path.Length - 1];
            for (int i = 0; i < normals.Length; i++)
            {
                var delta = path[i + 1] - path[i];
                double length = Math.Sqrt(delta.X * delta.X + delta.Y * delta.Y);
                if (length < 0.125) throw new ArgumentException("Road segments need at least 0.125 horizontal units; vertical or repeated points are invalid.");
                normals[i] = new(-delta.Y / length, delta.X / length, 0);
            }
            var left = new P[path.Length];
            var right = new P[path.Length];
            for (int i = 0; i < path.Length; i++)
            {
                P offset;
                if (i == 0) offset = normals[0] * (s.Width / 2);
                else if (i == path.Length - 1) offset = normals[^1] * (s.Width / 2);
                else
                {
                    var sum = normals[i - 1] + normals[i];
                    if (sum.Length < 0.5) throw new ArgumentException("Road turn exceeds the 4x miter limit; use a wider turn.");
                    var miter = sum.Unit;
                    offset = miter * (s.Width / (2 * P.Dot(miter, normals[i])));
                    if (offset.Length > 2 * s.Width) throw new ArgumentException("Road turn exceeds the 4x miter limit.");
                }
                left[i] = path[i] + offset;
                right[i] = path[i] - offset;
            }
            for (int i = 0; i < normals.Length; i++)
            {
                P[] quad = [left[i], right[i], right[i + 1], left[i + 1]];
                for (int j = 0; j < 4; j++)
                    if (P.Cross(quad[(j + 1) % 4] - quad[j], quad[(j + 2) % 4] - quad[(j + 1) % 4]).Z <= 0.00001)
                        throw new ArgumentException("Road width and miter overlap within a segment; reduce width or lengthen the path segment.");
                Prism([quad[0], quad[1], quad[2]], new(0, 0, -s.Thickness));
                Prism([quad[0], quad[2], quad[3]], new(0, 0, -s.Thickness));
            }
        }

        void Rock()
        {
            if (!double.IsFinite(s.Roughness) || s.Roughness is < 0 or > 0.4) throw new ArgumentException("roughness must be in 0..0.4.");
            var random = new Random(s.Seed);
            var points = new List<P>();
            for (int level = 0; level < 2; level++)
                for (int i = 0; i < 6; i++)
                {
                    double angle = 2 * Math.PI * i / 6 + level * 0.25;
                    double radius = 1 - s.Roughness * random.NextDouble();
                    points.Add(new(size.X * (0.5 + 0.5 * radius * Math.Cos(angle)), size.Y * (0.5 + 0.5 * radius * Math.Sin(angle)), size.Z * (level == 0 ? 0.15 : 0.85)));
                }
            points.Add(new(size.X * 0.5, size.Y * 0.5, 0));
            points.Add(new(size.X * 0.5, size.Y * 0.5, size.Z));
            var hull = new List<P[]>();
            var planes = new List<(P N, double D)>();
            for (int a = 0; a < points.Count; a++)
                for (int b = a + 1; b < points.Count; b++)
                    for (int c = b + 1; c < points.Count; c++)
                    {
                        var cross = P.Cross(points[a] - points[b], points[c] - points[b]);
                        if (cross.Length < 0.00000001) continue;
                        var n = cross.Unit;
                        double d = P.Dot(n, points[a]);
                        var distances = points.Select(p => P.Dot(n, p) - d).ToArray();
                        if (distances.Any(v => v > 0.00000001) && distances.Any(v => v < -0.00000001)) continue;
                        if (distances.Any(v => v > 0.00000001)) { n = -n; d = -d; }
                        if (planes.Any(p => P.Dot(p.N, n) > 1 - 1e-10 && Math.Abs(p.D - d) < 0.000001)) continue;
                        planes.Add((n, d));
                        hull.Add([points[a], points[b], points[c]]);
                    }
            Add(hull);
        }
    }

    private static P Point(double[]? values, string name)
    {
        if (values is null || values.Length != 3 || values.Any(v => !double.IsFinite(v))) throw new ArgumentException(name + " requires three finite numbers.");
        return new(values[0], values[1], values[2]);
    }

    private static P Normal(P a, P b, P c)
    {
        var cross = P.Cross(a - b, c - b);
        if (cross.Length < 1e-9 || !double.IsFinite(cross.Length)) throw new ArgumentException("A generated face is degenerate; increase dimensions or reduce segmentation.");
        return cross.Unit;
    }

    private static string Material(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 260 || value.Any(c => c == '"' || char.IsControl(c)))
            throw new ArgumentException("Materials require 1..260 characters with no quotes or control characters.");
        return value.Replace('\\', '/');
    }

    private static void Property(StringBuilder output, string key, string value, int tabs, string newline) =>
        output.Append('\t', tabs).Append('"').Append(key).Append("\" \"").Append(value).Append('"').Append(newline);

    private sealed record Face(P[] Points);
    private sealed record Brush(Face[] Faces, string Material, string? TopMaterial);

    private readonly record struct P(double X, double Y, double Z)
    {
        public double Length => Math.Sqrt(X * X + Y * Y + Z * Z);
        public P Unit => this / Length;
        public P Rounded => new(Math.Round(X, 9), Math.Round(Y, 9), Math.Round(Z, 9));
        public string Text => Number(X) + " " + Number(Y) + " " + Number(Z);
        private static string Number(double n) => (Math.Abs(n) < 0.0000000005 ? 0 : n).ToString("0.#########", CultureInfo.InvariantCulture);
        public static P operator +(P a, P b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
        public static P operator -(P a, P b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
        public static P operator -(P a) => new(-a.X, -a.Y, -a.Z);
        public static P operator *(P a, double s) => new(a.X * s, a.Y * s, a.Z * s);
        public static P operator /(P a, double s) => a * (1 / s);
        public static double Dot(P a, P b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
        public static P Cross(P a, P b) => new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
    }

    private sealed class Shape
    {
        public string? Kind { get; set; }
        public double[]? Origin { get; set; } = [0, 0, 0];
        public double[]? Size { get; set; } = [128, 128, 128];
        public double Yaw { get; set; }
        public string? Material { get; set; } = "TOOLS/TOOLSNODRAW";
        public string? TopMaterial { get; set; }
        public int Steps { get; set; } = 8;
        public int Segments { get; set; } = 12;
        public double Radius { get; set; } = 64;
        public double InnerRadius { get; set; } = 48;
        public double StartAngle { get; set; }
        public double SweepAngle { get; set; } = 180;
        public bool CapEnds { get; set; }
        public double[][]? Path { get; set; }
        public double Width { get; set; } = 128;
        public double Thickness { get; set; } = 16;
        public int Seed { get; set; } = 1;
        public double Roughness { get; set; } = 0.18;
    }
}
