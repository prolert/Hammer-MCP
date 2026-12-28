using System.Globalization;
using System.Numerics;
using System.Text;

namespace HammerMcp.Core.Maps;

public sealed record WorkshopEntity(int Id, Dictionary<string, string>? Set = null, float[]? Origin = null,
    VmfConnection[]? AddOutputs = null, VmfConnection[]? ReplaceOutputs = null, string[]? DeleteKeys = null)
{
    internal bool Extended => ReplaceOutputs != null || DeleteKeys is { Length: > 0 };
}
public sealed record WorkshopRequest(string Action = "batch", int[]? BrushIds = null,
    BrushVertexMove[]? Vertices = null, BrushEdgeMove[]? Edges = null,
    BrushVertexSelection[]? Selections = null, double? Grid = null, int[]? NeighborBrushIds = null,
    double Tolerance = 1, string Axes = "xyz", BrushGeometryPoint? PlanePoint = null,
    BrushGeometryPoint? PlaneNormal = null, string? CapMaterial = null,
    string? PrimitivesJson = null, WorkshopEntity[]? Entities = null, float[]? Translate = null);

/// <summary>One verified snapshot becomes one edit packet. Geometry math runs outside Hammer.
/// Only requested brushes need serialization, and no VMF is exported or written to disk.</summary>
public sealed class WorkshopPlan
{
    public List<VmfBrush> Updated { get; } = [];
    public List<VmfBrush> Created { get; } = [];
    public List<int> Removed { get; } = [];
    public List<WorkshopEntity> Entities { get; } = [];
    private readonly List<(string ClassName, WorkshopEntity Edit)> _points = [];
    public int NewEntityCount => _points.Count;
    public int[] CreatedEntityIds { get; private set; } = [];
    public bool NeedsEntityEdit => Entities.Any(e => e.Extended);
    public string Packet { get; private set; } = "";
    private readonly Dictionary<VmfBrush, BrushGeometryMesh> _expected = new(ReferenceEqualityComparer.Instance);
    public int Count => Updated.Count + Created.Count + Removed.Count + Entities.Count + NewEntityCount;
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new ArgumentException(message);
    }

    private readonly Dictionary<int,VmfBrushFace> _materials = [];
    public IReadOnlyCollection<VmfBrushFace> MaterialChanges => _materials.Values;

    public static WorkshopPlan Insert(IReadOnlyList<VmfBrush> solids) => Insert(solids, []);

    public static WorkshopPlan Insert(IReadOnlyList<VmfBrush> solids, IReadOnlyList<VmfEntity> points)
    {
        ArgumentNullException.ThrowIfNull(solids);
        ArgumentNullException.ThrowIfNull(points);
        Check((long)solids.Count + points.Count is >= 1 and <= 256, "Insert 1..256 plain solids and/or point entities.");
        var plan = new WorkshopPlan();
        foreach (var solid in solids)
        {
            Check(solid is { Hidden: false, EntityId: null } && solid.Faces.All(f => !f.HasDisplacement),
                "Only plain visible world solids can be inserted.");
            foreach (var f in solid.Faces) ValidateMaterial(f);
            plan.Created.Add(solid);
        }
        foreach (var e in points)
        {
            ArgumentNullException.ThrowIfNull(e);
            Check(!e.Hidden && !e.HasBrushes && e.Origin.HasValue, "Expected visible point entities with an origin.");
            Field(e.ClassName, 63);
            var name = e.ClassName.ToLowerInvariant();
            Check(name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') &&
                name != "worldspawn" && !name.StartsWith("func_", StringComparison.Ordinal) &&
                !name.StartsWith("trigger_", StringComparison.Ordinal), "Invalid or unsupported point classname.");
            var keys = e.KeyValues.Where(k => k.Key.ToLowerInvariant() is not ("id" or "origin" or "classname"))
                .ToDictionary(k => k.Key, k => k.Value, StringComparer.OrdinalIgnoreCase);
            var origin = e.Origin!.Value;
            var edit = new WorkshopEntity(0, keys, [origin.X, origin.Y, origin.Z], e.Connections.ToArray());
            plan._points.Add((e.ClassName, ValidateEntity(edit,
                new(0, e.ClassName, null, null, false, false, new Dictionary<string, string>()))));
        }
        plan.Packet = plan.Encode();
        return plan;
    }

    private static double[] Axis(string? value)
    {
        Field(value!, 180);
        var tokens = value!.Split([' ', '[', ']'], StringSplitOptions.RemoveEmptyEntries);
        Check(value.StartsWith('[') && value.Count(c => c == ']') == 1 && tokens.Length == 5,
            "Expected [x y z shift] scale.");
        var n = new double[5];
        for (int i = 0; i < 5; i++)
            Check(double.TryParse(tokens[i], NumberStyles.Float, CultureInfo.InvariantCulture, out n[i]) &&
                double.IsFinite(n[i]) && Math.Abs(n[i]) < 1e9, "Invalid texture coordinate.");
        Check(n[0]*n[0]+n[1]*n[1]+n[2]*n[2] > 1e-10 && Math.Abs(n[4]) > 1e-8, "Invalid texture axis or scale.");
        return n;
    }

    private static void ValidateMaterial(VmfBrushFace f)
    {
        Field(f.Material, 220);
        Check(!f.Material.Contains("..") && !f.Material.StartsWith('/') && !f.Material.Contains(':') &&
            !f.Material.Contains('\\'), "Expected a relative Source material name with forward slashes.");
        Axis(f.UAxis);
        Axis(f.VAxis);
    }

    private static bool SameAxes(string? a, string? b) =>
        Axis(a).Zip(Axis(b)).All(p => Math.Abs(p.First - p.Second) <= Math.Max(0.00002, Math.Abs(p.First) * 1e-6));

    public static WorkshopPlan PaintMaterials(IReadOnlyDictionary<int,VmfBrush> brushes, IReadOnlyList<VmfBrushFace> faces)
    {
        Check(faces.Count is >= 1 and <= 256, "Change 1..256 faces.");
        var plan = new WorkshopPlan();
        foreach (var f in faces)
        {
            ValidateMaterial(f);
            Check(plan._materials.TryAdd(f.Id, f), "Duplicate material side.");
        }
        int count = 0;
        foreach (var b in brushes.Values)
        {
            if (!b.Faces.Any(f => plan._materials.ContainsKey(f.Id))) continue;
            Get(brushes, b.Id);
            var modified = b.Faces.ToArray();
            for (int i = 0; i < modified.Length; i++)
            {
                var old = modified[i];
                if (!plan._materials.TryGetValue(old.Id, out var updated)) continue;
                Check(old.Plane == updated.Plane && !updated.HasDisplacement, "Texture edits must retain geometry.");
                Check(!string.Equals(old.Material, updated.Material, StringComparison.OrdinalIgnoreCase) ||
                    !SameAxes(old.UAxis, updated.UAxis) || !SameAxes(old.VAxis, updated.VAxis), "Unchanged material or axes.");
                modified[i] = updated;
                count++;
            }
            plan.Updated.Add(b with { Faces = modified });
        }
        Check(count == faces.Count, "Missing or ambiguous side.");
        plan.Packet = plan.Encode();
        return plan;
    }

    private void VerifyMaterials(LiveScene before, LiveScene after)
    {
        foreach (var b in Updated)
        {
            if (!after.Brushes.TryGetValue(b.Id, out var actual) || actual.Faces.Length != b.Faces.Length)
                throw new InvalidDataException("Material edit changed brush identity.");
            foreach (var f in b.Faces)
            {
                var current = actual.Faces.SingleOrDefault(p => p.Id == f.Id);
                if (current.Id != f.Id || f.Plane != current.Plane ||
                    !before.Polygons[f.Id].AsSpan().SequenceEqual(after.Polygons[f.Id]) ||
                    !string.Equals(f.Material, current.Material, StringComparison.OrdinalIgnoreCase) ||
                    !SameAxes(f.UAxis, current.UAxis) || !SameAxes(f.VAxis, current.VAxis))
                    throw new InvalidDataException($"Face #{f.Id} did not match the requested material, axes or polygon.");
            }
        }
    }

    public static string Fragment(IEnumerable<VmfBrush> brushes)
    {
        var sb = new StringBuilder("versioninfo\n{\n\"mapversion\" \"1\"\n}\nworld\n{\n\"id\" \"1\"\n\"classname\" \"worldspawn\"\n");
        foreach (var b in brushes)
        {
            sb.Append("solid\n{\n\"id\" \"").Append(b.Id).Append("\"\n");
            foreach (var f in b.Faces)
            {
                Field(f.Material, 220);
                sb.Append("side\n{\n\"id\" \"").Append(f.Id).Append("\"\n\"plane\" \"").Append(f.Plane)
                    .Append("\"\n\"material\" \"").Append(f.Material).Append("\"\n\"uaxis\" \"")
                    .Append(f.UAxis).Append("\"\n\"vaxis\" \"").Append(f.VAxis)
                    .Append("\"\n\"rotation\" \"0\"\n\"lightmapscale\" \"16\"\n\"smoothing_groups\" \"0\"\n}\n");
            }
            sb.Append("}\n");
        }
        return sb.Append("}\n").ToString();
    }

    static VmfBrush Get(IReadOnlyDictionary<int, VmfBrush> brushes, int id)
    {
        if (!brushes.TryGetValue(id, out var b) || b.Hidden || b.EntityId != null ||
            b.Faces.Any(f => f.HasDisplacement) || b.Faces.Length is < 4 or > 128)
            throw new ArgumentException($"Expected an ordinary visible world brush, got #{id}.");
        return b;
    }

    public static BrushGeometryMesh Inspect(IReadOnlyDictionary<int, VmfBrush> brushes, int id) =>
        BrushGeometry.Inspect(Fragment([Get(brushes, id)]), id);

    public static WorkshopPlan Build(IReadOnlyDictionary<int, VmfBrush> brushes,
        IReadOnlyDictionary<int, VmfEntity> entities, WorkshopRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var plan = new WorkshopPlan();
        var ids = request.BrushIds ?? [];
        var verts = request.Vertices ?? [];
        var edges = request.Edges ?? [];
        var selections = request.Selections ?? [];
        var neighbors = request.NeighborBrushIds ?? [];
        Check(verts.All(x => x != null) && edges.All(x => x != null) && selections.All(x => x != null) &&
            ids.Length <= 256 && neighbors.Length <= 256 && selections.Length <= 256 && verts.Length + edges.Length <= 32768,
            "Expected bounded arrays of non-null operations.");
        var action = request.Action;
        Check(action is "batch" or "split" or "merge" or "snap" or "align", "Unknown action.");
        Check(action == "batch" || (verts.Length + edges.Length == 0 && request.Translate == null),
            "Use batch for vertex, edge or translation edits.");
        Check(selections.Length == 0 || action is "snap" or "align", "Use selections with snap or align.");
        Check(neighbors.Length == 0 && request.Grid == null || action == "snap", "Grid and neighbor IDs require snap.");
        Check(request.CapMaterial == null || action == "split", "capMaterial requires split.");
        Check(request.PlanePoint == null && request.PlaneNormal == null || action is "split" or "align",
            "Use a plane with split or align.");
        Check(ids.Length == ids.Distinct().Count(), "Duplicate brush IDs.");
        if (action == "batch") Check((ids.Length != 0) == (request.Translate != null), "For batch provide brushIds together with translate.");
        else if (action is "snap" or "align") Check(ids.Length == 0 && selections.Length != 0, "Provide selections for snap or align.");
        else Check(action == "split" ? ids.Length == 1 : ids.Length >= 2, "Split takes one ID and merge at least two.");
        var targets = ids.Concat(verts.Select(v => v.BrushId)).Concat(edges.Select(e => e.BrushId))
            .Concat(selections.Select(s => s.BrushId)).Distinct().ToArray();
        Check(targets.Length <= 256, "Up to 256 brushes per batch.");
        if (targets.Length != 0)
        {
            string text = Fragment(targets.Union(neighbors).Select(id => Get(brushes, id)));
            if (request.Translate is { } offset)
            {
                Position(offset);
                var expanded = verts.ToList();
                foreach (var id in ids)
                    foreach (var v in BrushGeometry.Inspect(Fragment([brushes[id]]), id).Vertices)
                        expanded.Add(new(id, v.Index, new(v.Position.X + offset[0], v.Position.Y + offset[1], v.Position.Z + offset[2])));
                verts = expanded.ToArray();
            }
            var result = action switch
            {
                "batch" => BrushGeometry.Deform(text, verts, edges),
                "snap" => BrushGeometry.Snap(text, selections, request.Grid, neighbors, request.Tolerance, request.Axes),
                "align" => BrushGeometry.Align(text, selections, request.PlanePoint ?? throw new ArgumentException("Supply planePoint."),
                    request.PlaneNormal ?? throw new ArgumentException("Supply planeNormal.")),
                "split" => BrushGeometry.Split(text, ids[0], request.PlanePoint ?? throw new ArgumentException("Supply planePoint."),
                    request.PlaneNormal ?? throw new ArgumentException("Supply planeNormal."), request.CapMaterial),
                _ => BrushGeometry.Merge(text, ids)
            };
            var changed = VmfBrushSnapshot.Parse(new StringReader(result.Text));
            foreach (int id in result.Report.BrushIds)
            {
                var brush = changed.FindUnique(id) ?? throw new InvalidDataException("Edited brush not found.");
                if (action is "merge" or "split") plan.Created.Add(brush);
                else plan.Updated.Add(brush);
            }
            if (action is "merge" or "split")
            {
                var removedSides = ids.SelectMany(id => brushes[id].Faces.Select(f => f.Id)).ToHashSet();
                Check(!entities.Values.SelectMany(e => e.KeyValues).Where(k => k.Key.StartsWith("sides", StringComparison.OrdinalIgnoreCase))
                    .SelectMany(p => p.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    .Any(k => int.TryParse(k, out var side) && removedSides.Contains(side)),
                    "A referenced side would be removed. Use a separate copy and remap references.");
                plan.Removed.AddRange(ids);
            }
        }
        if (request.PrimitivesJson is { } shapes)
        {
            var generated = ProceduralGeometry.Generate(Fragment([]), shapes);
            plan.Created.AddRange(VmfBrushSnapshot.Parse(new StringReader(generated.Text)).Brushes);
        }
        var unique = new HashSet<int>();
        foreach (var edit in request.Entities ?? [])
        {
            ArgumentNullException.ThrowIfNull(edit);
            if (!unique.Add(edit.Id) || !entities.TryGetValue(edit.Id, out var e) || e.Hidden)
                throw new ArgumentException("Expected a visible, unique live entity ID.");
            plan.Entities.Add(ValidateEntity(edit, e));
        }
        Check(plan.Count is >= 1 and <= 256, "Batch must contain 1..256 changes.");
        plan.Packet = plan.Encode();
        return plan;
    }

    private static WorkshopEntity ValidateEntity(WorkshopEntity edit, VmfEntity e)
    {
        if (edit.Origin != null)
        {
            Position(edit.Origin);
            Check(!e.HasBrushes, "Only point entities support origin changes.");
        }
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Key(string key)
        {
            Field(key, 75);
            Check(seen.Add(key) && key.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-') &&
                key.ToLowerInvariant() is not ("origin" or "id" or "classname" or "hammerid" or "model" or "connections"),
                "Duplicate or reserved key. Use origin for movement.");
            Check((e.KeyValues.GetValueOrDefault(key)?.Length ?? 0) <= 1000, "Previous key value is too long.");
        }
        foreach (var pair in edit.Set ?? []) { Key(pair.Key); Field(pair.Value, 1000, true); }
        foreach (var key in edit.DeleteKeys ?? [])
        {
            Key(key);
            Check(e.KeyValues.ContainsKey(key), "Cannot delete a missing property.");
        }
        Check(edit.AddOutputs == null || edit.ReplaceOutputs == null, "Specify either addOutputs or replaceOutputs.");
        Check(edit.ReplaceOutputs == null || !edit.ReplaceOutputs.SequenceEqual(e.Connections), "Output list is unchanged.");
        var outputs = edit.ReplaceOutputs ?? edit.AddOutputs ?? [];
        foreach (var c in outputs)
        {
            ArgumentNullException.ThrowIfNull(c);
            Field(c.Output, 120); Field(c.Target, 240); Field(c.Input, 240); Field(c.Parameter, 240, true);
            Check(float.IsFinite(c.Delay) && c.Delay is >= 0 and <= 86400 && (c.TimesToFire == -1 || c.TimesToFire > 0),
                "Expected nonnegative delay and -1 or a positive firing count.");
        }
        Check(seen.Count <= 64 && outputs.Length <= 128, "Entity operation too large.");
        var keys = edit.Set?.Where(k => e.KeyValues.GetValueOrDefault(k.Key) != k.Value).ToDictionary();
        var pos = edit.Origin is { } point && e.Origin != new Vector3(point) ? point : null;
        Check(keys is { Count: > 0 } || pos != null || edit.Extended || edit.AddOutputs is { Length: > 0 }, "Empty entity edit.");
        return edit with { Set = keys, Origin = pos };
    }

    static void Field(string text, int length, bool empty = false) =>
        Check(text != null && text.Length <= length && (empty || !string.IsNullOrWhiteSpace(text)) &&
            text.All(c => c is >= ' ' and <= '~' and not '"'), "Use bounded printable ASCII fields without quotes for native editing.");
    static void Position(float[] position) => Check(position.Length == 3 && position.All(x => float.IsFinite(x) && Math.Abs(x) <= 65536),
        "Use three finite coordinates within +/-65536.");

    // Compare the actual polygons, including side identity on in-place changes.
    // Hammer chooses the new object and side IDs for insertions.
    public int[] Verify(LiveScene before, LiveScene after)
    {
        static bool Close(Vector3 p, BrushGeometryPoint v) =>
            Vector3.DistanceSquared(p, new Vector3((float)v.X, (float)v.Y, (float)v.Z)) <= 0.125f * 0.125f;
        bool Matches(VmfBrush proposed, VmfBrush actual, bool keepIds)
        {
            if (actual.EntityId != null || actual.Hidden || actual.Faces.Length != proposed.Faces.Length) return false;
            var unused = actual.Faces.ToList();
            foreach (var wanted in _expected[proposed].Faces)
            {
                var vertices = wanted.Polygon;
                int index = unused.FindIndex(f => (!keepIds || f.Id == wanted.SideId) && !f.HasDisplacement &&
                    string.Equals(f.Material, wanted.Material, StringComparison.OrdinalIgnoreCase) &&
                    after.Polygons.TryGetValue(f.Id, out var points) && points.Length == vertices.Count &&
                    vertices.All(v => points.Any(p => Close(p, v))) && points.All(p => vertices.Any(v => Close(p, v))));
                if (index < 0) return false;
                unused.RemoveAt(index);
            }
            return true;
        }

        if (_materials.Count != 0) VerifyMaterials(before, after);
        else foreach (var b in Updated)
            if (!after.Brushes.TryGetValue(b.Id, out var actual) || !Matches(b, actual, true))
                throw new InvalidDataException($"Brush #{b.Id} did not match the planned faces.");
        var added = after.Brushes.Values.Where(b => !before.Brushes.ContainsKey(b.Id)).ToList();
        var newPoints = after.Entities.Values.Where(e => !before.Entities.ContainsKey(e.Id)).ToList();
        if (newPoints.Count != NewEntityCount || added.Count != Created.Count || Removed.Any(after.Brushes.ContainsKey) ||
            !after.ChangedBrushes(before).ToHashSet().SetEquals(Updated.Select(b => b.Id).Concat(Removed).Concat(added.Select(b => b.Id))) ||
            !after.ChangedEntities(before).ToHashSet().SetEquals(Entities.Select(e => e.Id).Concat(newPoints.Select(e => e.Id))))
            throw new InvalidDataException("Unexpected set of changed brushes or entities.");
        var pointIds = new List<int>();
        foreach (var (className, edit) in _points)
        {
            var match = newPoints.Find(p => !p.Hidden && !p.HasBrushes && p.ClassName == className &&
                p.Origin == new Vector3(edit.Origin!) && edit.Set!.All(k => p.KeyValues.GetValueOrDefault(k.Key) == k.Value) &&
                p.Connections.SequenceEqual(edit.AddOutputs!)) ??
                throw new InvalidDataException("Inserted point did not match its planned origin, properties and outputs.");
            pointIds.Add(match.Id);
            newPoints.Remove(match);
        }
        CreatedEntityIds = pointIds.ToArray();
        var result = new List<int>();
        foreach (var b in Created)
        {
            var match = added.Find(a => Matches(b, a, false)) ??
                throw new InvalidDataException("Inserted brush did not match the planned shape or materials.");
            result.Add(match.Id);
            added.Remove(match);
        }
        foreach (var e in Entities)
        {
            var initial = before.Entities[e.Id];
            if (!after.Entities.TryGetValue(e.Id, out var actual) || initial.ClassName != actual.ClassName ||
                (e.Origin != null && actual.Origin != new Vector3(e.Origin)) ||
                (e.Set?.Any(k => actual.KeyValues.GetValueOrDefault(k.Key) != k.Value) ?? false) ||
                (e.DeleteKeys?.Any(actual.KeyValues.ContainsKey) ?? false) ||
                !actual.Connections.SequenceEqual(e.ReplaceOutputs ?? initial.Connections.Concat(e.AddOutputs ?? [])))
                throw new InvalidDataException($"Entity #{e.Id} did not match the planned properties and outputs.");
        }
        return result.ToArray();
    }

    string Encode()
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer, Encoding.UTF8, true);
        void Write(string s) { writer.Write(s.Length); writer.Write(Encoding.ASCII.GetBytes(s)); }
        writer.Write(Count);
        foreach (var b in Updated)
        {
            if (_materials.Count == 0) { Solid(b, false); continue; }
            var changes = b.Faces.Where(f => _materials.ContainsKey(f.Id)).ToArray();
            writer.Write(5); writer.Write(b.Id); writer.Write(changes.Length);
            foreach (var f in changes)
            {
                writer.Write(f.Id); Write(f.Material); Write(f.UAxis!); Write(f.VAxis!);
            }
        }
        foreach (var e in Entities) Entity(e, null);
        foreach (var (className, edit) in _points) Entity(edit, className);

        void Entity(WorkshopEntity e, string? className)
        {
            writer.Write(className != null ? 7 : e.Extended ? 6 : 2); writer.Write(e.Id);
            if (className != null) Write(className);
            writer.Write(e.Origin == null ? 0 : 1);
            if (e.Origin != null) foreach (var f in e.Origin) writer.Write(f);
            writer.Write(e.Set?.Count ?? 0);
            foreach (var p in e.Set ?? []) { Write(p.Key); Write(p.Value); }
            var outputs = e.ReplaceOutputs ?? e.AddOutputs ?? [];
            writer.Write(outputs.Length);
            foreach (var c in outputs)
            {
                Write(c.Output); Write(c.Target); Write(c.Input); Write(c.Parameter);
                Write(c.Delay.ToString("G9", CultureInfo.InvariantCulture)); Write(c.TimesToFire.ToString(CultureInfo.InvariantCulture));
            }
            if (e.Extended)
            {
                writer.Write(e.ReplaceOutputs != null ? 1 : 0);
                writer.Write(e.DeleteKeys?.Length ?? 0);
                foreach (var key in e.DeleteKeys ?? []) Write(key);
            }
        }
        foreach (var b in Created) Solid(b, true);
        foreach (var id in Removed) { writer.Write(4); writer.Write(id); }
        Check(buffer.Length <= 900000, "Split the request into smaller batches.");
        return Convert.ToHexString(buffer.ToArray());

        void Solid(VmfBrush b, bool create)
        {
            Check(b.Faces.Length is >= 4 and <= 128, "Expected 4..128 faces.");
            // Double-precision plane intersections deduplicate corners shared by
            // more than three planes. Single-precision clipping can add tiny edges.
            _expected[b] = BrushGeometry.Inspect(Fragment([b]), b.Id);
            writer.Write(create ? 3 : 1); writer.Write(create ? 0 : b.Id); writer.Write(b.Faces.Length);
            foreach (var face in b.Faces)
            {
                writer.Write(create ? 0 : face.Id);
                var tokens = face.Plane.Split([' ', '(', ')'], StringSplitOptions.RemoveEmptyEntries);
                Check(tokens.Length == 9, "Invalid plane.");
                foreach (var s in tokens)
                {
                    float f = float.Parse(s, CultureInfo.InvariantCulture);
                    Check(float.IsFinite(f) && Math.Abs(f) <= 65536, "Plane is outside supported bounds.");
                    writer.Write(f);
                }
                if (!create) continue;
                Field(face.Material, 220); Field(face.UAxis!, 180); Field(face.VAxis!, 180);
                Write(face.Material); Write(face.UAxis!); Write(face.VAxis!);
            }
        }
    }
}
