using System.Globalization;
using System.Numerics;
using System.Text;

namespace HammerMcp.Core.Maps;

public sealed record MaterialWorkshopFace(int SideId, int SolidId, string Material, string? UAxis, string? VAxis,
    string? Rotation, bool Displacement);
public sealed record MaterialWorkshopReport(string Operation, int[] SideIds, int ChangedFaces,
    IReadOnlyList<MaterialWorkshopFace> Before, IReadOnlyList<MaterialWorkshopFace> After);
public sealed record MaterialWorkshopEdit(string Text, MaterialWorkshopReport Report);

/// <summary>Source 1 face texture edits. Only selected value tokens are patched; all geometry and displacement text is retained.</summary>
public static class MaterialWorkshop
{
    public static IReadOnlyList<MaterialWorkshopFace> Inspect(string text) => Read(text).Faces.Values.Select(f => f.Info()).ToArray();

    public static MaterialWorkshopEdit ReplaceMaterial(string text, IReadOnlyCollection<int> sideIds, string materialId)
    {
        string material = MaterialName(materialId);
        var document = Read(text);
        var faces = Select(document, sideIds);
        var patches = new List<Patch>();
        foreach (var face in faces) Change(patches, face.Required("material"), material);
        return Finish(text, "replace_material", document, faces, patches);
    }

    /// <summary>
    /// Absolute rotation, scales and shifts. A reference supplies its UV mapping first; rotateToFace transports
    /// its axes across the face normals and preserves UV phase on the plane intersection (or target plane point).
    /// Without transport, the same world projection is copied exactly. Geometry and dispinfo are never changed.
    /// </summary>
    public static MaterialWorkshopEdit Align(string text, IReadOnlyCollection<int> sideIds, int? referenceSideId = null,
        float? rotation = null, float? scaleU = null, float? scaleV = null, float? shiftU = null, float? shiftV = null,
        bool copyMaterial = false, bool rotateToFace = true)
    {
        Validate(rotation, nameof(rotation)); Validate(scaleU, nameof(scaleU), scale: true); Validate(scaleV, nameof(scaleV), scale: true);
        Validate(shiftU, nameof(shiftU)); Validate(shiftV, nameof(shiftV));
        if (referenceSideId is null && rotation is null && scaleU is null && scaleV is null && shiftU is null && shiftV is null)
            throw new ArgumentException("Supply a reference side or at least one absolute texture adjustment.");
        if (copyMaterial && referenceSideId is null) throw new ArgumentException("copyMaterial requires referenceSideId.");
        var document = Read(text);
        var faces = Select(document, sideIds);
        Face? reference = referenceSideId is { } id && document.Faces.TryGetValue(id, out var found) ? found : null;
        if (referenceSideId is not null && reference is null) throw new ArgumentException("The reference side ID does not exist.");
        var patches = new List<Patch>();
        foreach (var face in faces)
        {
            var sample = reference ?? face;
            var u = Axis.Parse(sample.Required("uaxis").Value);
            var v = Axis.Parse(sample.Required("vaxis").Value);
            float previousRotation = Number(sample.Required("rotation").Value);
            var plane = Plane(face.Required("plane").Value);
            if (reference is not null && rotateToFace && reference != face)
            {
                var sourcePlane = Plane(reference.Required("plane").Value);
                var transform = Transport(sourcePlane.Normal, plane.Normal, u.Direction);
                Vector3 movedU = Clean(Vector3.Transform(u.Direction, transform)), movedV = Clean(Vector3.Transform(v.Direction, transform));
                Vector3 tangent = sourcePlane.Normal - plane.Normal * Vector3.Dot(sourcePlane.Normal, plane.Normal);
                var anchor = plane.Point;
                if (tangent.LengthSquared() > 1e-8f)
                    anchor -= tangent * (Vector3.Dot(sourcePlane.Normal, anchor - sourcePlane.Point) / tangent.LengthSquared());
                u = u with { Direction = movedU, Shift = u.Shift + Vector3.Dot(u.Direction - movedU, anchor) / u.Scale };
                v = v with { Direction = movedV, Shift = v.Shift + Vector3.Dot(v.Direction - movedV, anchor) / v.Scale };
            }
            float nextRotation = rotation ?? previousRotation;
            if (rotation is not null && nextRotation != previousRotation)
            {
                var turn = Quaternion.CreateFromAxisAngle(plane.Normal, (nextRotation - previousRotation) * MathF.PI / 180);
                u = u with { Direction = Clean(Vector3.Transform(u.Direction, turn)) };
                v = v with { Direction = Clean(Vector3.Transform(v.Direction, turn)) };
            }
            u = u with { Scale = scaleU ?? u.Scale, Shift = shiftU ?? u.Shift };
            v = v with { Scale = scaleV ?? v.Scale, Shift = shiftV ?? v.Shift };
            Validate(u.Shift, "resulting U shift"); Validate(v.Shift, "resulting V shift");
            // Do not normalize untouched numbers or rewrite harmless original formatting on a no-op.
            var currentU = face.Required("uaxis"); var currentV = face.Required("vaxis");
            if (!u.Near(Axis.Parse(currentU.Value))) Change(patches, currentU, u.Text());
            if (!v.Near(Axis.Parse(currentV.Value))) Change(patches, currentV, v.Text());
            if (nextRotation != Number(face.Required("rotation").Value)) Change(patches, face.Required("rotation"), Format(nextRotation));
            if (copyMaterial) Change(patches, face.Required("material"), sample.Required("material").Value);
        }
        return Finish(text, "texture_align", document, faces, patches);
    }

