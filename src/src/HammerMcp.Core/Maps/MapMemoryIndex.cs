using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Runtime.CompilerServices;

namespace HammerMcp.Core.Maps;

public sealed record MapMemoryObject(string Key, int Id, string Kind, int? ParentId, string ClassName,
    string? TargetName, string? Material, bool Hidden, float[]? Min, float[]? Max, string Digest)
{
    public int[] Visgroups { get; init; } = [];
    public bool Displacement { get; init; }
    public bool Clip { get; init; }
}
public sealed record MapMemoryScan(string Path, string Revision, long Length, DateTime WrittenUtc, IReadOnlyList<MapMemoryObject> Objects);
public static class MapMemoryIndex
{
    public const long MaxSourceBytes = 256L * 1024 * 1024;
    private static readonly HashSet<string> Kinds = ["world", "entity", "solid", "side", "group", "visgroup"];
    private static readonly ConditionalWeakTable<IReadOnlyList<MapMemoryObject>, SpatialTree> Spatial = new();

    public static MapMemoryScan Scan(string path)
    {
        var full = FullPath(path);
        var before = new FileInfo(full);
        var initialLength = before.Length;
        var initialWritten = before.LastWriteTimeUtc;
        byte[] bytes;
        using (var stream = Open(full))
        {
            bytes = new byte[checked((int)stream.Length)];
            stream.ReadExactly(bytes);
        }
        var revision = Convert.ToHexString(SHA256.HashData(bytes));
        string text;
        var offset = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? 3 : 0;
        if (bytes.AsSpan().Contains((byte)0)) throw new InvalidDataException("Expected UTF-8 or 8-bit text VMF.");
        try { text = new UTF8Encoding(false, true).GetString(bytes, offset, bytes.Length - offset); }
        catch (DecoderFallbackException) { text = Encoding.Latin1.GetString(bytes); }
        var nodes = new Parser(text).Read();
        var result = new List<MapMemoryObject>();
        IReadOnlyDictionary<int, TerrainFace>? terrain = null;
        if (text.Contains("dispinfo", StringComparison.Ordinal))
            try { terrain = TerrainDocument.Parse(text).Faces; }
            catch (Exception e) when (e is InvalidDataException or ArgumentException) { /* Index metadata even when terrain is malformed. */ }
        var bounds = new Dictionary<Node, (Vector3 Min, Vector3 Max)>();
        foreach (var solid in nodes.Where(n => n.Name == "solid"))
        {
            var sides = solid.Children.Where(n => n.Name == "side").ToArray();
            var faces = sides.Select(n => new VmfBrushFace(Id(n), n.Value("plane") ?? "", n.Value("material") ?? "")).ToArray();
            if (faces.Any(f => f.Plane.Length == 0)) continue;
            var brush = new VmfBrush(Id(solid), null, "", false, faces, default, default);
            ConvexSolid? body;
            try { body = ConvexSolid.FromBrush(brush); }
            catch (Exception e) when (e is InvalidDataException or ArgumentException) { body = null; }
            for (var i = 0; i < sides.Length; i++)
            {
                var side = sides[i];
                var points = terrain?.GetValueOrDefault(Id(side))?.Points ?? (body is null ? [] : body.Faces[i]);
                if (points.Length > 0) bounds[side] = (points.Aggregate(Vector3.Min), points.Aggregate(Vector3.Max));
            }
        }
        foreach (var node in nodes.AsEnumerable().Reverse())
        {
            if (!bounds.ContainsKey(node))
            {
                var children = node.Children.Where(bounds.ContainsKey).Select(n => bounds[n]).ToArray();
                if (children.Length > 0) bounds[node] = (children.Select(b => b.Min).Aggregate(Vector3.Min), children.Select(b => b.Max).Aggregate(Vector3.Max));
                else if (VmfEntities.ParseVector(node.Value("origin")) is { } origin && Finite(origin)) bounds[node] = (origin, origin);
            }
        }
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in nodes.Where(n => Kinds.Contains(n.Name) && Id(n) > 0))
        {
            if (result.Count >= 250_000) throw new InvalidDataException("VMF object index exceeds 250000 objects.");
            int id = Id(node);
            string key = $"{node.Name}:{id}";
            if (!keys.Add(key)) throw new InvalidDataException($"Ambiguous duplicate object {key}.");
            var parent = Ancestors(node).FirstOrDefault(n => Kinds.Contains(n.Name) && Id(n) > 0);
            var owner = new[] { node }.Concat(Ancestors(node)).FirstOrDefault(n => n.Name is "entity" or "world");
            bool displacement = node.Name == "side" ? node.Children.Any(c => c.Name == "dispinfo") : node.Children.Any(c => c.Name == "side" && c.Children.Any(d => d.Name == "dispinfo"));
            var groups = new[] { node }.Concat(Ancestors(node)).SelectMany(n => n.Children.Where(c => c.Name == "editor"))
                .SelectMany(n => n.Values.GetValueOrDefault("visgroupid") ?? []).Select(s => int.TryParse(s, out var g) ? g : 0).Where(i => i > 0).Distinct().ToArray();
            var material = node.Value("material");
            bool clip = (material?.Contains("clip", StringComparison.OrdinalIgnoreCase) ?? false) ||
                node.Children.Any(c => c.Name == "side" && (c.Value("material")?.Contains("clip", StringComparison.OrdinalIgnoreCase) ?? false));
            var hasBounds = bounds.TryGetValue(node, out var box);
            result.Add(new(key, id, node.Name, parent is null ? null : Id(parent), owner?.Value("classname") ?? "",
                node.Value("targetname"), material, Ancestors(node).Any(n => n.Name == "hidden"),
                hasBounds ? XYZ(box.Min) : null, hasBounds ? XYZ(box.Max) : null,
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.AsSpan(node.Start, node.End - node.Start).ToString()))))
            { Visgroups = groups, Displacement = displacement, Clip = clip });
        }
        var after = new FileInfo(full);
        if (initialLength != after.Length || initialWritten != after.LastWriteTimeUtc || Revision(full) != revision)
            throw new IOException("VMF changed while scanning; retry after the save finishes.");
        return new(full, revision, after.Length, after.LastWriteTimeUtc, result.AsReadOnly());
    }

    public static string Revision(string path)
    {
        using var stream = Open(FullPath(path));
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    internal static string FullPath(string path)
    {
        var full = Path.GetFullPath(path);
        if (!Path.GetExtension(full).Equals(".vmf", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("Expected a saved .vmf path.");
        return full;
    }
    private static FileStream Open(string path)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > MaxSourceBytes) { stream.Dispose(); throw new IOException("Map memory accepts VMFs up to 256 MiB."); }
        return stream;
    }

    public static IReadOnlyList<MapMemoryObject> Query(IReadOnlyList<MapMemoryObject> objects, Vector3? center = null,
        float radius = 512, float? minZ = null, float? maxZ = null, string? layer = null, int limit = 100, int? id = null, string? kind = null)
    {
        if (!float.IsFinite(radius) || radius < 0 || center is { } c && !Finite(c) ||
            minZ is { } lo && !float.IsFinite(lo) || maxZ is { } hi && !float.IsFinite(hi) || minZ > maxZ)
            throw new ArgumentException("Expected finite spatial coordinates and nonnegative radius.");
        if (limit is < 1 or > 1000) throw new ArgumentException("limit must be 1..1000.");
        int? visgroup = null;
        if (layer?.StartsWith("visgroup:", StringComparison.OrdinalIgnoreCase) == true)
            visgroup = int.TryParse(layer[9..], out var g) && g > 0 ? g : throw new ArgumentException("Expected visgroup:positive-id.");
        else if (layer is not null && !Kinds.Contains(layer) && layer is not ("clip" or "displacement"))
            throw new ArgumentException("Layer is an object kind, clip, displacement or visgroup:ID.");
        var candidates = center is { } position
            ? Spatial.GetValue(objects, list => new SpatialTree(list)).Find(position, radius).Order().Select(i => objects[i])
            : objects.AsEnumerable();
        return candidates.Where(o => (id is null || o.Id == id) && (kind is null || o.Kind == kind))
            .Where(o => layer is null || (visgroup is { } v ? o.Visgroups.Contains(v) :
                layer == "clip" ? o.Clip : layer == "displacement" ? o.Displacement : o.Kind == layer))
            .Where(o => minZ is null && maxZ is null || o.Min is not null && o.Max is not null &&
                (minZ is null || o.Max[2] >= minZ) && (maxZ is null || o.Min[2] <= maxZ))
            .Take(limit).ToArray();
    }

    private sealed class SpatialTree
    {
        private readonly record struct Item(int Index, Vector3 Min, Vector3 Max);
        private sealed record Branch(Vector3 Min, Vector3 Max, int Start, int Count, Branch? Left, Branch? Right);
        private readonly Item[] _items;
        private readonly Branch? _root;
        public SpatialTree(IReadOnlyList<MapMemoryObject> objects)
        {
            _items = objects.Select((o, i) => (o, i)).Where(x => x.o.Min is { Length: 3 } && x.o.Max is { Length: 3 })
                .Select(x => new Item(x.i, new(x.o.Min!), new(x.o.Max!))).ToArray();
            _root = _items.Length == 0 ? null : Build(0, _items.Length);
        }
        private Branch Build(int start, int count)
        {
            var min = _items[start].Min;
            var max = _items[start].Max;
            for (var i = start + 1; i < start + count; i++) { min = Vector3.Min(min, _items[i].Min); max = Vector3.Max(max, _items[i].Max); }
            if (count <= 16) return new(min, max, start, count, null, null);
            var span = max - min;
            int axis = span.X >= span.Y && span.X >= span.Z ? 0 : span.Y >= span.Z ? 1 : 2;
            Array.Sort(_items, start, count, Comparer<Item>.Create((a, b) => ((double)a.Min[axis] + a.Max[axis]).CompareTo((double)b.Min[axis] + b.Max[axis])));
            int half = count / 2;
            return new(min, max, start, count, Build(start, half), Build(start + half, count - half));
        }
        public IEnumerable<int> Find(Vector3 center, float radius) => _root is null ? [] : Walk(_root, center, (double)radius * radius);
        private IEnumerable<int> Walk(Branch branch, Vector3 center, double radiusSquared)
        {
            if (!Near(center, branch.Min, branch.Max, radiusSquared)) yield break;
            if (branch.Left is { } left && branch.Right is { } right)
            { foreach (var i in Walk(left, center, radiusSquared)) yield return i; foreach (var i in Walk(right, center, radiusSquared)) yield return i; }
            else for (var i = branch.Start; i < branch.Start + branch.Count; i++)
                if (Near(center, _items[i].Min, _items[i].Max, radiusSquared)) yield return _items[i].Index;
        }
        private static bool Near(Vector3 point, Vector3 min, Vector3 max, double radiusSquared)
        {
            var closest = Vector3.Clamp(point, min, max);
            double x = (double)point.X - closest.X, y = (double)point.Y - closest.Y, z = (double)point.Z - closest.Z;
            return x * x + y * y + z * z <= radiusSquared;
        }
    }

    private static IEnumerable<Node> Ancestors(Node n) { while (n.Parent is { } p) { yield return p; n = p; } }
    private static int Id(Node n) => int.TryParse(n.Value(n.Name == "visgroup" ? "visgroupid" : "id"), out var id) ? id : 0;
    private static float[] XYZ(Vector3 v) => [v.X, v.Y, v.Z];
    private static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
    private sealed class Node(string name, int start, Node? parent)
    {
        public string Name { get; } = name.ToLowerInvariant();
        public int Start { get; } = start;
        public int End { get; set; }
        public Node? Parent { get; } = parent;
        public List<Node> Children { get; } = [];
        public Dictionary<string, List<string>> Values { get; } = new(StringComparer.OrdinalIgnoreCase);
        public string? Value(string key) => Values.GetValueOrDefault(key)?.FirstOrDefault();
    }
    private sealed class Parser(string text)
    {
        private int _at;
        private readonly List<Node> _all = [];
        private static readonly HashSet<string> Fields = ["id", "visgroupid", "classname", "targetname", "material", "origin", "plane"];
        public List<Node> Read()
        {
            while (Next() is { } name) Body(name.Text, name.Start, null, 0);
            return _all;
        }
        private void Body(string name, int start, Node? parent, int depth)
        {
            if (depth > 64 || _all.Count >= 1_000_000) throw new InvalidDataException("VMF nesting or block limit exceeded.");
            if (Next()?.Text != "{") throw new InvalidDataException("Expected VMF block opening brace.");
            var node = new Node(name, start, parent);
            parent?.Children.Add(node);
            _all.Add(node);
            while (Next() is { } token)
            {
                if (token.Text == "}") { node.End = _at; return; }
                int saved = _at;
                var value = Next() ?? throw new InvalidDataException("Truncated VMF value.");
                if (value.Text == "{") { _at = saved; Body(token.Text, token.Start, node, depth + 1); }
                else if (value.Text is "}") throw new InvalidDataException("Missing VMF value.");
                else if (Fields.Contains(token.Text.ToLowerInvariant()))
                {
                    if (!node.Values.TryGetValue(token.Text, out var values)) node.Values[token.Text] = values = [];
                    values.Add(value.Text);
                }
            }
            throw new InvalidDataException("Unclosed VMF block.");
        }
        private (string Text, int Start)? Next()
        {
            while (_at < text.Length)
            {
                if (char.IsWhiteSpace(text[_at])) { _at++; continue; }
                if (text[_at] == '/' && _at + 1 < text.Length && text[_at + 1] == '/')
                { while (_at < text.Length && text[_at] != '\n') _at++; continue; }
                int start = _at;
                char c = text[_at++];
                if (c is '{' or '}') return (c.ToString(), start);
                if (c == '"')
                {
                    int from = _at;
                    while (_at < text.Length && text[_at] != '"') _at++;
                    if (_at == text.Length) throw new InvalidDataException("Unclosed VMF string.");
                    return (text[from.._at++], start);
                }
                while (_at < text.Length && !char.IsWhiteSpace(text[_at]) && text[_at] is not ('{' or '}' or '"')) _at++;
                return (text[start.._at], start);
            }
            return null;
        }
    }
}
