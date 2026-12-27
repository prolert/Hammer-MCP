using System.Globalization;
using System.Numerics;
using System.Text;

namespace HammerMcp.Core.Maps;

/// <summary>Extract an isolated, unreferenced set of world brushes for Hammer's Copy / Paste Special.
/// Hammer will assign new IDs, so referenced sides and grouped solids must use the full copy.</summary>
public static class TerrainPatch
{
    /// <summary>Verify every pasted solid and side's nongeometry metadata against the requested section.
    /// Sides are associated by their world planes, so reordering or renumbering cannot hide a UV swap.
    /// Geometry/alpha grids must be verified separately with <see cref="Equivalent"/>.</summary>
    public static void VerifyMetadata(string wantedSection, string actualSection, IReadOnlyDictionary<int, int> brushIds)
    {
        if (brushIds.Count == 0 || brushIds.Any(p => p.Key <= 0 || p.Value <= 0) || brushIds.Values.Distinct().Count() != brushIds.Count)
            throw MetadataError("The brush ID mapping must be nonempty, positive and one-to-one.");
        var wanted = MetadataSolids(wantedSection);
        var actual = MetadataSolids(actualSection);
        if (!wanted.Keys.ToHashSet().SetEquals(brushIds.Keys) || !actual.Keys.ToHashSet().SetEquals(brushIds.Values))
            throw MetadataError("Sections must contain exactly the mapped solids.");
        foreach (var (oldId, newId) in brushIds)
        {
            var oldSolid = wanted[oldId];
            var newSolid = actual[newId];
            if (MetadataSignature(oldSolid, "solid") != MetadataSignature(newSolid, "solid"))
                throw MetadataError($"Solid metadata differs for brush {oldId} -> {newId}.");
            var oldSides = oldSolid.Children.Where(n => Is(n.Name, "side")).ToArray();
            var newSides = newSolid.Children.Where(n => Is(n.Name, "side")).ToArray();
            if (oldSides.Length == 0 || oldSides.Length != newSides.Length)
                throw MetadataError($"Side count differs for brush {oldId} -> {newId}.");
            var used = new HashSet<MetadataNode>();
            foreach (var side in oldSides)
            {
                var plane = MetadataPlane.Read(side);
                var matches = newSides.Where(candidate => plane.Matches(MetadataPlane.Read(candidate))).ToArray();
                if (matches.Length != 1 || !used.Add(matches[0]))
                    throw MetadataError($"Cannot uniquely associate side {MetadataId(side)} of brush {oldId} with the pasted solid.");
                VerifyOffsetNormals(side, matches[0]);
                if (MetadataSignature(side, "solid/side") != MetadataSignature(matches[0], "solid/side"))
                    throw MetadataError($"Side metadata differs for brush {oldId} -> {newId}, side {MetadataId(side)} -> {MetadataId(matches[0])}.");
            }
        }
    }

    public static void VerifyNewSideIds(IEnumerable<int> existing, IEnumerable<int> pasted)
    {
        var used = existing.ToHashSet();
        foreach (var id in pasted)
            if (id <= 0 || !used.Add(id)) throw new InvalidDataException($"Invalid or reused side ID {id} after paste.");
    }

    public static bool Equivalent(TerrainFace a, TerrainFace b, float tolerance = 0.02f)
    {
        if (a.Power != b.Power || !StringComparer.OrdinalIgnoreCase.Equals(a.Material, b.Material) ||
            a.Points.Length != b.Points.Length || a.Base.Length != b.Base.Length ||
            a.Alpha.Length != b.Alpha.Length || a.Points.Length != a.Alpha.Length || a.Base.Length != a.Points.Length)
            return false;
        for (int i = 0; i < a.Points.Length; i++)
            if (!(Vector3.Distance(a.Points[i], b.Points[i]) <= tolerance &&
                  Vector3.Distance(a.Base[i], b.Base[i]) <= tolerance &&
                  Math.Abs(a.Alpha[i] - b.Alpha[i]) <= 0.01f))
                return false;
        return true;
    }

