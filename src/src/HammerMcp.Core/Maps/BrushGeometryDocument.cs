using System.Globalization;
using System.Text;

namespace HammerMcp.Core.Maps;

public static partial class BrushGeometry
{
    private sealed record Value(string Key, string Text, int Start, int Length);
    private sealed class Node(string name, int start, Node? parent)
    {
        public string Name { get; } = name;
        public int Start { get; } = start;
        public int Close { get; set; }
        public int End => Close + 1;
        public Node? Parent { get; } = parent;
        public List<Node> Children { get; } = [];
        public List<Value> Values { get; } = [];
        public Value Required(string key)
        {
            var matches = Values.Where(v => v.Key == key).ToArray();
            return matches.Length == 1 ? matches[0] : throw Invalid($"Expected exactly one {key} in {Name}.");
        }
        public IEnumerable<Node> Descendants() => Children.SelectMany(n => new[] { n }.Concat(n.Descendants()));
    }

    private sealed class Document
    {
        public string Text { get; }
        public Node Root { get; }
        public Node[] Solids { get; }
        private readonly Dictionary<int, Node[]> _solidsById;
        private readonly Dictionary<int, int> _sideIdCounts;
        private int _nextId;

        public Document(string text)
        {
            ArgumentNullException.ThrowIfNull(text);
            Text = text;
            Root = new Parser(text).Parse();
            var nodes = Root.Descendants().ToArray();
            Solids = nodes.Where(n => n.Name == "solid").ToArray();
            _solidsById = Ids(Solids).GroupBy(p => p.Id).ToDictionary(g => g.Key, g => g.Select(p => p.Node).Distinct().ToArray());
            _sideIdCounts = Ids(nodes.Where(n => n.Name == "side")).GroupBy(p => p.Id).ToDictionary(g => g.Key, g => g.Count());
            _nextId = nodes.SelectMany(n => n.Values).Where(v => v.Key == "id")
                .Select(v => int.TryParse(v.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : 0)
                .DefaultIfEmpty(0).Max();
        }

        public int AllocateId()
        {
            if (_nextId == int.MaxValue) throw Invalid("VMF has exhausted the positive ID range.");
            return ++_nextId;
        }

        public Brush Read(int id)
        {
            if (id <= 0) throw new ArgumentException("Brush IDs must be positive.");
            if (!_solidsById.TryGetValue(id, out var nodes) || nodes.Length != 1) throw new ArgumentException($"Brush {id} is missing or ambiguous.");
            var node = nodes[0];
            _ = Positive(node.Required("id"));
            if (node.Descendants().Any(n => n.Name == "dispinfo")) throw Invalid($"Brush {id} contains displacement data; use terrain tools.");
            var owner = node.Parent;
            while (owner is not null && owner.Name is not ("entity" or "world")) owner = owner.Parent;
            if (owner is null) throw Invalid("Brush has no world or entity owner.");
            var sides = node.Children.Where(n => n.Name == "side").Select(n =>
            {
                int sideId = Positive(n.Required("id"));
                return new FaceSource(sideId, n, ReadPlane(n.Required("plane").Text), n.Required("material").Text);
            }).ToArray();
            if (sides.Select(s => s.Id).Distinct().Count() != sides.Length) throw Invalid("Side IDs are ambiguous.");
            foreach (var side in sides)
                if (_sideIdCounts[side.Id] != 1)
                    throw Invalid($"Side ID {side.Id} is ambiguous in the VMF.");
            return new(id, owner.Name == "entity" ? Positive(owner.Required("id")) : null, node, owner, sides,
                Build(sides.Select(s => new ShapeFace(s.Plane, [], s)).ToArray()));
        }

        private static IEnumerable<(int Id, Node Node)> Ids(IEnumerable<Node> nodes) => nodes.SelectMany(n => n.Values
            .Where(v => v.Key == "id" && int.TryParse(v.Text, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            .Select(v => (int.Parse(v.Text, CultureInfo.InvariantCulture), n)));

        public string Patch(IReadOnlyList<Patch> patches) => Apply(Text, 0, Text.Length, patches);
        public string Side(ShapeFace face, int id, string? material = null)
        {
            var source = face.Source ?? throw Invalid("A generated face needs a source template.");
            var node = source.Node;
            var patches = new List<Patch>();
            Replace(patches, node.Required("id"), id.ToString(CultureInfo.InvariantCulture));
            if (!SamePlane(source.Plane, face.Plane))
            {
                Replace(patches, node.Required("plane"), PlaneText(face.Polygon));
                var u = Cross(Math.Abs(face.Plane.N.Z) < .9 ? new(0, 0, 1) : new(1, 0, 0), face.Plane.N);
                u /= u.Length;
                var v = Cross(face.Plane.N, u);
                if (node.Values.SingleOrDefault(x => x.Key == "uaxis") is { } ua) Replace(patches, ua, $"[{Coordinates(u)} 0] 0.25");
                if (node.Values.SingleOrDefault(x => x.Key == "vaxis") is { } va) Replace(patches, va, $"[{Coordinates(v)} 0] 0.25");
            }
            if (material is not null && material != source.Material) Replace(patches, node.Required("material"), material);
            UpdateVerticesPlus(patches, node, face.Polygon);
            return Apply(Text, node.Start, node.End, patches);
        }

        public string Solid(Brush template, int id, IReadOnlyList<(ShapeFace Face, int Id, string? Material)> faces)
        {
            var patches = new List<Patch>();
            Replace(patches, template.Node.Required("id"), id.ToString(CultureInfo.InvariantCulture));
            foreach (var side in template.Sides) patches.Add(new(side.Node.Start, side.Node.End - side.Node.Start, ""));
            string newline = Text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
            patches.Add(new(template.Node.Close, 0, string.Join(newline, faces.Select(f => Side(f.Face, f.Id, f.Material))) + newline));
            return Apply(Text, template.Node.Start, template.Node.End, patches);
        }
    }

    private sealed record FaceSource(int Id, Node Node, GPlane Plane, string Material);
    private sealed record Brush(int Id, int? EntityId, Node Node, Node Owner, FaceSource[] Sides, Shape Body);
    private sealed record Patch(int Start, int Length, string Text);

    private static void Replace(List<Patch> patches, Value value, string text)
    {
        if (value.Text != text) patches.Add(new(value.Start, value.Length, Quote(text)));
    }

    private static void UpdateVerticesPlus(List<Patch> patches, Node side, IReadOnlyList<P> polygon, IReadOnlyList<P>? original = null)
    {
        var blocks = side.Children.Where(n => n.Name == "vertices_plus").ToArray();
        if (blocks.Length == 0) return;
        if (blocks.Length != 1 || blocks[0].Children.Count != 0 || blocks[0].Values.Any(v => v.Key != "v"))
            throw Invalid("Unrecognized vertices_plus metadata; cannot update it safely.");
        var block = blocks[0];
        if (original is not null)
        {
            if (block.Values.Count != original.Count || original.Count != polygon.Count)
                throw Invalid("vertices_plus does not match the ordinary face polygon.");
            foreach (var value in block.Values)
            {
                var previous = Point(value.Text);
                int index = Enumerable.Range(0, original.Count).FirstOrDefault(i => Near(original[i], previous), -1);
                if (index < 0) throw Invalid("vertices_plus contains a corner outside the ordinary face polygon.");
                Replace(patches, value, Coordinates(polygon[index]));
            }
            return;
        }
        if (block.Values.Count == polygon.Count)
        {
            // Preserve original corner ordering when possible, while avoiding stale explicit Hammer++ vertices.
            var originals = block.Values.Select(v => Point(v.Text)).ToArray();
            if (originals.All(p => polygon.Any(q => Near(p, q)))) return;
        }
        patches.Add(new(block.Start, block.End - block.Start,
            "vertices_plus\n{\n" + string.Concat(polygon.Reverse().Select(p => "\"v\" " + Quote(Coordinates(p)) + "\n")) + "}"));
    }

    private static string Apply(string text, int start, int end, IReadOnlyList<Patch> patches)
    {
        var output = new StringBuilder();
        int at = start;
        foreach (var patch in patches.OrderBy(p => p.Start).ThenBy(p => p.Length))
        {
            if (patch.Start < at || patch.Start < start || patch.Start + patch.Length > end) throw Invalid("Overlapping VMF patches.");
            output.Append(text, at, patch.Start - at).Append(patch.Text);
            at = patch.Start + patch.Length;
        }
        return output.Append(text, at, end - at).ToString();
    }

    private static int Positive(Value value) => int.TryParse(value.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int id) && id > 0
        ? id : throw Invalid("VMF IDs must be positive integers.");
    private static string Quote(string value) => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
    private static InvalidOperationException Invalid(string message) => new(message);

    private sealed class Parser(string text)
    {
        private int _at;
        private sealed record Token(string Text, int Start, int Length, bool Quoted);
        public Node Parse()
        {
            var root = new Node("", 0, null) { Close = text.Length - 1 };
            Read(root, false, 0);
            if (root.Children.Count == 0) throw Invalid("VMF has no blocks.");
            return root;
        }
        private void Read(Node node, bool nested, int depth)
        {
            if (depth > 256) throw Invalid("VMF blocks are nested too deeply.");
            while (Next() is { } key)
            {
                if (key.Text == "}" && !key.Quoted)
                {
                    if (!nested) throw Invalid("Unexpected closing VMF brace.");
                    node.Close = key.Start;
                    return;
                }
                if (key.Text == "{" && !key.Quoted) throw Invalid("Missing VMF block name.");
                var next = Next() ?? throw Invalid("Incomplete VMF key or block.");
                if (next.Text == "{" && !next.Quoted)
                {
                    var child = new Node(key.Text, key.Start, node);
                    node.Children.Add(child);
                    Read(child, true, depth + 1);
                }
                else
                {
                    if (next.Text == "}" && !next.Quoted) throw Invalid("Missing VMF value.");
                    node.Values.Add(new(key.Text, next.Text, next.Start, next.Length));
                }
            }
            if (nested) throw Invalid("Unclosed VMF block.");
        }
        private Token? Next()
        {
            while (_at < text.Length)
            {
                if (char.IsWhiteSpace(text[_at]) || text[_at] == '\uFEFF') { _at++; continue; }
                if (_at + 1 < text.Length && text[_at] == '/' && text[_at + 1] == '/')
                {
                    while (_at < text.Length && text[_at] != '\n') _at++;
                    continue;
                }
                break;
            }
            if (_at == text.Length) return null;
            int start = _at;
            if (text[_at] is '{' or '}') return new(text[_at++].ToString(), start, 1, false);
            if (text[_at] != '"')
            {
                while (_at < text.Length && !char.IsWhiteSpace(text[_at]) && text[_at] is not ('{' or '}')) _at++;
                return new(text[start.._at], start, _at - start, false);
            }
            _at++;
            var result = new StringBuilder();
            while (_at < text.Length)
            {
                char c = text[_at++];
                if (c == '"') return new(result.ToString(), start, _at - start, true);
                if (c == '\\' && _at < text.Length && text[_at] is '\\' or '"') c = text[_at++];
                result.Append(c);
            }
            throw Invalid("Unclosed VMF string.");
        }
    }
}
