using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;

namespace HammerMcp.Core.Maps;

public sealed record PrefabReport(int Solids, int Entities, IReadOnlyDictionary<int, int> IdMap)
{
    public int RemovedEditorMemberships { get; init; }
    public IReadOnlyDictionary<string, string> TargetNames { get; init; } = new Dictionary<string, string>();
    public string[] Limitations { get; init; } = ["Translation only; no rotation or scale.",
        "Planar convex solids only; displacement, overlay, instance, script and unclassified spatial/reference dependencies are refused.",
        "FGD-specific custom entity semantics, game assets and compile/runtime behavior are not certified.",
        "Editor group/visgroup memberships are removed from exported/imported objects."];
}
public sealed record PrefabEdit(string Text, PrefabReport Report);

/// <summary>Copy-only Source 1 VMF prefab operations. Anchor-normalized exports are complete VMFs.</summary>
public static class PrefabVmf
{
    private static readonly HashSet<string> ReferenceKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "target", "killtarget", "parentname", "filtername", "targetpath", "nextkey", "nexttarget", "nextstop", "moveto",
        "landmark", "measuretarget", "measurereference", "targetreference", "lightingorigin", "endpoint1", "endpoint2",
        "constraintsystem", "attach1", "attach2", "targetentity", "sourceentity", "positionentity", "lookatentity",
        "starttarget", "endtarget", "aimtarget", "master", "message_target"
    };
    private static readonly HashSet<string> ParameterReferences = new(StringComparer.OrdinalIgnoreCase)
    { "SetParent", "SetTarget", "SetFilter", "SetMeasureTarget", "SetMeasureReference", "SetTargetReference", "SetLightingOrigin" };
    private static readonly HashSet<string> DynamicInputs = new(StringComparer.OrdinalIgnoreCase)
    { "AddOutput", "RunScriptCode", "RunScriptFile", "CallScriptFunction", "Command" };
    private static readonly HashSet<string> UnsupportedClasses = new(StringComparer.OrdinalIgnoreCase)
    { "func_instance", "func_instance_parms", "info_overlay", "info_overlay_accessor", "point_template", "env_entity_maker",
        "point_servercommand", "point_clientcommand" };
    private static readonly HashSet<string> UnsupportedSpatial = new(StringComparer.OrdinalIgnoreCase)
    { "axis", "point0", "point1", "point2", "basisorigin", "basisnormal", "basisu", "basisv", "uv0", "uv1", "uv2", "uv3",
        "sides", "sides2", "nodeid", "hammerid", "position", "startposition", "endposition", "startpos", "endpos" };
    private static readonly HashSet<string> NonPositionVectors = new(StringComparer.OrdinalIgnoreCase)
    { "angles", "movedir", "rendercolor", "color", "_light", "_ambient", "mins", "maxs", "velocity", "direction", "normal", "fogcolor", "fogcolor2" };
    private static readonly HashSet<string> LiteralKeys = new(StringComparer.OrdinalIgnoreCase)
    { "id", "classname", "origin", "spawnflags", "model", "skin", "body", "modelscale", "material", "texture" };

    public static PrefabEdit Export(string text, int[] objectIds, Vector3 anchor)
    {
        CheckPosition(anchor);
        var source = PrefabDocument.Parse(text);
        var objects = source.Objects();
        var selected = Select(objects, objectIds);
        foreach (var item in selected)
            if (item.Owner is not null && !selected.Any(s => ReferenceEquals(s.Node, item.Owner)))
                throw new InvalidDataException($"Solid {item.Node.Id} belongs to brush entity {item.Owner.Id}; select the whole entity.");
        selected = selected.Where(s => s.Owner is null || !selected.Any(e => ReferenceEquals(e.Node, s.Owner))).ToList();
        var fragment = PrefabDocument.Empty();
        fragment.World.Set("id", Number(source.World.Id));
        foreach (var item in selected)
        {
            var copy = item.Node.Clone();
            var destination = copy.Is("solid") ? fragment.World : fragment.Root;
            if (item.Hidden) destination.Children.Add(new("hidden", null, [copy]));
            else destination.Children.Add(copy);
        }
        var members = StripMemberships(fragment);
        ValidateFragment(fragment, source);
        Translate(fragment, -anchor);
        ValidateFragment(fragment, fragment);
        var exported = fragment.Write();
        _ = PrefabDocument.Parse(exported);
        return new(exported, Report(fragment, new Dictionary<int, int>()) with { RemovedEditorMemberships = members });
    }

    public static PrefabEdit Insert(string text, string prefab, Vector3 position, string nameSpace)
    {
        CheckPosition(position);
        if (!SimpleName(nameSpace) || nameSpace.Length > 64)
            throw new ArgumentException("namespace must be a simple 1-64 character name (letters, digits, _, ., -; initial letter or _).", nameof(nameSpace));
        var destination = PrefabDocument.Parse(text);
        var fragment = PrefabDocument.Parse(prefab);
        ValidateFragment(fragment, fragment);
        if (fragment.Objects().Count == 0) throw new InvalidDataException("The prefab contains no entities or solids.");
        // A prefab may contain geometry and entities only, not map-global environmental settings.
        if (fragment.Root.Children.Any(n => !n.Is("versioninfo") && !n.Is("world") && !n.Is("entity") && !n.Is("hidden") && !n.Is("visgroups") && !n.Is("viewsettings") && !n.Is("cameras") && !n.Is("cordons")))
            throw new InvalidDataException("The prefab has unsupported map-global blocks.");
        var names = Names(fragment);
        var occupied = Names(destination, validate: false).Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var nameMap = names.Keys.ToDictionary(n => n, n => nameSpace + "_" + n, StringComparer.OrdinalIgnoreCase);
        if (nameMap.Values.Any(n => n.Length > 128 || occupied.Contains(n)))
            throw new InvalidDataException("A namespaced targetname is too long or already exists in the destination map; choose another namespace.");
        RewriteReferences(fragment, fragment, nameMap);
        var oldIds = fragment.Identified().Where(n => !n.Is("world") && !n.Is("group")).ToArray();
        int nextId = destination.Identified().Select(n => n.Id).DefaultIfEmpty(0).Max();
        var idMap = new Dictionary<int, int>();
        foreach (var node in oldIds)
        {
            int old = node.Id;
            if (nextId == int.MaxValue) throw new InvalidDataException("The destination ID space is exhausted.");
            idMap.Add(old, ++nextId);
            node.Set("id", Number(nextId));
        }
        int memberships = StripMemberships(fragment);
        Translate(fragment, position);
        ValidateGeometry(fragment);
        var report = Report(fragment, idMap) with { TargetNames = nameMap, RemovedEditorMemberships = memberships };
        foreach (var node in fragment.World.Children.Where(n => n.Is("solid") || n.Is("hidden"))) destination.World.Children.Add(node.Clone());
        foreach (var node in fragment.Root.Children.Where(n => n.Is("entity") || n.Is("hidden"))) destination.Root.Children.Add(node.Clone());
        var output = destination.Write();
        _ = PrefabDocument.Parse(output); // Validate IDs and structure of the final assembled VMF.
        return new(output, report);
    }

    private static List<PrefabObject> Select(List<PrefabObject> objects, int[] ids)
    {
        ArgumentNullException.ThrowIfNull(ids);
        if (ids.Length == 0 || ids.Length > 10000 || ids.Distinct().Count() != ids.Length)
            throw new ArgumentException("objectIds must contain 1-10000 distinct entity or solid IDs.", nameof(ids));
        var byId = objects.ToDictionary(o => o.Node.Id);
        return ids.Select(id => byId.TryGetValue(id, out var item) ? item : throw new InvalidDataException($"Entity or solid ID {id} does not exist.")).ToList();
    }

    private static PrefabReport Report(PrefabDocument document, IReadOnlyDictionary<int, int> ids) =>
        new(document.Objects().Count(o => o.Node.Is("solid")), document.Objects().Count(o => o.Node.Is("entity")), ids);

    private static int StripMemberships(PrefabDocument document)
    {
        int removed = 0;
        foreach (var node in document.Root.Descendants().Where(n => n.Is("editor")))
            removed += node.Children.RemoveAll(n => n.Is("groupid") || n.Is("visgroupid"));
        document.World.Children.RemoveAll(n => n.Is("group"));
        return removed;
    }

    private static void ValidateFragment(PrefabDocument fragment, PrefabDocument source)
    {
        // Only these container shapes participate in object selection and insertion. Reject
        // unrecognized wrappers instead of silently missing their objects or copying globals.
        void Container(PrefabNode node, string kind)
        {
            foreach (var child in node.Children.Where(n => n.Value is null))
            {
                if (child.Is("hidden")) Container(child, kind);
                else if (kind == "root" && child.Is("entity")) Container(child, "entity");
                else if ((kind == "world" || kind == "entity") && child.Is("solid")) { }
                else if (node == fragment.Root && child.Is("world")) Container(child, "world");
                else if (node == fragment.Root && (child.Is("versioninfo") || child.Is("viewsettings") || child.Is("visgroups") || child.Is("cameras") || child.Is("cordons"))) { }
                else if (kind is "world" or "entity" && child.Is("editor")) { }
                else if (kind == "entity" && child.Is("connections")) { }
                else throw new InvalidDataException($"Unsupported prefab container '{child.Name}' within '{node.Name}'.");
            }
        }
        Container(fragment.Root, "root");
        if (fragment.World.Children.Any(n => n.Value is not null && !n.Is("id") && !n.Is("classname")))
            throw new InvalidDataException("A prefab cannot contain map-global worldspawn settings; export the selected objects first.");
        foreach (var obj in fragment.Objects())
        {
            var node = obj.Node;
            if (node.Is("entity"))
            {
                var classname = node.Get("classname") ?? throw new InvalidDataException($"Entity {node.Id} has no classname.");
                if (UnsupportedClasses.Contains(classname) || !string.IsNullOrEmpty(node.Get("vscripts")) || !string.IsNullOrEmpty(node.Get("scriptfile")))
                    throw new InvalidDataException($"Entity {node.Id} ({classname}) has unsupported instance, template, overlay or script dependencies.");
                if (!node.Children.Any(n => n.Is("solid") || n.Is("hidden")) && node.Get("origin") is null)
                    throw new InvalidDataException($"Point entity {node.Id} has no origin.");
                foreach (var field in node.Children.Where(n => n.Value is not null))
                {
                    if (UnsupportedSpatial.Contains(field.Name) && !string.IsNullOrWhiteSpace(field.Value))
                        throw new InvalidDataException($"Entity {node.Id}: spatial/ID dependency '{field.Name}' is unsupported.");
                    if (!field.Is("origin") && !NonPositionVectors.Contains(field.Name) && VmfEntities.ParseVector(field.Value) is not null)
                        throw new InvalidDataException($"Entity {node.Id}: unclassified vector property '{field.Name}' is unsupported.");
                    if (field.Is("model") && field.Value!.StartsWith('*'))
                        throw new InvalidDataException("Compiled BSP model references cannot be used in a VMF prefab.");
                }
                foreach (var child in node.Children.Where(n => n.Value is null))
                    if (!child.Is("solid") && !child.Is("hidden") && !child.Is("editor") && !child.Is("connections"))
                        throw new InvalidDataException($"Entity {node.Id}: unsupported child block '{child.Name}'.");
            }
        }
        ValidateGeometry(fragment);
        RewriteReferences(fragment, source, null);
    }

    private static void ValidateGeometry(PrefabDocument document)
    {
        foreach (var item in document.Objects())
        {
            var node = item.Node;
            if (node.Is("entity") && node.Get("origin") is { } origin) _ = Vector(origin);
            if (!node.Is("solid")) continue;
            if (node.Children.Any(n => n.Value is null && !n.Is("side") && !n.Is("editor")))
                throw new InvalidDataException($"Solid {node.Id} contains unsupported geometry blocks.");
            var faces = node.Children.Where(n => n.Is("side")).Select(side =>
            {
                if (side.Children.Any(n => n.Value is null)) throw new InvalidDataException($"Side {side.Id}: displacements and extended geometry are unsupported.");
                var plane = side.Get("plane") ?? throw new InvalidDataException($"Side {side.Id} has no plane.");
                _ = Plane(plane);
                var material = side.Get("material");
                if (string.IsNullOrWhiteSpace(material)) throw new InvalidDataException($"Side {side.Id} has no material.");
                foreach (var axis in new[] { "uaxis", "vaxis" }) if (side.Get(axis) is { } value) _ = TextureAxis(value, Vector3.Zero);
                return new VmfBrushFace(side.Id, plane, material);
            }).ToArray();
            if (VmfBrushBounds.FromFaces(faces) is null)
                throw new InvalidDataException($"Solid {node.Id} is not a supported bounded convex planar brush.");
        }
    }

    private static Dictionary<string, PrefabNode> Names(PrefabDocument document, bool validate = true)
    {
        var names = new Dictionary<string, PrefabNode>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in document.Objects().Where(o => o.Node.Is("entity")))
        {
            var name = item.Node.Get("targetname");
            if (string.IsNullOrEmpty(name)) continue;
            if (validate && (!Regex.IsMatch(name, @"^[A-Za-z0-9_][A-Za-z0-9_.-]*$", RegexOptions.CultureInvariant) || name.Length > 128))
                throw new InvalidDataException($"Unsupported dynamic or invalid targetname '{name}'.");
            // Source deliberately supports multiple entities with the same targetname.
            names.TryAdd(name, item.Node);
        }
        return names;
    }

    private static void RewriteReferences(PrefabDocument fragment, PrefabDocument source, Dictionary<string, string>? replacement)
    {
        var selected = Names(fragment);
        var all = Names(source, validate: false);
        var selectedNameCounts = fragment.Objects().Where(o => o.Node.Is("entity") && o.Node.Get("targetname") is not null)
            .GroupBy(o => o.Node.Get("targetname")!, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        var sourceNameCounts = source.Objects().Where(o => o.Node.Is("entity") && o.Node.Get("targetname") is not null)
            .GroupBy(o => o.Node.Get("targetname")!, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        string Reference(string name, bool attachment = false)
        {
            string suffix = "";
            if (attachment && name.IndexOf(',') is int comma && comma >= 0) { suffix = name[comma..]; name = name[..comma]; }
            if (name == "!self") return name + suffix;
            if (!selected.ContainsKey(name)) throw new InvalidDataException($"External or dynamic target dependency '{name}' is not contained in this prefab.");
            if (sourceNameCounts.GetValueOrDefault(name) != selectedNameCounts.GetValueOrDefault(name))
                throw new InvalidDataException($"Target dependency '{name}' also resolves to entities outside the selection; include every matching entity.");
            return (replacement is null ? name : replacement[name]) + suffix;
        }
        string Output(string value)
        {
            char separator = value.Contains('\u001b') ? '\u001b' : ',';
            var parts = value.Split(separator);
            if (parts.Length != 5 || parts[1].Length == 0 || !float.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var delay) ||
                !float.IsFinite(delay) || delay < 0 || !int.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out int times) || times < -1)
                throw new InvalidDataException("A prefab output must have exactly target,input,parameter,finite delay,times fields.");
            if (DynamicInputs.Contains(parts[1])) throw new InvalidDataException($"Dynamic output input '{parts[1]}' cannot be safely namespaced.");
            parts[0] = Reference(parts[0]);
            if (ParameterReferences.Contains(parts[1]) && parts[2].Length > 0) parts[2] = Reference(parts[2], parts[1].Equals("SetParent", StringComparison.OrdinalIgnoreCase));
            else if (all.ContainsKey(parts[2]) && parts[2].Length > 0)
                throw new InvalidDataException($"Unclassified targetname parameter for input '{parts[1]}' cannot be safely namespaced.");
            return string.Join(separator, parts);
        }
        foreach (var entity in fragment.Objects().Where(o => o.Node.Is("entity")).Select(o => o.Node))
        {
            foreach (var field in entity.Children.Where(n => n.Value is not null))
            {
                var value = field.Value!;
                if (field.Is("targetname")) { if (replacement is not null && value.Length > 0) field.Value = replacement[value]; }
                else if (ReferenceKeys.Contains(field.Name) || Regex.IsMatch(field.Name, "^(filter|template)[0-9]+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                { if (value.Length > 0) field.Value = Reference(value, field.Is("parentname")); }
                else if ((field.Name.StartsWith("On", StringComparison.OrdinalIgnoreCase) || field.Name.StartsWith("Out", StringComparison.OrdinalIgnoreCase)) &&
                    (value.Contains(',') || value.Contains('\u001b'))) field.Value = Output(value);
                else if (value.Length > 0 && !LiteralKeys.Contains(field.Name) && !NonPositionVectors.Contains(field.Name) && all.ContainsKey(value))
                    throw new InvalidDataException($"Unclassified entity reference '{field.Name}' cannot be safely namespaced.");
            }
            foreach (var connection in entity.Children.Where(n => n.Is("connections")).SelectMany(n => n.Children))
            {
                if (connection.Value is null) throw new InvalidDataException("Nested output connection blocks are unsupported.");
                connection.Value = Output(connection.Value);
            }
        }
    }

    private static void Translate(PrefabDocument document, Vector3 delta)
    {
        foreach (var item in document.Objects())
        {
            var node = item.Node;
            if (node.Is("entity") && node.Get("origin") is { } origin) node.Set("origin", Coordinates(Vector(origin) + delta));
            if (!node.Is("solid")) continue;
            foreach (var side in node.Children.Where(n => n.Is("side")))
            {
                side.Set("plane", string.Join(' ', Plane(side.Get("plane")!).Select(v => "(" + Coordinates(v + delta) + ")")));
                foreach (var axis in new[] { "uaxis", "vaxis" }) if (side.Get(axis) is { } value) side.Set(axis, TextureAxis(value, delta));
            }
        }
    }

    private static Vector3[] Plane(string value)
    {
        var match = Regex.Match(value, @"^\s*\(([^()]*)\)\s*\(([^()]*)\)\s*\(([^()]*)\)\s*$", RegexOptions.CultureInvariant);
        if (!match.Success) throw new InvalidDataException("A side plane must contain exactly three finite 3D points.");
        return [Vector(match.Groups[1].Value), Vector(match.Groups[2].Value), Vector(match.Groups[3].Value)];
    }
    private static Vector3 Vector(string value)
    {
        if (VmfEntities.ParseVector(value) is not { } v || !Finite(v) || Math.Abs(v.X) > 131072 || Math.Abs(v.Y) > 131072 || Math.Abs(v.Z) > 131072)
            throw new InvalidDataException("Invalid or out-of-range VMF coordinate (supported range is +/-131072). ");
        return v;
    }
    private static string TextureAxis(string value, Vector3 delta)
    {
        var match = Regex.Match(value, @"^\s*\[([^\]]*)\]\s+(\S+)\s*$", RegexOptions.CultureInvariant);
        var parts = match.Success ? match.Groups[1].Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) : [];
        if (parts.Length != 4) throw new InvalidDataException("Invalid texture axis.");
        var values = parts.Append(match.Groups[2].Value).Select(v => double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && double.IsFinite(n) ? n : throw new InvalidDataException("Non-finite texture axis.")).ToArray();
        if (values[4] == 0 || values[0] * values[0] + values[1] * values[1] + values[2] * values[2] == 0) throw new InvalidDataException("Degenerate texture axis or scale.");
        values[3] -= (values[0] * delta.X + values[1] * delta.Y + values[2] * delta.Z) / values[4];
        if (!double.IsFinite(values[3])) throw new InvalidDataException("Texture translation overflow.");
        return "[" + string.Join(' ', values.Take(4).Select(n => n.ToString("G17", CultureInfo.InvariantCulture))) + "] " + values[4].ToString("G17", CultureInfo.InvariantCulture);
    }
    private static string Coordinates(Vector3 v) { CheckPosition(v); return $"{v.X.ToString("R", CultureInfo.InvariantCulture)} {v.Y.ToString("R", CultureInfo.InvariantCulture)} {v.Z.ToString("R", CultureInfo.InvariantCulture)}"; }
    private static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
    private static void CheckPosition(Vector3 v) { if (!Finite(v) || Math.Abs(v.X) > 131072 || Math.Abs(v.Y) > 131072 || Math.Abs(v.Z) > 131072) throw new ArgumentException("Position must be finite and within +/-131072."); }
    private static bool SimpleName(string name) => Regex.IsMatch(name, @"^[A-Za-z_][A-Za-z0-9_.-]*$", RegexOptions.CultureInvariant);
    private static string Number(int n) => n.ToString(CultureInfo.InvariantCulture);
}