    public static string MaterialName(string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        var name = id.Replace('\\', '/');
        if (name.StartsWith("materials/", StringComparison.OrdinalIgnoreCase)) name = name[10..];
        if (name.EndsWith(".vmt", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        if (name.Length is < 1 or > 480 || name.Any(c => char.IsControl(c) || c is ':' or '"' or '{' or '}') ||
            name.Split('/').Any(s => s is "" or "." or "..") || name.EndsWith(".vtf", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Use a relative Source material name or a materials/... .vmt browser ID.", nameof(id));
        return name;
    }

    private static MaterialWorkshopEdit Finish(string text, string operation, Document document, Face[] faces, List<Patch> patches)
    {
        var output = new StringBuilder(text.Length);
        int cursor = 0;
        foreach (var patch in patches.OrderBy(p => p.Token.Start))
        {
            if (patch.Token.Start < cursor) throw new InvalidDataException("Overlapping texture value patches.");
            output.Append(text, cursor, patch.Token.Start - cursor).Append(Quote(patch.Value));
            cursor = patch.Token.Start + patch.Token.Length;
        }
        output.Append(text, cursor, text.Length - cursor);
        string next = output.ToString();
        var after = next == text ? document : Read(next);
        var changedTokens = patches.Select(p => p.Token).ToHashSet();
        int changed = faces.Count(f => f.Block.Values.Any(changedTokens.Contains));
        return new(next, new(operation, faces.Select(f => f.Id).ToArray(), changed,
            faces.Select(f => f.Info()).ToArray(), faces.Select(f => after.Faces[f.Id].Info()).ToArray()));
    }

    private static Face[] Select(Document document, IReadOnlyCollection<int> ids)
    {
        ArgumentNullException.ThrowIfNull(ids);
        if (ids.Count is < 1 or > 8192 || ids.Any(id => id <= 0) || ids.Distinct().Count() != ids.Count)
            throw new ArgumentException("Supply 1..8192 distinct positive side IDs.", nameof(ids));
        return ids.Select(id => document.Faces.TryGetValue(id, out var face) ? face :
            throw new ArgumentException($"Side ID {id} does not exist.", nameof(ids))).ToArray();
    }

    private static Document Read(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length > 256 * 1024 * 1024) throw new InvalidDataException("VMF exceeds 256 MiB text limit.");
        var root = new Parser(text).Parse();
        if (root.Children.Count(b => b.Name.Equals("world", StringComparison.OrdinalIgnoreCase)) != 1)
            throw new InvalidDataException("A Source 1 VMF must contain exactly one world block.");
        var faces = new Dictionary<int, Face>();
        foreach (var block in Walk(root).Where(b => b.Name.Equals("solid", StringComparison.OrdinalIgnoreCase)))
        {
            int solid = PositiveId(Required(block, "id").Value);
            foreach (var side in block.Children.Where(b => b.Name.Equals("side", StringComparison.OrdinalIgnoreCase)))
            {
                int id = PositiveId(Required(side, "id").Value);
                var face = new Face(id, solid, side);
                _ = face.Required("material");
                if (!faces.TryAdd(id, face)) throw new InvalidDataException($"Duplicate side ID {id}.");
            }
        }
        return new(faces);
    }
    private static IEnumerable<Block> Walk(Block root)
    {
        foreach (var child in root.Children) { yield return child; foreach (var nested in Walk(child)) yield return nested; }
    }
    private static Token Required(Block block, string key)
    {
        var matching = block.Values.Where(t => t.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).ToArray();
        return matching.Length == 1 ? matching[0] : throw new InvalidDataException($"{block.Name} requires one {key} value.");
    }
    private static int PositiveId(string value) => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int id) && id > 0
        ? id : throw new InvalidDataException("VMF IDs must be positive integers.");
    private static void Change(List<Patch> patches, Token token, string value)
    {
        if (token.Value != value) patches.Add(new(token, value));
    }
    private static string Quote(string value) => "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
    private static float Number(string text) => float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float value) && float.IsFinite(value)
        ? value : throw new InvalidDataException("Texture and plane numbers must be finite.");
    private static void Validate(float? value, string name, bool scale = false)
    {
        if (value is { } number && (!float.IsFinite(number) || MathF.Abs(number) > 10_000_000 || scale && MathF.Abs(number) < .000001f))
            throw new ArgumentException(scale ? "Texture scale must be finite and have magnitude 0.000001..10000000." : "Texture adjustment must be finite and within +/-10000000.", name);
    }
    private static string Format(float value) => (value == 0 ? 0 : value).ToString("G9", CultureInfo.InvariantCulture);
    private static Vector3 Clean(Vector3 v)
    {
        float tolerance = Math.Max(MathF.Abs(v.X), Math.Max(MathF.Abs(v.Y), MathF.Abs(v.Z))) * .000001f;
        return new(Snap(v.X, tolerance), Snap(v.Y, tolerance), Snap(v.Z, tolerance));
    }
    private static float Snap(float value, float tolerance) => MathF.Abs(value - MathF.Round(value)) < tolerance ? MathF.Round(value) : value;
    private static (Vector3 Point, Vector3 Normal) Plane(string text)
    {
        var numbers = text.Replace('(', ' ').Replace(')', ' ').Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(Number).ToArray();
        if (numbers.Length != 9) throw new InvalidDataException("A side plane requires three points.");
        var a = new Vector3(numbers.AsSpan(0, 3)); var b = new Vector3(numbers.AsSpan(3, 3)); var c = new Vector3(numbers.AsSpan(6, 3));
        var normal = Vector3.Cross(b - a, c - a);
        if (!float.IsFinite(normal.LengthSquared()) || normal.LengthSquared() < 1e-12f) throw new InvalidDataException("Side plane is degenerate.");
        return (a, Vector3.Normalize(normal));
    }
    private static Quaternion Transport(Vector3 source, Vector3 destination, Vector3 sourceU)
    {
        float dot = Math.Clamp(Vector3.Dot(source, destination), -1, 1);
        if (dot > .999999f) return Quaternion.Identity;
        if (dot < -.999999f)
        {
            var axis = sourceU - source * Vector3.Dot(sourceU, source);
            if (axis.LengthSquared() < 1e-10f) axis = Vector3.Cross(source, MathF.Abs(source.Z) < .9f ? Vector3.UnitZ : Vector3.UnitY);
            return Quaternion.CreateFromAxisAngle(Vector3.Normalize(axis), MathF.PI);
        }
        return Quaternion.CreateFromAxisAngle(Vector3.Normalize(Vector3.Cross(source, destination)), MathF.Acos(dot));
    }

    private sealed record Document(Dictionary<int, Face> Faces);
    private sealed record Face(int Id, int SolidId, Block Block)
    {
        public Token Required(string key) => MaterialWorkshop.Required(Block, key);
        public MaterialWorkshopFace Info() => new(Id, SolidId, Required("material").Value,
            Optional("uaxis"), Optional("vaxis"), Optional("rotation"), Block.Children.Any(b => b.Name.Equals("dispinfo", StringComparison.OrdinalIgnoreCase)));
        private string? Optional(string key) => Block.Values.FirstOrDefault(t => t.Key.Equals(key, StringComparison.OrdinalIgnoreCase))?.Value;
    }
    private sealed record Axis(Vector3 Direction, float Shift, float Scale)
    {
        public static Axis Parse(string text)
        {
            var numbers = text.Replace('[', ' ').Replace(']', ' ').Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(Number).ToArray();
            if (numbers.Length != 5) throw new InvalidDataException("Texture axis requires [x y z shift] scale.");
            var direction = new Vector3(numbers.AsSpan(0, 3));
            if (!float.IsFinite(direction.LengthSquared()) || direction.LengthSquared() < 1e-12f || MathF.Abs(numbers[4]) < .000001f)
                throw new InvalidDataException("Texture axes and scales must be nonzero.");
            return new(direction, numbers[3], numbers[4]);
        }
        public bool Near(Axis other) => Direction == other.Direction && Shift == other.Shift && Scale == other.Scale;
        public string Text() => $"[{Format(Direction.X)} {Format(Direction.Y)} {Format(Direction.Z)} {Format(Shift)}] {Format(Scale)}";
    }
    private sealed record Token(string Key, string Value, int Start, int Length);
    private sealed record Patch(Token Token, string Value);
    private sealed class Block(string name)
    {
        public string Name { get; } = name;
        public List<Token> Values { get; } = [];
        public List<Block> Children { get; } = [];
    }
    private sealed class Parser(string text)
    {
        private int _at;
        public Block Parse()
        {
            var root = new Block("root"); ReadBody(root, 0); return root;
        }
        private void ReadBody(Block block, int depth)
        {
            if (depth > 128) throw new InvalidDataException("VMF nesting exceeds 128 blocks.");
            while (true)
            {
                Skip();
                if (_at == text.Length) { if (depth != 0) throw new InvalidDataException("Unclosed VMF block."); return; }
                if (text[_at] == '}') { if (depth == 0) throw new InvalidDataException("Unexpected VMF brace."); _at++; return; }
                var key = Next(); Skip();
                if (_at < text.Length && text[_at] == '{')
                {
                    _at++; var child = new Block(key.Value); block.Children.Add(child); ReadBody(child, depth + 1);
                }
                else { var value = Next(); block.Values.Add(value with { Key = key.Value }); }
            }
        }
        private Token Next()
        {
            Skip(); int start = _at;
            if (_at >= text.Length || text[_at] is '{' or '}') throw new InvalidDataException("Missing VMF token.");
            if (text[_at] != '"')
            {
                while (_at < text.Length && !char.IsWhiteSpace(text[_at]) && text[_at] is not '{' and not '}') _at++;
                return new("", text[start.._at], start, _at - start);
            }
            _at++; var value = new StringBuilder();
            while (_at < text.Length)
            {
                char c = text[_at++];
                if (c == '"') return new("", value.ToString(), start, _at - start);
                if (c == '\\' && _at < text.Length && text[_at] is '\\' or '"') c = text[_at++];
                value.Append(c);
            }
            throw new InvalidDataException("Unclosed VMF string.");
        }
        private void Skip()
        {
            while (_at < text.Length)
            {
                if (char.IsWhiteSpace(text[_at]) || text[_at] == '\uFEFF') { _at++; continue; }
                if (_at + 1 < text.Length && text[_at] == '/' && text[_at + 1] == '/')
                { while (_at < text.Length && text[_at] is not '\n' and not '\r') _at++; continue; }
                if (_at + 1 < text.Length && text[_at] == '/' && text[_at + 1] == '*')
                {
                    int end = text.IndexOf("*/", _at + 2, StringComparison.Ordinal);
                    if (end < 0) throw new InvalidDataException("Unclosed VMF comment.");
                    _at = end + 2; continue;
                }
                break;
            }
        }
    }
}