    public static string Section(string text, int[] brushIds, int[] faceIds, int? allowedVisgroupId = null)
    {
        if (allowedVisgroupId is <= 0) throw new InvalidDataException("Allowed visgroup ID must be positive.");
        var want = brushIds.ToHashSet();
        var sides = faceIds.ToHashSet();
        if (want.Count is 0 or > 64 || sides.Count == 0)
            throw new InvalidDataException("Live replacement requires 1–64 terrain brushes.");
        var blocks = new Stack<string>();
        var taken = new HashSet<int>();
        var result = new StringBuilder("versioninfo\n{\n\"editorversion\" \"400\"\n\"mapversion\" \"1\"\n\"formatversion\" \"100\"\n}\nworld\n{\n\"id\" \"1\"\n\"classname\" \"worldspawn\"\n");
        string pending = "";
        int start = -1, index = 0, pendingAt = 0, memberships = 0;
        bool include = false, bound = false;
        foreach (var raw in text.AsSpan().EnumerateLines())
        {
            var line = raw.Trim();
            var pos = index;
            index += raw.Length;
            if (index < text.Length && text[index] == '\r') index++;
            if (index < text.Length && text[index] == '\n') index++;
            if (line.IsEmpty || line.StartsWith("//")) continue;
            if (line.SequenceEqual("{"))
            {
                if (pending == "solid" && blocks.Count == 1 && blocks.Peek() == "world")
                {
                    start = pendingAt;
                    bound = include = false;
                    memberships = 0;
                }
                blocks.Push(pending);
                pending = "";
            }
            else if (line.SequenceEqual("}"))
            {
                if (!blocks.TryPop(out var closing)) throw new InvalidDataException("Malformed VMF.");
                if (closing != "solid" || start < 0 || blocks.Count != 1) continue;
                if (include)
                {
                    if (bound) throw new InvalidDataException("Brush belongs to a group or visgroup. Use the full copy.");
                    result.Append(text, start, index - start).AppendLine();
                }
                start = -1;
            }
            else if (line[0] != '"')
            {
                pending = line.ToString();
                pendingAt = pos;
            }
            else if (line.StartsWith("\"id\"") && start >= 0 && blocks.Count == 2)
            {
                if (VmfEntities.TryKeyValue(line.ToString(), out _, out var value) &&
                    int.TryParse(value, out var id) && want.Contains(id))
                {
                    if (!taken.Add(id)) throw new InvalidDataException("Duplicate brush ID.");
                    include = true;
                }
            }
            else if (start >= 0 && (line.StartsWith("\"groupid\"", StringComparison.OrdinalIgnoreCase) ||
                                     line.StartsWith("\"visgroupid\"", StringComparison.OrdinalIgnoreCase)) &&
                     VmfEntities.TryKeyValue(line.ToString(), out var membershipKey, out var membershipValue) &&
                     (Is(membershipKey, "groupid") || Is(membershipKey, "visgroupid")))
            {
                if (Is(membershipKey, "groupid") || ++memberships > 1 || allowedVisgroupId is null ||
                    blocks.Count != 3 || !Is(blocks.Peek(), "editor") ||
                    !int.TryParse(membershipValue, NumberStyles.None, CultureInfo.InvariantCulture, out int visgroup) || visgroup != allowedVisgroupId)
                    bound = true;
            }
            else if ((line.StartsWith("\"side\"", StringComparison.OrdinalIgnoreCase) ||
                      line.StartsWith("\"sides\"", StringComparison.OrdinalIgnoreCase)) &&
                     VmfEntities.TryKeyValue(line.ToString(), out _, out var references) &&
                     references.Split([' ', ',', '\t'], StringSplitOptions.RemoveEmptyEntries)
                         .Any(s => int.TryParse(s, out int side) && sides.Contains(side)))
                throw new InvalidDataException("An entity references a replaced face. Use the full copy to retain IDs.");
        }
        if (blocks.Count != 0 || !taken.SetEquals(want))
            throw new InvalidDataException("Only distinct visible world solids can be replaced live.");
        return result.AppendLine("}").ToString();
    }

