using System.Collections.ObjectModel;
using System.Globalization;
using System.Numerics;
using System.Text;

namespace HammerMcp.Core.Maps;

/// <summary>One displacement as row-major base and final world-space vertex grids.</summary>
public sealed record TerrainFace(int SideId, int BrushId, string Material, int Power,
    Vector3[] Base, Vector3[] Points, float[] Alpha)
{
    public int Size => (1 << Power) + 1;
}

/// <summary>
/// Reads displacement grids while retaining the original VMF. Rendering patches only edited offset/alpha
/// row values; all unrelated text, including Hammer++ extensions, remains verbatim.
/// </summary>
public sealed class TerrainDocument
{
    private readonly string _text;
    private readonly Dictionary<int, FaceSource> _sources;

    public IReadOnlyDictionary<int, TerrainFace> Faces { get; }

    /// <summary>A repeated export with identical content can reuse the parsed document.</summary>
    public bool MatchesSource(string text) => string.Equals(_text, text, StringComparison.Ordinal);

    /// <summary>Compare the original and exported solid without applying paste-only restrictions on groups or references.</summary>
    public void VerifyPaintMetadata(TerrainDocument after, int sideId)
    {
        int id = Faces[sideId].BrushId;
        TerrainPatch.VerifyMetadata(Section(this), Section(after), new Dictionary<int, int> { [id] = id });

        string Section(TerrainDocument document)
        {
            var face = document._sources[sideId];
            return "world\n{\n" + document._text[face.SolidStart..face.SolidEnd] + "\n}\n";
        }
    }

    private TerrainDocument(string text, Dictionary<int, FaceSource> sources)
    {
        _text = text;
        _sources = sources;
        Faces = new ReadOnlyDictionary<int, TerrainFace>(sources.ToDictionary(p => p.Key, p => p.Value.Face));
    }