// A strict, ordered KeyValues tree: preserves duplicate outputs/memberships, raw quoted escapes,
// unknown map blocks and values. Reformatting/comments are intentionally not retained.
internal sealed class PrefabNode(string name, string? value = null, List<PrefabNode>? children = null)
{
    public string Name { get; } = name;
    public string? Value { get; set; } = value;
    public List<PrefabNode> Children { get; } = children ?? [];
    public bool Is(string name) => Name.Equals(name, StringComparison.OrdinalIgnoreCase);
    public string? Get(string name)
    {
        var values = Children.Where(n => n.Is(name) && n.Value is not null).ToArray();
        if (values.Length > 1) throw new InvalidDataException($"Duplicate scalar '{name}' in '{Name}'.");
        return values.FirstOrDefault()?.Value;
    }
    public void Set(string name, string value)
    {
        _ = Get(name);
        var existing = Children.FirstOrDefault(n => n.Is(name) && n.Value is not null);
        if (existing is null) Children.Add(new(name, value)); else existing.Value = value;
    }
    public int Id => Positive(Get("id"), "object id");
    public PrefabNode Clone() => new(Name, Value, Children.Select(n => n.Clone()).ToList());
    public IEnumerable<PrefabNode> Descendants()
    {
        foreach (var child in Children) { yield return child; foreach (var nested in child.Descendants()) yield return nested; }
    }
    internal static int Positive(string? text, string what) => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0 ? id : throw new InvalidDataException($"Invalid {what}.");
}
internal sealed record PrefabObject(PrefabNode Node, PrefabNode? Owner, bool Hidden);
internal sealed class PrefabDocument(PrefabNode root)
{
    public PrefabNode Root { get; } = root;
    public PrefabNode World => Root.Children.Single(n => n.Is("world") && n.Value is null);
    public static PrefabDocument Empty() => new(new("", null, [new("versioninfo", null, [new("mapversion", "1"), new("formatversion", "100")]), new("world", null, [new("id", "1"), new("classname", "worldspawn")])]));
    public IEnumerable<PrefabNode> Identified() => Root.Descendants().Where(n => n.Value is null && (n.Is("world") || n.Is("entity") || n.Is("solid") || n.Is("side") || n.Is("group")));
    public List<PrefabObject> Objects()
    {
        var result = new List<PrefabObject>();
        void Visit(PrefabNode node, PrefabNode? entity, bool hidden)
        {
            foreach (var child in node.Children.Where(n => n.Value is null))
            {
                var isHidden = hidden || child.Is("hidden");
                if (child.Is("entity")) { result.Add(new(child, null, isHidden)); Visit(child, child, isHidden); }
                else if (child.Is("solid")) result.Add(new(child, entity, isHidden));
                else if (child.Is("hidden") || child.Is("world")) Visit(child, entity, isHidden);
            }
        }
        Visit(Root, null, false);
        return result;
    }
    public static PrefabDocument Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length > 64 * 1024 * 1024) throw new InvalidDataException("VMF exceeds the supported 64 MiB limit.");
        var tokens = Tokenize(text);
        int index = 0;
        PrefabNode Block(string name, int depth)
        {
            if (depth > 64) throw new InvalidDataException("VMF nesting exceeds 64 levels.");
            var node = new PrefabNode(name);
            while (index < tokens.Count)
            {
                var key = tokens[index++];
                if (key == "}") { if (depth == 0) throw new InvalidDataException("Unexpected VMF closing brace."); return node; }
                if (key is "{" || index >= tokens.Count) throw new InvalidDataException("Incomplete VMF field.");
                var next = tokens[index++];
                string keyName = Unquote(key);
                if (next == "{") node.Children.Add(Block(keyName, depth + 1));
                else
                {
                    if (!key.StartsWith('"') || !next.StartsWith('"')) throw new InvalidDataException("VMF scalar keys/values must be quoted.");
                    node.Children.Add(new(keyName, Unquote(next)));
                }
            }
            if (depth != 0) throw new InvalidDataException("Truncated VMF block.");
            return node;
        }
        var document = new PrefabDocument(Block("", 0));
        if (document.Root.Children.Count(n => n.Is("world") && n.Value is null) != 1 || document.World.Get("classname") != "worldspawn") throw new InvalidDataException("Expected exactly one Source 1 worldspawn block.");
        var ids = new HashSet<int>();
        foreach (var n in document.Identified()) if (!ids.Add(n.Id)) throw new InvalidDataException($"Duplicate VMF object ID {n.Id}.");
        return document;
    }
    public string Write()
    {
        var result = new StringBuilder();
        void Append(PrefabNode node, int depth)
        {
            string indent = new('\t', depth);
            if (node.Value is not null) result.Append(indent).Append('"').Append(node.Name).Append("\" \"").Append(node.Value).AppendLine("\"");
            else
            {
                result.Append(indent).AppendLine(node.Name).Append(indent).AppendLine("{");
                foreach (var child in node.Children) Append(child, depth + 1);
                result.Append(indent).AppendLine("}");
            }
        }
        foreach (var child in Root.Children) Append(child, 0);
        return result.ToString();
    }
    private static string Unquote(string value) => value.StartsWith('"') ? value[1..^1] : value;
    private static List<string> Tokenize(string text)
    {
        var tokens = new List<string>();
        for (int i = 0; i < text.Length;)
        {
            char c = text[i];
            if (char.IsWhiteSpace(c) || c == '\uFEFF') { i++; continue; }
            if (c == '/' && i + 1 < text.Length && text[i + 1] == '/') { while (i < text.Length && text[i] != '\n') i++; continue; }
            if (c is '{' or '}') { tokens.Add(c.ToString()); i++; continue; }
            int start = i++;
            if (c == '"')
            {
                bool closed = false;
                while (i < text.Length)
                {
                    if (text[i] is '\r' or '\n' or '\0') throw new InvalidDataException("Control character in quoted VMF value.");
                    if (text[i] == '\\' && i + 1 < text.Length && text[i + 1] is '"' or '\\') { i += 2; continue; }
                    if (text[i++] == '"') { closed = true; break; }
                }
                if (!closed) throw new InvalidDataException("Unclosed VMF quoted value.");
            }
            else while (i < text.Length && !char.IsWhiteSpace(text[i]) && text[i] is not '{' and not '}' and not '"') i++;
            tokens.Add(text[start..i]);
            if (tokens.Count > 4_000_000) throw new InvalidDataException("VMF token limit exceeded.");
        }
        return tokens;
    }
}
