using System.Globalization;
using System.Numerics;
using System.Text;
using HammerMcp.Core.Assets;

namespace HammerMcp.Core.Maps;

public sealed record PlacementMesh(int Id, string Source, Vector3[] Triangles);
public sealed record PlacementFloating(int Id, string Source, string Status, float? Gap, int Samples, int UnsupportedSamples);
public sealed record PlacementProp(int Id, string Model, Vector3 Origin, float Yaw);
public sealed record PlacementGeneration(string Text, IReadOnlyList<int> BrushIds, IReadOnlyList<int> EntityIds,
    IReadOnlyList<PlacementProp> Placements);

/// <summary>Geometry proposals only. No method writes a file or changes the input document.</summary>
public static class PlacementGeometry
{
    /// <summary>VBSP also rejects $staticprop models carrying physics prop_data unless allowstatic explicitly permits them.</summary>
    public static void RequireStaticModel(ReadOnlySpan<byte> mdl)
    {
        if (mdl.Length < 320 || !mdl[..4].SequenceEqual("IDST"u8) ||
            System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(mdl[4..]) is < 44 or > 49 ||
            (System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(mdl[152..]) & 16) == 0)
            throw Invalid("prop_scatter requires a supported Source model with the $staticprop flag; no dynamic class substitution is performed.");
        int offset = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(mdl[312..]);
        int size = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(mdl[316..]);
        if (size == 0) return;
        if (size < 0 || size > 1_048_576 || offset < 320 || offset > mdl.Length || size > mdl.Length - offset)
            throw Invalid("Invalid MDL keyvalue range; static use cannot be verified.");
        var text = Encoding.Latin1.GetString(mdl.Slice(offset, size)).TrimEnd('\0');
        var tokens = new List<(char Kind, string Value)>();
        foreach (System.Text.RegularExpressions.Match match in System.Text.RegularExpressions.Regex.Matches(text,
            "//[^\\r\\n]*|\"(?:\\\\.|[^\"\\\\])*\"|[{}]|[^\\s{}\"]+"))
        {
            string value = match.Value;
            if (value.StartsWith("//", StringComparison.Ordinal)) continue;
            if (value[0] == '"') tokens.Add(('s', value[1..^1]));
            else if (value is "{" or "}") tokens.Add((value[0], ""));
            else tokens.Add(('s', value));
        }
        int at = 0, propData = 0;
        var permissions = new List<string>();
        Body(false, 0);
        if (propData != 0 && (propData != 1 || permissions.Count != 1 ||
            !int.TryParse(permissions[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int allowed) || allowed != 1))
            throw Invalid("Model prop_data requires a dynamic entity: prop_scatter refuses it unless prop_data explicitly sets allowstatic=1. Choose a static-compatible model; classes are never changed automatically.");

        void Body(bool insidePropData, int depth)
        {
            if (depth > 64) throw Invalid("MDL keyvalues are nested too deeply.");
            while (at < tokens.Count)
            {
                var key = tokens[at++];
                if (key.Kind == '}') { if (depth == 0) throw Invalid("Malformed MDL keyvalues."); return; }
                if (key.Kind != 's' || at == tokens.Count) throw Invalid("Malformed MDL keyvalues.");
                var value = tokens[at++];
                if (value.Kind == '{')
                {
                    bool data = key.Value.Equals("prop_data", StringComparison.OrdinalIgnoreCase);
                    if (data) propData++;
                    Body(data, depth + 1);
                }
                else if (value.Kind == 's')
                {
                    if (insidePropData && key.Value.Equals("allowstatic", StringComparison.OrdinalIgnoreCase)) permissions.Add(value.Value);
                }
                else throw Invalid("Malformed MDL keyvalues.");
            }
            if (depth != 0) throw Invalid("Unclosed MDL keyvalue block.");
        }
    }

    public static PlacementGeneration GenerateClips(string source, IReadOnlyList<Vector3[]> pointClouds, float padding = 0)
    {
        if (pointClouds.Count is < 1 or > 64 || !float.IsFinite(padding) || padding is < 0 or > 1024)
            throw Invalid("Supply 1..64 finite point clouds and padding 0..1024.");
        var scan = new DocumentScan(source);
        int next = scan.NextId;
        var generated = new List<int>();
        var text = new StringBuilder();
        foreach (var cloud in pointClouds)
        {
            if (cloud.Length < 3 || cloud.Any(p => !Finite(p))) throw Invalid("A clip needs at least three finite world points.");
            float low = cloud.Min(p => p.Z) - padding, high = cloud.Max(p => p.Z) + padding;
            var hull = Hull(cloud.Select(p => new Vector2(p.X, p.Y)).Distinct().ToArray());
            if (hull.Count < 3 || hull.Count > 64 || high - low < .01f) throw Invalid("Clip needs a nonzero XY area, height and at most 64 convex hull vertices.");
            var center = hull.Aggregate(Vector2.Zero, (a, b) => a + b / hull.Count);
            if (padding > 0) hull = hull.Select(p => p + Vector2.Normalize(p - center) * padding).ToList();
            int brush = Take(ref next); generated.Add(brush);
            text.Append("\nsolid\n{\n\"id\" \"").Append(brush).Append("\"\n");
            AddFace(new(hull[0], high), new(hull[1], high), new(hull[2], high));
            AddFace(new(hull[2], low), new(hull[1], low), new(hull[0], low));
            for (int i = 0; i < hull.Count; i++)
            {
                var a = hull[i]; var b = hull[(i + 1) % hull.Count];
                AddFace(new(a, low), new(b, low), new(b, high));
            }
            text.Append("}\n");
            void AddFace(Vector3 a, Vector3 b, Vector3 c)
            {
                // VMF plane points use (a-b)x(c-b), the reverse of the usual triangle normal.
                (b, c) = (c, b);
                text.Append("side\n{\n\"id\" \"").Append(Take(ref next)).Append("\"\n\"plane\" \"")
                    .Append('(').Append(V(a)).Append(") (").Append(V(b)).Append(") (").Append(V(c)).Append(")\"\n")
                    .Append("\"material\" \"TOOLS/TOOLSPLAYERCLIP\"\n\"uaxis\" \"[1 0 0 0] 0.25\"\n\"vaxis\" \"[0 -1 0 0] 0.25\"\n\"rotation\" \"0\"\n\"lightmapscale\" \"16\"\n\"smoothing_groups\" \"0\"\n}\n");
            }
        }
        string result = source.Insert(scan.WorldClose, text.ToString());
        Validate(result);
        var snapshot = VmfBrushSnapshot.Parse(new StringReader(result));
        foreach (int id in generated)
            if (snapshot.FindUnique(id) is not { } brush || ConvexSolid.FromBrush(brush) is null)
                throw Invalid("Generated clip did not form a verified convex solid.");
        return new(result, generated, [], []);
    }

    public static PlacementGeneration Scatter(string source, Vector3[] surfaceTriangles, string[] models, int count, int seed,
        float maxSlope = 45, float minDistance = 64, IReadOnlyDictionary<string, float>? modelBottoms = null)
    {
        Triangles(surfaceTriangles);
        if (models.Length is < 1 or > 128 || models.Any(m => !ModelPath(m)) || count is < 1 or > 1000 ||
            !float.IsFinite(maxSlope) || maxSlope is < 0 or > 89 || !float.IsFinite(minDistance) || minDistance < 0 ||
            modelBottoms?.Values.Any(v => !float.IsFinite(v)) == true)
            throw Invalid("Supply explicit models/*.mdl paths, count 1..1000, slope 0..89 and a finite nonnegative distance.");
        var scan = new DocumentScan(source);
        int next = scan.NextId;
        var candidates = new List<(int At, double Total)>(); double total = 0;
        float cosine = MathF.Cos(maxSlope * MathF.PI / 180);
        for (int i = 0; i < surfaceTriangles.Length; i += 3)
        {
            var normal = Vector3.Cross(surfaceTriangles[i + 1] - surfaceTriangles[i], surfaceTriangles[i + 2] - surfaceTriangles[i]);
            float length = normal.Length();
            if (length <= 1e-8f || normal.Z / length < cosine) continue;
            total += length / 2; candidates.Add((i, total));
        }
        if (candidates.Count == 0) throw Invalid("No upward surface satisfies the slope limit.");
        var existing = VmfEntities.Parse(new StringReader(source)).Where(e => e.ClassName.StartsWith("prop_", StringComparison.OrdinalIgnoreCase) && e.Origin is not null)
            .Select(e => e.Origin!.Value).ToList();
        var random = new Random(seed); var props = new List<PlacementProp>();
        for (int attempt = 0; attempt < Math.Min(1_000_000, count * 1000) && props.Count < count; attempt++)
        {
            double pick = random.NextDouble() * total;
            int left = 0, right = candidates.Count - 1;
            while (left < right) { int mid = (left + right) / 2; if (candidates[mid].Total < pick) left = mid + 1; else right = mid; }
            int i = candidates[left].At; float u = (float)Math.Sqrt(random.NextDouble()), v = (float)random.NextDouble();
            var point = (1 - u) * surfaceTriangles[i] + u * (1 - v) * surfaceTriangles[i + 1] + u * v * surfaceTriangles[i + 2];
            string model = models[random.Next(models.Length)];
            point.Z -= modelBottoms?.GetValueOrDefault(model) ?? 0;
            if (existing.Any(p => Vector3.Distance(p, point) < minDistance)) continue;
            props.Add(new(Take(ref next), model, point, (float)random.NextDouble() * 360)); existing.Add(point);
        }
        if (props.Count != count) throw Invalid($"Only {props.Count}/{count} placements fit the distance limit; no copy was produced.");
        var add = new StringBuilder();
        foreach (var prop in props) add.Append("\nentity\n{\n\"id\" \"").Append(prop.Id).Append("\"\n\"classname\" \"prop_static\"\n\"model\" \"")
            .Append(prop.Model.Replace('\\', '/')).Append("\"\n\"origin\" \"").Append(V(prop.Origin)).Append("\"\n\"angles\" \"0 ").Append(N(prop.Yaw)).Append(" 0\"\n\"solid\" \"6\"\n}\n");
        string result = source + add;
        Validate(result);
        return new(result, [], props.Select(p => p.Id).ToArray(), props);
    }

    public static IReadOnlyList<PlacementFloating> DetectFloating(Vector3[] surfaces, IReadOnlyList<PlacementMesh> props, float depth = 256, float tolerance = 1)
    {
        Triangles(surfaces);
        if (!float.IsFinite(depth) || depth <= 0 || !float.IsFinite(tolerance) || tolerance < 0 || tolerance > depth)
            throw Invalid("Depth must be positive; tolerance must be 0..depth.");
        var index = new TerrainTriangleIndex(surfaces); var result = new List<PlacementFloating>();
        foreach (var prop in props)
        {
            Triangles(prop.Triangles);
            float bottom = prop.Triangles.Min(p => p.Z);
            var samples = prop.Triangles.Where(p => p.Z <= bottom + .01f).Distinct().Take(512).ToArray();
            int misses = 0; float? gap = null;
            foreach (var point in samples)
            {
                float? found = index.Nearest(point, -Vector3.UnitZ, depth);
                if (found is null && index.Nearest(point, Vector3.UnitZ, MathF.Max(tolerance, .01f)) is { } above) found = -above;
                if (found is null) { misses++; continue; }
                gap = gap is null ? found : MathF.Min(gap.Value, found.Value);
            }
            string status = gap is null || misses > 0 ? "unknown" : gap > tolerance ? "floating" : gap < -tolerance ? "intersecting" : "supported";
            result.Add(new(prop.Id, prop.Source, status, gap, samples.Length, misses));
        }
        return result;
    }

    public static PlacementMesh LoadProp(VmfEntity entity, AssetResolver assets)
    {
        var kv = entity.KeyValues; string model = (kv.GetValueOrDefault("model") ?? "").Replace('\\', '/');
        if (!entity.ClassName.StartsWith("prop_", StringComparison.OrdinalIgnoreCase) || !ModelPath(model)) throw Invalid("Target must be a prop with a safe models/*.mdl path.");
        string stem = model[..^4];
        var mdl = assets.Read(model)?.Data ?? throw Invalid("Missing model: " + model);
        var vvd = assets.Read(stem + ".vvd")?.Data ?? throw Invalid("Missing VVD: " + model);
        var vtx = (assets.Read(stem + ".dx90.vtx") ?? assets.Read(stem + ".vtx"))?.Data ?? throw Invalid("Missing VTX: " + model);
        if (entity.Origin is not { } origin || VmfEntities.ParseVector(kv.GetValueOrDefault("angles") ?? "0 0 0") is not { } angles ||
            !float.TryParse(kv.GetValueOrDefault("uniformscale") ?? kv.GetValueOrDefault("modelscale") ?? "1", NumberStyles.Float, CultureInfo.InvariantCulture, out float scale) ||
            !int.TryParse(kv.GetValueOrDefault("body") ?? "0", NumberStyles.Integer, CultureInfo.InvariantCulture, out int body)) throw Invalid("Invalid prop transform or body.");
        return new(entity.Id, "LOD0 model mesh", StudioMesh.Read(mdl, vvd, vtx, StudioMesh.Transform(origin, angles, scale), body));
    }

    public static Vector3[] Box(Vector3 min, Vector3 max)
    {
        if (!Finite(min) || !Finite(max) || min.X >= max.X || min.Y >= max.Y || min.Z >= max.Z) throw Invalid("Fallback bounds need finite min<max on all axes.");
        Vector3[] p = [new(min.X, min.Y, min.Z), new(max.X, min.Y, min.Z), new(max.X, max.Y, min.Z), new(min.X, max.Y, min.Z), new(min.X, min.Y, max.Z), new(max.X, min.Y, max.Z), new(max.X, max.Y, max.Z), new(min.X, max.Y, max.Z)];
        int[] order = [0, 2, 1, 0, 3, 2, 4, 5, 6, 4, 6, 7, 0, 1, 5, 0, 5, 4, 1, 2, 6, 1, 6, 5, 2, 3, 7, 2, 7, 6, 3, 0, 4, 3, 4, 7];
        return order.Select(i => p[i]).ToArray();
    }

    public static void Validate(string source)
    {
        _ = new DocumentScan(source);
        _ = VmfBrushSnapshot.Parse(new StringReader(source));
        _ = VmfEntities.Parse(new StringReader(source));
    }
    private static List<Vector2> Hull(Vector2[] p)
    {
        Array.Sort(p, (a, b) => a.X != b.X ? a.X.CompareTo(b.X) : a.Y.CompareTo(b.Y));
        var result = new List<Vector2>();
        foreach (var point in p) { while (result.Count >= 2 && Cross(result[^1] - result[^2], point - result[^1]) <= 0) result.RemoveAt(result.Count - 1); result.Add(point); }
        int lower = result.Count;
        for (int i = p.Length - 2; i >= 0; i--) { while (result.Count > lower && Cross(result[^1] - result[^2], p[i] - result[^1]) <= 0) result.RemoveAt(result.Count - 1); result.Add(p[i]); }
        if (result.Count > 1) result.RemoveAt(result.Count - 1); return result;
    }
    private static float Cross(Vector2 a, Vector2 b) => a.X * b.Y - a.Y * b.X;
    private static bool Finite(Vector3 p) => float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z) && MathF.Max(MathF.Abs(p.X), MathF.Max(MathF.Abs(p.Y), MathF.Abs(p.Z))) <= 131072;
    private static void Triangles(Vector3[] p) { if (p.Length == 0 || p.Length % 3 != 0 || p.Any(v => !Finite(v))) throw Invalid("Supply finite triangle triples within Source map bounds."); }
    private static bool ModelPath(string m) => m.Replace('\\', '/').StartsWith("models/", StringComparison.OrdinalIgnoreCase) && m.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase) && !m.Any(c => c is '"' or '\r' or '\n' or ':' or '\0') && !m.Replace('\\', '/').Split('/').Any(s => s is "" or "." or "..");
    private static int Take(ref int next) => next < int.MaxValue ? next++ : throw Invalid("Map ID space exhausted.");
    private static string N(float x) => x.ToString("G9", CultureInfo.InvariantCulture);
    private static string V(Vector3 p) => $"{N(p.X)} {N(p.Y)} {N(p.Z)}";
    private static InvalidDataException Invalid(string s) => new(s);

    private sealed class DocumentScan
    {
        public int WorldClose { get; private set; } = -1;
        public int NextId { get; private set; } = 1;
        private readonly string _text; private int _at; private readonly List<string> _path = []; private readonly HashSet<int> _ids = [];
        public DocumentScan(string text) { _text = text; Body(); if (WorldClose < 0) throw Invalid("Exactly one world block is required."); }
        private void Body()
        {
            if (_path.Count > 128) throw Invalid("VMF nesting limit exceeded.");
            while (true)
            {
                var key = Next(); if (key.Kind == '\0') { if (_path.Count != 0) throw Invalid("Unclosed VMF block."); return; }
                if (key.Kind == '}') { if (_path.Count == 0) throw Invalid("Unexpected closing brace."); if (_path.Count == 1 && _path[0] == "world") { if (WorldClose >= 0) throw Invalid("Multiple world blocks."); WorldClose = key.Start; } return; }
                if (key.Kind != 's') throw Invalid("Missing VMF key."); var value = Next();
                if (value.Kind == '{') { _path.Add(key.Value.ToLowerInvariant()); Body(); _path.RemoveAt(_path.Count - 1); }
                else if (value.Kind == 's' && _path.Count > 0)
                {
                    if (key.Value.Equals("id", StringComparison.OrdinalIgnoreCase) && _path[^1] is "world" or "entity" or "solid" or "side" or "group")
                    {
                        if (!int.TryParse(value.Value, NumberStyles.None, CultureInfo.InvariantCulture, out int id) || id <= 0 || !_ids.Add(id)) throw Invalid("Invalid or duplicated VMF ID."); if (id == int.MaxValue) throw Invalid("Map ID space exhausted."); NextId = Math.Max(NextId, id + 1);
                    }
                }
                else throw Invalid("Missing VMF value.");
            }
        }
        private (char Kind, int Start, string Value) Next()
        {
            while (_at < _text.Length) { if (char.IsWhiteSpace(_text[_at]) || _at == 0 && _text[_at] == '\uFEFF') { _at++; continue; } if (_text[_at] == '/' && _at + 1 < _text.Length && _text[_at + 1] == '/') { while (_at < _text.Length && _text[_at] != '\n') _at++; continue; } break; }
            if (_at == _text.Length) return default; int start = _at; char c = _text[_at++]; if (c is '{' or '}') return (c, start, "");
            if (c == '"') { int at = _at; while (_at < _text.Length) { c = _text[_at++]; if (c == '"') return ('s', start, _text[at..(_at - 1)]); if (c == '\\' && _at < _text.Length && _text[_at] is '"' or '\\') _at++; } throw Invalid("Unterminated VMF string."); }
            while (_at < _text.Length && !char.IsWhiteSpace(_text[_at]) && _text[_at] is not ('{' or '}' or '"')) _at++; return ('s', start, _text[start.._at]);
        }
    }
}