    public static TerrainDocument Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var root = new Parser(text).Parse();
        if (root.Children.Count == 0) throw Invalid("VMF has no blocks.");
        var sources = new Dictionary<int, FaceSource>();
        foreach (var solid in Descendants(root).Where(b => b.Name == "solid"))
        {
            var sides = solid.Children.Where(b => b.Name == "side").ToArray();
            if (!sides.Any(s => s.Children.Any(b => b.Name == "dispinfo"))) continue;
            var brushId = Integer(text, Required(solid, "id"));
            if (brushId <= 0) throw Invalid("Brush id must be positive.");
            ConvexSolid? convex = null;
            for (var index = 0; index < sides.Length; index++)
            {
                var side = sides[index];
                var displacement = Child(side, "dispinfo");
                if (displacement is null) continue;
                var id = Integer(text, Required(side, "id"));
                if (id <= 0 || sources.ContainsKey(id)) throw Invalid("Displacement side ids must be unique and positive.");
                var material = Text(text, Required(side, "material"));
                if (material.Length == 0) throw Invalid("Displacement material is missing.");
                ValidatePlane(Span(text, Required(side, "plane")));
                var power = Integer(text, Required(displacement, "power"));
                if (power is < 2 or > 4) throw Invalid("Displacement power must be 2, 3 or 4.");
                int size = (1 << power) + 1, count = size * size;
                var startText = Span(text, Required(displacement, "startposition")).Trim();
                if (startText.Length < 2 || startText[0] != '[' || startText[^1] != ']') throw Invalid("Invalid displacement startposition.");
                var start = new Vector3(Numbers(startText[1..^1], 3));
                Vector3[] corners;
                if (Child(side, "vertices_plus") is { } vertices)
                {
                    if (vertices.Values.Count != 4 || vertices.Values.Any(v => v.Key != "v") || vertices.Children.Count != 0)
                        throw Invalid("Displacements require four vertices_plus corners.");
                    corners = vertices.Values.Select(v => new Vector3(Numbers(Span(text, v), 3))).ToArray();
                }
                else
                {
                    convex ??= ConvexSolid.FromBrush(new VmfBrush(brushId, null, "", false,
                        sides.Select(s => new VmfBrushFace(Integer(text, Required(s, "id")), Text(text, Required(s, "plane")), "")).ToArray(), default, default))
                        ?? throw Invalid("Brush planes do not form a closed convex solid.");
                    var polygon = convex.Faces[index];
                    corners = polygon.Where((p, i) => Vector3.Distance(p, polygon[(i + 1) % polygon.Length]) > 0.05f).ToArray();
                    if (corners.Length != 4) throw Invalid("Displacements require a quadrilateral base.");
                }
                var first = 0;
                for (var i = 1; i < 4; i++)
                    if (Vector3.DistanceSquared(start, corners[i]) < Vector3.DistanceSquared(start, corners[first])) first = i;
                if (Vector3.DistanceSquared(start, corners[first]) > 0.0625f) throw Invalid("startposition does not match a base corner.");
                corners = Enumerable.Range(0, 4).Select(i => corners[(first + i) % 4]).ToArray();
                ValidateCorners(corners);
                var normals = Rows(displacement, "normals", size, required: true)!;
                var distances = Rows(displacement, "distances", size, required: true)!;
                var offsets = Rows(displacement, "offsets", size, required: false);
                var alphas = Rows(displacement, "alphas", size, required: true)!;
                var basePoints = new Vector3[count];
                var points = new Vector3[count];
                var offsetPoints = new Vector3[count];
                var alpha = new float[count];
                for (var row = 0; row < size; row++)
                {
                    var n = Numbers(Span(text, normals[row]), size * 3);
                    var d = Numbers(Span(text, distances[row]), size);
                    var o = offsets is null ? new float[size * 3] : Numbers(Span(text, offsets[row]), size * 3);
                    var a = Numbers(Span(text, alphas[row]), size);
                    for (var col = 0; col < size; col++)
                    {
                        var at = row * size + col;
                        float r = (float)row / (size - 1), c = (float)col / (size - 1);
                        basePoints[at] = Vector3.Lerp(Vector3.Lerp(corners[0], corners[1], r), Vector3.Lerp(corners[3], corners[2], r), c);
                        offsetPoints[at] = new(o.AsSpan(col * 3, 3));
                        // Elevation is editor metadata; the compiler's displacement uses normals * distances + offsets.
                        points[at] = basePoints[at] + (new Vector3(n.AsSpan(col * 3, 3)) * d[col] + offsetPoints[at]);
                        if (!Finite(points[at]) || a[col] is < 0 or > 255) throw Invalid("Invalid displacement point or alpha.");
                        alpha[at] = a[col];
                    }
                }
                var face = new TerrainFace(id, brushId, material, power, basePoints, points, alpha);
                sources.Add(id, new(face, (Vector3[])basePoints.Clone(), (Vector3[])points.Clone(), (float[])alpha.Clone(),
                    offsetPoints, displacement, offsets, alphas, Child(displacement, "normals")!, solid.Start, solid.Close + 1));
            }
        }
        return new(text, sources);
    }

    /// <summary>
    /// Writes requested final world points through offsets, preserving normals and distances at the same power.
    /// Power changes rebuild standard grids and require uniform triangle tags and unrestricted allowed vertices.
    /// </summary>
    public string Render(IReadOnlyDictionary<int, TerrainFace> changes) => Render(changes, out _);

    /// <summary>
    /// Parse the newly serialized solids, including their unedited sides. All other text is copied verbatim
    /// from this same parsed source. Return the complete face set for map-wide seam validation.
    /// </summary>
    public (string Text, IReadOnlyDictionary<int, TerrainFace> Faces) RenderChecked(IReadOnlyDictionary<int, TerrainFace> changes)
    {
        string text = Render(changes, out var patches);
        if (patches.Count == 0) return (text, Faces);
        var solids = changes.Keys.Select(id => (_sources[id].SolidStart, _sources[id].SolidEnd))
            .Distinct().OrderBy(x => x.SolidStart);
        var excerpt = new StringBuilder();
        int at = 0, shift = 0, previousEnd = 0;
        foreach (var (start, end) in solids)
        {
            if (start < previousEnd) throw Invalid("Overlapping solids.");
            previousEnd = end;
            int shiftedStart = start + shift;
            while (at < patches.Count && patches[at].Start < end)
            {
                var patch = patches[at++];
                if (patch.Start <= start || patch.Start + patch.Length >= end)
                    throw Invalid("Terrain patch outside the selected solid.");
                shift += patch.Text.Length - patch.Length;
            }
            excerpt.Append(text, shiftedStart, end + shift - shiftedStart).Append('\n');
        }
        if (at != patches.Count) throw Invalid("Unverified terrain patch.");
        var reparsed = Parse(excerpt.ToString());
        var faces = new Dictionary<int, TerrainFace>(Faces);
        foreach (var (id, face) in reparsed.Faces)
        {
            if (!faces.TryGetValue(id, out var original) || original.BrushId != face.BrushId)
                throw Invalid("Serialized terrain changed an ID.");
            faces[id] = face;
        }
        foreach (var (id, expected) in changes)
            if (!reparsed.Faces.TryGetValue(id, out var actual) || !TerrainPatch.Equivalent(expected, actual, .01f))
                throw Invalid($"Serialization changed the staged surface of side {id}.");
        return (text, faces);
    }

    private string Render(IReadOnlyDictionary<int, TerrainFace> changes, out List<Patch> patches)
    {
        ArgumentNullException.ThrowIfNull(changes);
        patches = [];
        foreach (var (id, face) in changes)
        {
            if (!_sources.TryGetValue(id, out var source)) throw new KeyNotFoundException($"No displacement side {id}.");
            ArgumentNullException.ThrowIfNull(face);
            if (face.Power != source.Face.Power)
            {
                RenderPower(patches, source, face);
                continue;
            }
            int size = source.Face.Size, count = size * size;
            if (face.SideId != id || face.BrushId != source.Face.BrushId || face.Material != source.Face.Material ||
                face.Base is null || !face.Base.AsSpan().SequenceEqual(source.Base) ||
                face.Points is null || face.Points.Length != count || face.Alpha is null || face.Alpha.Length != count)
                throw new ArgumentException("Terrain changes must retain ids, material, base geometry and grid dimensions.", nameof(changes));
            if (face.Points.Any(p => !Finite(p)) || face.Alpha.Any(a => !float.IsFinite(a) || a is < 0 or > 255))
                throw new ArgumentException("Terrain points must be finite and alpha must be between 0 and 255.", nameof(changes));
            var changedRows = new bool[size];
            for (var row = 0; row < size; row++)
            {
                int start = row * size;
                changedRows[row] = !face.Points.AsSpan(start, size).SequenceEqual(source.Points.AsSpan(start, size));
                if (!face.Alpha.AsSpan(start, size).SequenceEqual(source.Alpha.AsSpan(start, size)))
                    ReplaceValue(patches, source.Alphas[row], string.Join(' ', face.Alpha.AsSpan(start, size).ToArray().Select(Format)));
            }
            if (!changedRows.Any(b => b)) continue;
            var rows = new string[size];
            for (var row = 0; row < size; row++)
                if (changedRows[row] || source.Offsets is null)
                {
                    var values = new string[size * 3];
                    for (var col = 0; col < size; col++)
                    {
                        int at = row * size + col;
                        var offset = source.OriginalOffsets[at] + (face.Points[at] - source.Points[at]);
                        if (!Finite(offset)) throw new ArgumentException("Terrain offset exceeds the finite coordinate range.", nameof(changes));
                        values[col * 3] = Format(offset.X);
                        values[col * 3 + 1] = Format(offset.Y);
                        values[col * 3 + 2] = Format(offset.Z);
                    }
                    rows[row] = string.Join(' ', values);
                    if (source.Offsets is { } offsets) ReplaceValue(patches, offsets[row], rows[row]);
                }
            if (source.Offsets is null) patches.Add(InsertOffsets(source, rows));
        }
        if (patches.Count == 0) return _text;
        patches.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        var result = new StringBuilder(_text.Length);
        var cursor = 0;
        foreach (var patch in patches)
        {
            if (patch.Start < cursor) throw new InvalidOperationException("Overlapping terrain patches.");
            result.Append(_text, cursor, patch.Start - cursor).Append(patch.Text);
            cursor = patch.Start + patch.Length;
        }
        return result.Append(_text, cursor, _text.Length - cursor).ToString();
    }

    /// <summary>Bilinearly resamples final world points and blend alpha to power 2, 3 or 4.</summary>
    public static TerrainFace Resample(TerrainFace face, int power)
    {
        ArgumentNullException.ThrowIfNull(face);
        if (power is < 2 or > 4) throw new ArgumentOutOfRangeException(nameof(power), "Displacement power must be 2, 3 or 4.");
        ValidateFace(face);
        int size = (1 << power) + 1, count = size * size;
        var points = new Vector3[count];
        var alpha = new float[count];
        for (var row = 0; row < size; row++)
            for (var col = 0; col < size; col++)
            {
                var (a, b, c, d, r, s) = SampleIndices(face.Size, size, row, col);
                points[row * size + col] = Vector3.Lerp(Vector3.Lerp(face.Points[a], face.Points[b], r), Vector3.Lerp(face.Points[c], face.Points[d], r), s);
                alpha[row * size + col] = float.Lerp(float.Lerp(face.Alpha[a], face.Alpha[b], r), float.Lerp(face.Alpha[c], face.Alpha[d], r), s);
            }
        return face with { Power = power, Base = BaseGrid(face.Base[0], face.Base[(face.Size - 1) * face.Size], face.Base[^1], face.Base[face.Size - 1], size), Points = points, Alpha = alpha };
    }

    private void RenderPower(List<Patch> patches, FaceSource source, TerrainFace face)
    {
        // Unknown grids can encode multiblend weights, subdivision data or future Hammer++ metadata.
        // A power change must never retain such a grid at an incompatible resolution.
        string[] supported = ["normals", "distances", "offsets", "offset_normals", "alphas", "triangle_tags", "allowed_verts"];
        foreach (var child in source.Displacement.Children)
            if (!supported.Contains(child.Name, StringComparer.Ordinal))
                throw new NotSupportedException($"Cannot change power with displacement channel '{child.Name}'.");
        ValidateFace(face);
        if (face.SideId != source.Face.SideId || face.BrushId != source.Face.BrushId || face.Material != source.Face.Material)
            throw new ArgumentException("Terrain changes must retain ids and material.", nameof(face));
        int size = face.Size, oldSize = source.Face.Size;
        var expectedBase = BaseGrid(source.Base[0], source.Base[(oldSize - 1) * oldSize], source.Base[^1], source.Base[oldSize - 1], size);
        if (!face.Base.AsSpan().SequenceEqual(expectedBase)) throw new ArgumentException("Terrain changes must retain the base quadrilateral.", nameof(face));
        var normals = ReadVectorGrid(source.Displacement, "normals", oldSize);
        var distances = ReadScalarGrid(source.Displacement, "distances", oldSize);
        var normalRows = new string[size];
        var distanceRows = new string[size];
        var offsetRows = new string[size];
        var alphaRows = new string[size];
        for (var row = 0; row < size; row++)
        {
            var n = new List<string>(size * 3);
            var d = new List<string>(size);
            var o = new List<string>(size * 3);
            var a = new List<string>(size);
            for (var col = 0; col < size; col++)
            {
                var (i, j, k, l, r, s) = SampleIndices(oldSize, size, row, col);
                var normal = Vector3.Lerp(Vector3.Lerp(normals[i], normals[j], r), Vector3.Lerp(normals[k], normals[l], r), s);
                if (normal.LengthSquared() > 1e-12f) normal = Vector3.Normalize(normal);
                var distance = float.Lerp(float.Lerp(distances[i], distances[j], r), float.Lerp(distances[k], distances[l], r), s);
                var at = row * size + col;
                var offset = (face.Points[at] - face.Base[at]) - normal * distance;
                AddVector(n, normal);
                d.Add(Format(distance));
                AddVector(o, offset);
                a.Add(Format(face.Alpha[at]));
            }
            normalRows[row] = string.Join(' ', n);
            distanceRows[row] = string.Join(' ', d);
            offsetRows[row] = string.Join(' ', o);
            alphaRows[row] = string.Join(' ', a);
        }
        // Restrict triangle tags to a uniform value. Resampling painted holes or mixed flags needs an explicit policy.
        if (Child(source.Displacement, "triangle_tags") is { } tags)
        {
            var rows = Rows(source.Displacement, "triangle_tags", oldSize - 1, required: true)!;
            float? tag = null;
            foreach (var value in rows)
                foreach (var number in Numbers(Span(_text, value), (oldSize - 1) * 2))
                {
                    if (number != MathF.Truncate(number) || number is < 0 or > 65535) throw Invalid("Invalid triangle tag.");
                    if (tag is { } original && original != number) throw new NotSupportedException("Power changes require uniform triangle tags; mixed tags and holes are not resampled.");
                    tag = number;
                }
            ReplaceRows(patches, tags, Enumerable.Repeat(string.Join(' ', Enumerable.Repeat(Format(tag!.Value), (size - 1) * 2)), size - 1).ToArray());
        }
        if (Child(source.Displacement, "allowed_verts") is { } allowed)
        {
            if (allowed.Children.Count != 0 || allowed.Values.Count != 1 || allowed.Values[0].Key != "10" ||
                Numbers(Span(_text, allowed.Values[0]), 10).Any(n => n != -1))
                throw new NotSupportedException("Power changes require unrestricted allowed_verts (ten -1 words).");
        }
        if (Child(source.Displacement, "offset_normals") is { } offsetNormals)
        {
            var old = ReadVectorGrid(source.Displacement, "offset_normals", oldSize);
            var rows = new string[size];
            for (var row = 0; row < size; row++)
            {
                var values = new List<string>(size * 3);
                for (var col = 0; col < size; col++)
                {
                    var (i, j, k, l, r, s) = SampleIndices(oldSize, size, row, col);
                    var normal = Vector3.Lerp(Vector3.Lerp(old[i], old[j], r), Vector3.Lerp(old[k], old[l], r), s);
                    if (normal.LengthSquared() > 1e-12f) normal = Vector3.Normalize(normal);
                    AddVector(values, normal);
                }
                rows[row] = string.Join(' ', values);
            }
            ReplaceRows(patches, offsetNormals, rows);
        }
        ReplaceValue(patches, Required(source.Displacement, "power"), face.Power.ToString(CultureInfo.InvariantCulture));
        ReplaceRows(patches, source.Normals, normalRows);
        ReplaceRows(patches, Child(source.Displacement, "distances")!, distanceRows);
        ReplaceRows(patches, Child(source.Displacement, "alphas")!, alphaRows);
        if (Child(source.Displacement, "offsets") is { } offsets) ReplaceRows(patches, offsets, offsetRows);
        else patches.Add(InsertOffsets(source, offsetRows));
    }

    private static void ValidateFace(TerrainFace face)
    {
        if (face.Power is < 2 or > 4 || face.Base is null || face.Points is null || face.Alpha is null ||
            face.Base.Length != face.Size * face.Size || face.Points.Length != face.Base.Length || face.Alpha.Length != face.Base.Length ||
            face.Base.Any(p => !Finite(p)) || face.Points.Any(p => !Finite(p)) || face.Alpha.Any(a => !float.IsFinite(a) || a is < 0 or > 255))
            throw new ArgumentException("Terrain grids must have valid power, matching finite coordinates, and alpha between 0 and 255.", nameof(face));
    }

    private static Vector3[] BaseGrid(Vector3 a, Vector3 b, Vector3 c, Vector3 d, int size)
    {
        var points = new Vector3[size * size];
        for (var row = 0; row < size; row++)
            for (var col = 0; col < size; col++)
            {
                float r = (float)row / (size - 1), s = (float)col / (size - 1);
                points[row * size + col] = Vector3.Lerp(Vector3.Lerp(a, b, r), Vector3.Lerp(d, c, r), s);
            }
        return points;
    }

    private static (int A, int B, int C, int D, float R, float S) SampleIndices(int oldSize, int newSize, int row, int col)
    {
        float r = (float)row * (oldSize - 1) / (newSize - 1), s = (float)col * (oldSize - 1) / (newSize - 1);
        int r0 = Math.Min((int)r, oldSize - 2), c0 = Math.Min((int)s, oldSize - 2), a = r0 * oldSize + c0;
        return (a, a + oldSize, a + 1, a + oldSize + 1, r - r0, s - c0);
    }

    private Vector3[] ReadVectorGrid(Block displacement, string name, int size)
    {
        var rows = Rows(displacement, name, size, required: true)!;
        var grid = new Vector3[size * size];
        for (var row = 0; row < size; row++)
        {
            var numbers = Numbers(Span(_text, rows[row]), size * 3);
            for (var col = 0; col < size; col++) grid[row * size + col] = new(numbers.AsSpan(col * 3, 3));
        }
        return grid;
    }

    private float[] ReadScalarGrid(Block displacement, string name, int size)
    {
        var rows = Rows(displacement, name, size, required: true)!;
        var grid = new float[size * size];
        for (var row = 0; row < size; row++) Numbers(Span(_text, rows[row]), size).CopyTo(grid, row * size);
        return grid;
    }

    private static void AddVector(List<string> values, Vector3 v)
    {
        if (!Finite(v)) throw new ArgumentException("Resampled terrain offset is not finite.");
        values.Add(Format(v.X)); values.Add(Format(v.Y)); values.Add(Format(v.Z));
    }

    private void ReplaceRows(List<Patch> patches, Block block, string[] rows)
    {
        var newline = _text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var indent = Indent(block.Start);
        var rowIndent = block.Values.Count > 0 ? Indent(block.Values[0].Start) : indent + "\t";
        var body = new StringBuilder(newline);
        for (var row = 0; row < rows.Length; row++)
            body.Append(rowIndent).Append("\"row").Append(row).Append("\" \"").Append(rows[row]).Append('"').Append(newline);
        body.Append(indent);
        patches.Add(new(block.Open + 1, block.Close - block.Open - 1, body.ToString()));
    }

    private Patch InsertOffsets(FaceSource source, string[] rows)
    {
        var newline = _text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var indent = Indent(source.Normals.Start);
        var rowIndent = source.Normals.Values.Count > 0 ? Indent(source.Normals.Values[0].Start) : indent + "\t";
        var line = _text.LastIndexOf('\n', Math.Max(0, source.Displacement.Close - 1)) + 1;
        var onOwnLine = _text.AsSpan(line, source.Displacement.Close - line).Trim().Length == 0;
        var insertion = onOwnLine ? line : source.Displacement.Close;
        var block = new StringBuilder();
        if (!onOwnLine) block.Append(newline);
        block.Append(indent).Append("offsets").Append(newline).Append(indent).Append('{').Append(newline);
        for (var row = 0; row < rows.Length; row++)
            block.Append(rowIndent).Append("\"row").Append(row).Append("\" \"").Append(rows[row]).Append('"').Append(newline);
        block.Append(indent).Append('}').Append(newline);
        return new(insertion, 0, block.ToString());
    }

    private string Indent(int at)
    {
        var line = _text.LastIndexOf('\n', Math.Max(0, at - 1)) + 1;
        var span = _text.AsSpan(line, at - line);
        return span.Trim().Length == 0 ? span.ToString() : "\t";
    }

    private static void ReplaceValue(List<Patch> patches, Value value, string replacement) => patches.Add(new(value.Content, value.Length, replacement));
    private static string Format(float n) => n.ToString("R", CultureInfo.InvariantCulture);
    private static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
    private static string Text(string text, Value value) => Span(text, value).ToString();
    private static ReadOnlySpan<char> Span(string text, Value value) => text.AsSpan(value.Content, value.Length);
    private static int Integer(string text, Value value) => int.TryParse(Span(text, value), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)
        ? n : throw Invalid($"Invalid integer in {value.Key}.");

    private static Value Required(Block block, string key)
    {
        Value? found = null;
        foreach (var value in block.Values)
            if (value.Key == key)
            {
                if (found is not null) throw Invalid($"Duplicate {key} value.");
                found = value;
            }
        return found ?? throw Invalid($"Missing {key} value.");
    }

    private static Block? Child(Block block, string name)
    {
        Block? found = null;
        foreach (var child in block.Children)
            if (child.Name == name)
            {
                if (found is not null) throw Invalid($"Duplicate {name} block.");
                found = child;
            }
        return found;
    }

    private static Value[]? Rows(Block displacement, string name, int size, bool required)
    {
        var block = Child(displacement, name);
        if (block is null) return required ? throw Invalid($"Missing {name} block.") : null;
        if (block.Children.Count != 0 || block.Values.Count != size) throw Invalid($"Incomplete {name} grid.");
        var rows = new Value[size];
        foreach (var value in block.Values)
        {
            if (!value.Key.StartsWith("row", StringComparison.Ordinal) ||
                !int.TryParse(value.Key.AsSpan(3), NumberStyles.None, CultureInfo.InvariantCulture, out var row) ||
                row < 0 || row >= size || rows[row] is not null) throw Invalid($"Invalid {name} row.");
            rows[row] = value;
        }
        if (rows.Any(r => r is null)) throw Invalid($"Incomplete {name} grid.");
        return rows;
    }

    private static float[] Numbers(ReadOnlySpan<char> text, int count)
    {
        var numbers = new float[count];
        var at = 0;
        for (var i = 0; i < count; i++)
        {
            while (at < text.Length && char.IsWhiteSpace(text[at])) at++;
            var start = at;
            while (at < text.Length && !char.IsWhiteSpace(text[at])) at++;
            if (start == at || !float.TryParse(text[start..at], NumberStyles.Float, CultureInfo.InvariantCulture, out numbers[i]) || !float.IsFinite(numbers[i]))
                throw Invalid("Invalid or incomplete displacement numeric row.");
        }
        if (text[at..].Trim().Length != 0) throw Invalid("Displacement row has too many numbers.");
        return numbers;
    }

    private static void ValidateCorners(Vector3[] corners)
    {
        var normal = Vector3.Cross(corners[1] - corners[0], corners[3] - corners[0]);
        if (!Finite(normal) || normal.LengthSquared() < 1e-8f) throw Invalid("Degenerate displacement base.");
        normal = Vector3.Normalize(normal);
        if (MathF.Abs(Vector3.Dot(corners[2] - corners[0], normal)) > 0.25f) throw Invalid("Nonplanar displacement base.");
        for (var i = 0; i < 4; i++)
            if (Vector3.Dot(Vector3.Cross(corners[(i + 1) % 4] - corners[i], corners[(i + 2) % 4] - corners[(i + 1) % 4]), normal) <= 1e-6f)
                throw Invalid("Nonconvex displacement base.");
    }

    private static void ValidatePlane(ReadOnlySpan<char> text)
    {
        Span<Vector3> points = stackalloc Vector3[3];
        for (var i = 0; i < 3; i++)
        {
            text = text.TrimStart();
            if (text.Length == 0 || text[0] != '(') throw Invalid("Invalid side plane.");
            var close = text.IndexOf(')');
            if (close < 0) throw Invalid("Incomplete side plane.");
            points[i] = new(Numbers(text[1..close], 3));
            text = text[(close + 1)..];
        }
        var normal = Vector3.Cross(points[1] - points[0], points[2] - points[0]);
        if (text.Trim().Length != 0 || !Finite(normal) || normal.LengthSquared() < 1e-8f) throw Invalid("Degenerate side plane.");
    }

    private static IEnumerable<Block> Descendants(Block block)
    {
        foreach (var child in block.Children)
        {
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }

    private static InvalidDataException Invalid(string detail) => new("Malformed or unsupported VMF terrain: " + detail);
    private sealed record FaceSource(TerrainFace Face, Vector3[] Base, Vector3[] Points, float[] Alpha,
        Vector3[] OriginalOffsets, Block Displacement, Value[]? Offsets, Value[] Alphas, Block Normals,
        int SolidStart, int SolidEnd);
    private sealed record Patch(int Start, int Length, string Text);
    private sealed record Value(string Key, int Start, int Content, int Length);
    private sealed class Block(string name, int start)
    {
        public string Name { get; } = name;
        public int Start { get; } = start;
        public int Open { get; set; }
        public int Close { get; set; }
        public List<Value> Values { get; } = [];
        public List<Block> Children { get; } = [];
    }

    private sealed class Parser(string text)
    {
        private int _at;
        private readonly record struct Token(int Start, int Content, int Length, char Kind);

        public Block Parse()
        {
            var root = new Block("", 0);
            ReadBody(root, 0);
            return root;
        }

        private void ReadBody(Block block, int depth)
        {
            if (depth > 128) throw Invalid("VMF nesting is too deep.");
            while (true)
            {
                var key = Next();
                if (key.Kind == '\0')
                {
                    if (depth != 0) throw Invalid("Unclosed VMF block.");
                    return;
                }
                if (key.Kind == '}')
                {
                    if (depth == 0) throw Invalid("Unexpected closing brace.");
                    block.Close = key.Start;
                    return;
                }
                if (key.Kind == '{') throw Invalid("Block name is missing.");
                var value = Next();
                var name = text.Substring(key.Content, key.Length);
                if (value.Kind == '{')
                {
                    var child = new Block(name, key.Start) { Open = value.Start };
                    block.Children.Add(child);
                    ReadBody(child, depth + 1);
                }
                else if (value.Kind is 's' or 'q')
                {
                    if (depth == 0) throw Invalid("Top-level VMF keyvalue is not a block.");
                    block.Values.Add(new(name, key.Start, value.Content, value.Length));
                }
                else throw Invalid("VMF keyvalue or block body is missing.");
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
            var start = _at;
            var ch = text[_at++];
            if (ch is '{' or '}') return new(start, start, 1, ch);
            if (ch == '"')
            {
                var content = _at;
                while (_at < text.Length)
                {
                    ch = text[_at++];
                    if (ch == '"') return new(start, content, _at - content - 1, 'q');
                    if (ch == '\\' && _at < text.Length && text[_at] is '"' or '\\') _at++;
                }
                throw Invalid("Unterminated quoted VMF value.");
            }
            while (_at < text.Length && !char.IsWhiteSpace(text[_at]) && text[_at] is not ('{' or '}' or '"')) _at++;
            return new(start, start, _at - start, 's');
        }
    }
}
