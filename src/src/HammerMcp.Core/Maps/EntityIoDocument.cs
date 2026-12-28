using System.Globalization;
using System.Text;

namespace HammerMcp.Core.Maps;

internal sealed class EntityIoNode(string name, string? value, int start, int end, int valueStart, int valueEnd, int close, List<EntityIoNode> children)
{
    public string Name { get; } = name;
    public string? Value { get; } = value;
    public int Start { get; } = start;
    public int End { get; } = end;
    public int ValueStart { get; } = valueStart;
    public int ValueEnd { get; } = valueEnd;
    public int Close { get; } = close;
    public List<EntityIoNode> Children { get; } = children;
    public bool Hidden { get; set; }
    public bool Is(string name) => Name.Equals(name, StringComparison.OrdinalIgnoreCase);
    public int Id
    {
        get
        {
            var ids = Children.Where(n => n.Is("id") && n.Value is not null).ToArray();
            if (ids.Length != 1 || !int.TryParse(ids[0].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int id) || id <= 0)
                throw new InvalidDataException("Each VMF object requires one positive 32-bit id.");
            return id;
        }
    }
    public IEnumerable<EntityIoNode> Descendants()
    {
        foreach (var node in Children) { yield return node; foreach (var nested in node.Descendants()) yield return nested; }
    }
}

/// <summary>Source spans allow editing selected fields without rewriting unknown blocks, comments or whitespace.</summary>
internal sealed class EntityIoDocument
{
    public required EntityIoNode Root { get; init; }
    public required IReadOnlyList<EntityIoNode> Entities { get; init; }

    public static EntityIoDocument Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length > 64 * 1024 * 1024 || text.Contains('\0')) throw new InvalidDataException("Expected a text VMF of at most 64 MiB.");
        var root = new Parser(text).Body("", 0, 0);
        var worlds = root.Children.Where(n => n.Is("world") && n.Value is null).ToArray();
        if (worlds.Length != 1 || worlds[0].Children.Count(n => n.Is("classname") && n.Value == "worldspawn") != 1)
            throw new InvalidDataException("Exactly one Source 1 worldspawn block is required.");
        var ids = new HashSet<int>();
        foreach (var node in root.Descendants().Where(n => n.Value is null && (n.Is("world") || n.Is("entity") || n.Is("solid") || n.Is("side") || n.Is("group"))))
            if (!ids.Add(node.Id)) throw new InvalidDataException($"Duplicate VMF object ID {node.Id}.");
        var entities = new List<EntityIoNode>();
        void Visit(EntityIoNode node, bool hidden)
        {
            foreach (var child in node.Children.Where(n => n.Value is null))
            {
                if (child.Is("entity")) { child.Hidden = hidden; entities.Add(child); }
                else if (child.Is("hidden")) Visit(child, true);
            }
        }
        Visit(root, false);
        return new() { Root = root, Entities = entities };
    }

    private sealed class Parser(string text)
    {
        private int _at;
        private int _tokens;
        public EntityIoNode Body(string name, int depth, int start)
        {
            if (depth > 64) throw new InvalidDataException("VMF nesting exceeds 64 levels.");
            var children = new List<EntityIoNode>();
            while (true)
            {
                var key = Next();
                if (key is null)
                {
                    if (depth != 0) throw new InvalidDataException("Truncated VMF block.");
                    return new(name, null, start, _at, 0, 0, _at, children);
                }
                if (!key.Value.Quoted && key.Value.Value == "}")
                {
                    if (depth == 0) throw new InvalidDataException("Unexpected VMF closing brace.");
                    return new(name, null, start, key.Value.End, 0, 0, key.Value.Start, children);
                }
                if (!key.Value.Quoted && key.Value.Value == "{") throw new InvalidDataException("VMF block name is missing.");
                var value = Next() ?? throw new InvalidDataException("Incomplete VMF field.");
                if (!value.Quoted && value.Value == "{") children.Add(Body(key.Value.Value, depth + 1, key.Value.Start));
                else
                {
                    if (depth == 0 || !key.Value.Quoted || !value.Quoted) throw new InvalidDataException("VMF scalar keys/values must be quoted inside a block.");
                    children.Add(new(key.Value.Value, value.Value, key.Value.Start, value.End, value.Start, value.End, -1, []));
                }
            }
        }
        private (string Value, bool Quoted, int Start, int End)? Next()
        {
            while (_at < text.Length)
            {
                if (char.IsWhiteSpace(text[_at]) || text[_at] == '\uFEFF') { _at++; continue; }
                if (text[_at] == '/' && _at + 1 < text.Length && text[_at + 1] == '/')
                { while (_at < text.Length && text[_at] != '\n') _at++; continue; }
                break;
            }
            if (_at == text.Length) return null;
            if (++_tokens > 4_000_000) throw new InvalidDataException("VMF token limit exceeded.");
            int start = _at;
            char first = text[_at++];
            if (first is '{' or '}') return (first.ToString(), false, start, _at);
            if (first != '"')
            {
                while (_at < text.Length && !char.IsWhiteSpace(text[_at]) && text[_at] is not '{' and not '}' and not '"') _at++;
                return (text[start.._at], false, start, _at);
            }
            var value = new StringBuilder();
            while (_at < text.Length)
            {
                char ch = text[_at++];
                if (ch is '\r' or '\n') throw new InvalidDataException("Newlines cannot occur inside quoted VMF fields.");
                if (ch == '"') return (value.ToString(), true, start, _at);
                if (ch == '\\' && _at < text.Length && text[_at] is '"' or '\\') ch = text[_at++];
                value.Append(ch);
            }
            throw new InvalidDataException("Unclosed quoted VMF field.");
        }
    }
}