    /// <summary>Find one uniquely named manual visgroup shared by all requested visible world solids.
    /// A streaming scanner retains only memberships and manual definitions, not the terrain rows.</summary>
    public static (int Id, string Name)? SharedVisgroup(string text, int[] brushIds)
    {
        var wanted = brushIds.ToHashSet();
        if (wanted.Count is 0 or > 64 || wanted.Count != brushIds.Length || wanted.Any(id => id <= 0))
            throw new InvalidDataException("Select 1–64 distinct positive brush IDs.");
        var taken = new HashSet<int>();
        var memberships = new List<int?>();
        var groups = new List<ManualVisgroup>();
        var definitions = new Stack<ManualVisgroup>();
        MembershipSolid? solid = null;
        var scanner = new SectionScanner(text);
        scanner.Scan((path, key, value) =>
        {
            var name = scanner.Content(key);
            var data = scanner.Content(value);
            if (solid is not null)
            {
                if (path.Count == solid.Depth && name.Equals("id", StringComparison.OrdinalIgnoreCase)) solid.Ids.Add(Positive(data));
                if (name.Equals("groupid", StringComparison.OrdinalIgnoreCase)) solid.Grouped = true;
                if (name.Equals("visgroupid", StringComparison.OrdinalIgnoreCase))
                {
                    solid.Visgroups.Add(Positive(data));
                    solid.UnknownMembership |= path.Count != solid.Depth + 1 || path[^1] != "editor";
                }
                if (path.Count == solid.Depth + 1 && path[^1] == "editor" &&
                    (name.Equals("visgroupshown", StringComparison.OrdinalIgnoreCase) || name.Equals("visgroupautoshown", StringComparison.OrdinalIgnoreCase)) &&
                    !data.SequenceEqual("1")) solid.Hidden = true;
            }
            if (definitions.TryPeek(out var definition) && path.Count == definition.Depth)
            {
                if (name.Equals("name", StringComparison.OrdinalIgnoreCase)) definition.Names.Add(data.ToString());
                if (name.Equals("visgroupid", StringComparison.OrdinalIgnoreCase)) definition.Ids.Add(Positive(data));
            }
        }, (path, opening) =>
        {
            if (opening)
            {
                if (path[^1] == "solid" && OwnerPath(path))
                    solid = new MembershipSolid(path.Count) { Hidden = path.Count != 2 || path[0] != "world" };
                if (path[^1] == "visgroup" && path[0] == "visgroups" && path.Skip(1).All(p => p == "visgroup"))
                    definitions.Push(new(path.Count));
                return;
            }
            if (solid is not null && path.Count == solid.Depth)
            {
                if (solid.Ids.Any(wanted.Contains))
                {
                    if (solid.Ids.Count != 1 || !taken.Add(solid.Ids[0])) throw new InvalidDataException("Duplicate target brush ID.");
                    if (solid.Hidden || solid.Grouped || solid.UnknownMembership)
                        throw new InvalidDataException("Live visgroup editing requires visible, ungrouped world brushes with editor membership only.");
                    if (solid.Visgroups.Count > 1 || solid.Visgroups.Any(id => id <= 0))
                        throw new InvalidDataException("Each target must have at most one valid manual visgroup membership.");
                    memberships.Add(solid.Visgroups.Count == 0 ? null : solid.Visgroups[0]);
                }
                solid = null;
            }
            if (definitions.TryPeek(out var current) && current.Depth == path.Count) groups.Add(definitions.Pop());
        });
        if (!taken.SetEquals(wanted)) throw new InvalidDataException("Only distinct visible world solids can be edited live.");
        var shared = memberships.Distinct().ToArray();
        if (shared.Length != 1) throw new InvalidDataException("Targets have mixed manual visgroup memberships.");
        if (shared[0] is not { } id) return null;
        var matches = groups.Where(g => g.Ids.Contains(id)).ToArray();
        if (matches.Length != 1 || matches[0].Ids.Count != 1 || matches[0].Names.Count != 1 || string.IsNullOrWhiteSpace(matches[0].Names[0]))
            throw new InvalidDataException("The shared manual visgroup must have one valid, named definition.");
        string groupName = matches[0].Names[0];
        if (groups.SelectMany(g => g.Names).Count(name => StringComparer.OrdinalIgnoreCase.Equals(name.Trim(), groupName.Trim())) != 1)
            throw new InvalidDataException("The manual visgroup name is ambiguous (case-insensitive duplicate).");
        return (id, groupName);

        static int Positive(ReadOnlySpan<char> value) => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int id) && id > 0 ? id : -1;
        static bool OwnerPath(IReadOnlyList<string> path)
        {
            var owner = path.Take(path.Count - 1).Where(p => p != "hidden").ToArray();
            return owner.Length == 1 && owner[0] is "world" or "entity";
        }
    }

    /// <summary>Remove only direct world/solid/editor visgroup membership from an already validated TEMP section.
    /// Every other byte is preserved, including unknown similarly named metadata.</summary>
    public static string UngroupedSection(string section)
    {
        var removals = new List<(int Start, int End)>();
        var scanner = new SectionScanner(section);
        scanner.Scan((path, key, value) =>
        {
            if (path.Count != 3 || path[0] != "world" || path[1] != "solid" || path[2] != "editor" ||
                !scanner.Content(key).Equals("visgroupid", StringComparison.OrdinalIgnoreCase)) return;
            int start = key.Start, end = value.End;
            int lineStart = start == 0 ? 0 : section.LastIndexOf('\n', start - 1) + 1;
            int newline = section.IndexOf('\n', end);
            int lineEnd = newline < 0 ? section.Length : newline;
            if (section.AsSpan(lineStart, start - lineStart).Trim().IsEmpty && section.AsSpan(end, lineEnd - end).Trim().IsEmpty)
                (start, end) = (lineStart, newline < 0 ? lineEnd : newline + 1);
            removals.Add((start, end));
        });
        var result = new StringBuilder(section.Length);
        int at = 0;
        foreach (var removal in removals)
        {
            result.Append(section, at, removal.Start - at);
            at = removal.End;
        }
        return result.Append(section, at, section.Length - at).ToString();
    }

    private sealed class MembershipSolid(int depth)
    {
        public int Depth { get; } = depth;
        public List<int> Ids { get; } = [];
        public List<int> Visgroups { get; } = [];
        public bool Hidden { get; set; }
        public bool Grouped { get; set; }
        public bool UnknownMembership { get; set; }
    }
    private sealed class ManualVisgroup(int depth)
    {
        public int Depth { get; } = depth;
        public List<int> Ids { get; } = [];
        public List<string> Names { get; } = [];
    }

    private readonly record struct SectionToken(char Kind, int Start, int Content, int Length, int End);
    private sealed class SectionScanner(string text)
    {
        private int _at;
        private readonly List<string> _path = [];
        public ReadOnlySpan<char> Content(SectionToken token) => text.AsSpan(token.Content, token.Length);
        public void Scan(Action<IReadOnlyList<string>, SectionToken, SectionToken> values,
            Action<IReadOnlyList<string>, bool>? blocks = null) => Body(values, blocks);
        private void Body(Action<IReadOnlyList<string>, SectionToken, SectionToken> values,
            Action<IReadOnlyList<string>, bool>? blocks)
        {
            if (_path.Count > 128) throw new InvalidDataException("VMF nesting is too deep.");
            while (true)
            {
                var key = Next();
                if (key.Kind == '\0')
                {
                    if (_path.Count != 0) throw new InvalidDataException("Unclosed VMF block.");
                    return;
                }
                if (key.Kind == '}')
                {
                    if (_path.Count == 0) throw new InvalidDataException("Unexpected closing VMF brace.");
                    return;
                }
                if (key.Kind != 's') throw new InvalidDataException("Missing VMF key or block name.");
                var value = Next();
                if (value.Kind == '{')
                {
                    _path.Add(Content(key).ToString().ToLowerInvariant());
                    blocks?.Invoke(_path, true);
                    Body(values, blocks);
                    blocks?.Invoke(_path, false);
                    _path.RemoveAt(_path.Count - 1);
                }
                else if (value.Kind == 's' && _path.Count != 0) values(_path, key, value);
                else throw new InvalidDataException("Missing VMF value or block body.");
            }
        }
        private SectionToken Next()
        {
            while (_at < text.Length)
            {
                if (char.IsWhiteSpace(text[_at]) || _at == 0 && text[_at] == '\uFEFF') { _at++; continue; }
                if (text[_at] == '/' && _at + 1 < text.Length && text[_at + 1] == '/')
                {
                    while (_at < text.Length && text[_at] != '\n') _at++;
                    continue;
                }
                break;
            }
            if (_at == text.Length) return default;
            int start = _at;
            char character = text[_at++];
            if (character is '{' or '}') return new(character, start, start, 1, _at);
            if (character == '"')
            {
                int content = _at;
                while (_at < text.Length)
                {
                    character = text[_at++];
                    if (character == '"') return new('s', start, content, _at - content - 1, _at);
                    if (character == '\\' && _at < text.Length && text[_at] is '"' or '\\') _at++;
                }
                throw new InvalidDataException("Unterminated quoted VMF value.");
            }
            while (_at < text.Length && !char.IsWhiteSpace(text[_at]) && text[_at] is not ('{' or '}' or '"')) _at++;
            return new('s', start, start, _at - start, _at);
        }
    }

    private static Dictionary<int, MetadataNode> MetadataSolids(string text)
    {
        var root = new MetadataReader(text).Read();
        var worlds = root.Children.Where(n => Is(n.Name, "world")).ToArray();
        if (worlds.Length != 1) throw MetadataError("Expected exactly one world block.");
        var solids = new Dictionary<int, MetadataNode>();
        var ids = new HashSet<int>();
        foreach (var solid in worlds[0].Children.Where(n => Is(n.Name, "solid")))
        {
            int id = MetadataId(solid);
            if (!ids.Add(id) || !solids.TryAdd(id, solid)) throw MetadataError("Duplicate solid or side ID.");
            foreach (var side in solid.Children.Where(n => Is(n.Name, "side")))
                if (!ids.Add(MetadataId(side))) throw MetadataError("Duplicate solid or side ID.");
        }
        return solids;
    }

    private static int MetadataId(MetadataNode node)
    {
        var values = node.Values.Where(v => Is(v.Key, "id")).ToArray();
        return values.Length == 1 && int.TryParse(values[0].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int id) && id > 0
            ? id : throw MetadataError("Every solid and side must have one positive ID.");
    }

    private static void VerifyOffsetNormals(MetadataNode wanted, MetadataNode actual)
    {
        static IEnumerable<(string Key, string Value)> Rows(MetadataNode side) =>
            side.Children.Where(n => Is(n.Name, "dispinfo")).SelectMany(d => d.Children)
                .Where(n => Is(n.Name, "offset_normals")).SelectMany(n => n.Values)
                .Where(kv => RowKey(kv.Key.ToLowerInvariant())).OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase);
        var left = Rows(wanted).ToArray();
        var right = Rows(actual).ToArray();
        if (left.Length != right.Length) throw MetadataError("Missing offset normal rows.");
        for (int i = 0; i < left.Length; i++)
        {
            if (!Is(left[i].Key, right[i].Key)) throw MetadataError("Offset normal row keys changed.");
            var a = left[i].Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            var b = right[i].Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (a.Length != b.Length) throw MetadataError("Offset normal grid changed size.");
            // Hammer++ exports the resampled unit normals with six significant digits.
            for (int j = 0; j < a.Length; j++)
                if (!double.TryParse(a[j], NumberStyles.Float, CultureInfo.InvariantCulture, out var x) ||
                    !double.TryParse(b[j], NumberStyles.Float, CultureInfo.InvariantCulture, out var y) ||
                    !(Math.Abs(x - y) <= 1e-6))
                    throw MetadataError("Offset normals changed during import.");
        }
    }

    private static string? MetadataSignature(MetadataNode node, string path)
    {
        bool geometryRows = path is "solid/side/dispinfo/normals" or "solid/side/dispinfo/distances" or
            "solid/side/dispinfo/offsets" or "solid/side/dispinfo/alphas";
        bool vertices = path is "solid/side/vertices_plus" or "solid/side/vertices";
        var values = new List<(string Key, string Value)>();
        foreach (var pair in node.Values)
        {
            string key = pair.Key.ToLowerInvariant();
            if ((path is "solid" or "solid/side") && key == "id" || path == "solid/side" && key == "plane" ||
                path == "solid/side/dispinfo" && key == "startposition" ||
                (path is "solid/editor" or "solid/side/editor") && key == "color" ||
                geometryRows && RowKey(key) || vertices && key == "v")
                continue;
            string value = key == "material" && path == "solid/side" ? pair.Value.Replace('\\', '/').ToLowerInvariant() : pair.Value;
            if (path == "solid/side/dispinfo/offset_normals" && RowKey(key)) value = ""; // compared numerically above
            else if (NumericMetadata(path, key)) value = NormalizeMetadataNumbers(value);
            values.Add((key, value));
        }
        var children = new List<(string Name, string Value)>();
        foreach (var child in node.Children)
        {
            string name = child.Name.ToLowerInvariant();
            if (path == "solid" && name == "side") continue; // associated and checked individually above
            if (MetadataSignature(child, path + "/" + name) is { } signature) children.Add((name, signature));
        }
        // Geometry blocks can be absent (zero offsets), but any unknown keys or children inside them remain checked.
        if ((geometryRows || vertices) && values.Count == 0 && children.Count == 0) return null;
        var output = new StringBuilder();
        Append(node.Name.ToLowerInvariant());
        // Stable key/name sorts permit layout changes while preserving repeated unknown values and blocks in order.
        foreach (var value in values.OrderBy(v => v.Key, StringComparer.Ordinal)) { output.Append('V'); Append(value.Key); Append(value.Value); }
        foreach (var child in children.OrderBy(v => v.Name, StringComparer.Ordinal)) { output.Append('B'); Append(child.Name); Append(child.Value); }
        return output.ToString();
        void Append(string value) => output.Append(value.Length).Append(':').Append(value);
    }

    private static bool NumericMetadata(string path, string key)
    {
        if (path == "solid/side" && key is "uaxis" or "vaxis" or "rotation" or "lightmapscale" or "smoothing_groups") return true;
        if (path == "solid/side/dispinfo" && key is "power" or "flags" or "elevation" or "subdiv") return true;
        if ((path is "solid/editor" or "solid/side/editor") && key is "visgroupshown" or "visgroupautoshown" or "logicalpos") return true;
        return path == "solid/side/dispinfo/allowed_verts" && key == "10" || RowKey(key) &&
            (path is "solid/side/dispinfo/triangle_tags" or "solid/side/dispinfo/offset_normals" or
                "solid/side/dispinfo/multiblend" or "solid/side/dispinfo/alphablend" or
                "solid/side/dispinfo/multiblend_color_0" or "solid/side/dispinfo/multiblend_color_1" or
                "solid/side/dispinfo/multiblend_color_2" or "solid/side/dispinfo/multiblend_color_3");
    }

    private static string NormalizeMetadataNumbers(string text)
    {
        var output = new StringBuilder();
        int at = 0;
        while (at < text.Length)
        {
            if (char.IsWhiteSpace(text[at])) { at++; continue; }
            if (text[at] is '[' or ']' or '(' or ')') { output.Append(text[at++]).Append(' '); continue; }
            int start = at;
            while (at < text.Length && !char.IsWhiteSpace(text[at]) && text[at] is not ('[' or ']' or '(' or ')')) at++;
            if (!double.TryParse(text.AsSpan(start, at - start), NumberStyles.Float, CultureInfo.InvariantCulture, out double value) || !double.IsFinite(value))
                return text; // unknown or malformed metadata is compared verbatim, not silently discarded
            output.Append(value == 0 ? "0" : value.ToString("R", CultureInfo.InvariantCulture)).Append(' ');
        }
        return output.ToString();
    }

    private static bool RowKey(string key) => key.StartsWith("row", StringComparison.Ordinal) && key.Length > 3 &&
        int.TryParse(key.AsSpan(3), NumberStyles.None, CultureInfo.InvariantCulture, out _);
    private static bool Is(string a, string b) => StringComparer.OrdinalIgnoreCase.Equals(a, b);
    private static InvalidDataException MetadataError(string message) => new("Terrain metadata verification failed: " + message);

    private sealed class MetadataNode(string name)
    {
        public string Name { get; } = name;
        public List<(string Key, string Value)> Values { get; } = [];
        public List<MetadataNode> Children { get; } = [];
    }

    private sealed record MetadataPlane(double X, double Y, double Z, double PX, double PY, double PZ)
    {
        public static MetadataPlane Read(MetadataNode side)
        {
            var values = side.Values.Where(v => Is(v.Key, "plane")).ToArray();
            if (values.Length != 1) throw MetadataError("Every side must have exactly one plane for association.");
            var tokens = values[0].Value.Split(['(', ')', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            var p = new double[9];
            if (tokens.Length != 9) throw MetadataError("Invalid side plane.");
            for (int i = 0; i < p.Length; i++)
                if (!double.TryParse(tokens[i], NumberStyles.Float, CultureInfo.InvariantCulture, out p[i]) || !double.IsFinite(p[i]))
                    throw MetadataError("Nonfinite or invalid side plane.");
            double ax = p[0] - p[3], ay = p[1] - p[4], az = p[2] - p[5];
            double bx = p[6] - p[3], by = p[7] - p[4], bz = p[8] - p[5];
            double x = ay * bz - az * by, y = az * bx - ax * bz, z = ax * by - ay * bx;
            double length = Math.Sqrt(x * x + y * y + z * z);
            if (!double.IsFinite(length) || length < 1e-12) throw MetadataError("Degenerate side plane.");
            return new(x / length, y / length, z / length, p[3], p[4], p[5]);
        }
        public bool Matches(MetadataPlane other) => X * other.X + Y * other.Y + Z * other.Z >= 1 - 1e-7 &&
            Math.Abs(X * (other.PX - PX) + Y * (other.PY - PY) + Z * (other.PZ - PZ)) <= .05 &&
            Math.Abs(other.X * (PX - other.PX) + other.Y * (PY - other.PY) + other.Z * (PZ - other.PZ)) <= .05;
    }

    private sealed class MetadataReader(string text)
    {
        private int _at;
        private readonly record struct Token(char Kind, string Value);
        public MetadataNode Read()
        {
            var root = new MetadataNode("");
            Body(root, 0);
            return root;
        }
        private void Body(MetadataNode node, int depth)
        {
            if (depth > 128) throw MetadataError("Metadata nesting is too deep.");
            while (true)
            {
                var key = Next();
                if (key.Kind == '\0')
                {
                    if (depth != 0) throw MetadataError("Unclosed VMF block.");
                    return;
                }
                if (key.Kind == '}')
                {
                    if (depth == 0) throw MetadataError("Unexpected closing brace.");
                    return;
                }
                if (key.Kind != 's') throw MetadataError("Missing metadata key or block name.");
                var value = Next();
                if (value.Kind == '{')
                {
                    var child = new MetadataNode(key.Value);
                    node.Children.Add(child);
                    Body(child, depth + 1);
                }
                else if (value.Kind == 's' && depth != 0) node.Values.Add((key.Value, value.Value));
                else throw MetadataError("Missing metadata value or block body.");
            }
        }
        private Token Next()
        {
            while (_at < text.Length)
            {
                if (char.IsWhiteSpace(text[_at]) || _at == 0 && text[_at] == '\uFEFF') { _at++; continue; }
                if (text[_at] == '/' && _at + 1 < text.Length && text[_at + 1] == '/')
                {
                    while (_at < text.Length && text[_at] != '\n') _at++;
                    continue;
                }
                break;
            }
            if (_at == text.Length) return default;
            char character = text[_at++];
            if (character is '{' or '}') return new(character, "");
            int start = _at;
            if (character == '"')
            {
                while (_at < text.Length)
                {
                    character = text[_at++];
                    if (character == '"') return new('s', text[start..(_at - 1)]);
                    if (character == '\\' && _at < text.Length && text[_at] is '"' or '\\') _at++;
                }
                throw MetadataError("Unterminated quoted metadata.");
            }
            start--;
            while (_at < text.Length && !char.IsWhiteSpace(text[_at]) && text[_at] is not ('{' or '}' or '"')) _at++;
            return new('s', text[start.._at]);
        }
    }
}
