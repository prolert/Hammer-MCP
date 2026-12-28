using System.Globalization;
using System.Numerics;
using System.Text;

namespace HammerMcp.Core.Maps;

public sealed record WorkshopEntity(int Id, Dictionary<string, string>? Set = null, float[]? Origin = null,
    VmfConnection[]? AddOutputs = null);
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
    public string Packet { get; private set; } = "";
    private readonly Dictionary<VmfBrush, BrushGeometryMesh> _expected = new(ReferenceEqualityComparer.Instance);
    public int Count => Updated.Count + Created.Count + Removed.Count + Entities.Count;
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new ArgumentException(message);
    }

    private static string Fragment(IEnumerable<VmfBrush> brushes)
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
            if (edit.Origin != null)
            {
                Position(edit.Origin);
                Check(!e.HasBrushes, "Only point entities support origin changes.");
            }
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in edit.Set ?? [])
            {
                Field(pair.Key, 75); Field(pair.Value, 1000, true);
                Check(seen.Add(pair.Key) && pair.Key.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-') &&
                    pair.Key.ToLowerInvariant() is not ("origin" or "id" or "classname" or "hammerid" or "model" or "connections"),
                    "Duplicate or reserved key. Use origin for movement.");
            }
            foreach (var c in edit.AddOutputs ?? [])
            {
                ArgumentNullException.ThrowIfNull(c);
                Field(c.Output, 120); Field(c.Target, 240); Field(c.Input, 240); Field(c.Parameter, 240, true);
                Check(float.IsFinite(c.Delay) && c.Delay is >= 0 and <= 86400 && (c.TimesToFire == -1 || c.TimesToFire > 0),
                    "Expected nonnegative delay and -1 or a positive firing count.");
            }
            Check(seen.Count <= 64 && (edit.AddOutputs?.Length ?? 0) <= 128, "Entity operation too large.");
            var keys = edit.Set?.Where(k => e.KeyValues.GetValueOrDefault(k.Key) != k.Value).ToDictionary();
            var pos = edit.Origin is { } point && e.Origin != new Vector3(point) ? point : null;
            Check(keys is { Count: > 0 } || pos != null || edit.AddOutputs is { Length: > 0 }, "Empty entity edit.");
            plan.Entities.Add(edit with { Set = keys, Origin = pos });
        }
        Check(plan.Count is >= 1 and <= 256, "Batch must contain 1..256 changes.");
        plan.Packet = plan.Encode();
        return plan;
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

        foreach (var b in Updated)
            if (!after.Brushes.TryGetValue(b.Id, out var actual) || !Matches(b, actual, true))
                throw new InvalidDataException($"Brush #{b.Id} did not match the planned faces.");
        var added = after.Brushes.Values.Where(b => !before.Brushes.ContainsKey(b.Id)).ToList();
        if (added.Count != Created.Count || Removed.Any(after.Brushes.ContainsKey) ||
            !after.ChangedBrushes(before).ToHashSet().SetEquals(Updated.Select(b => b.Id).Concat(Removed).Concat(added.Select(b => b.Id))) ||
            !after.ChangedEntities(before).ToHashSet().SetEquals(Entities.Select(e => e.Id)))
            throw new InvalidDataException("Unexpected set of changed brushes or entities.");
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
                !actual.Connections.SequenceEqual(initial.Connections.Concat(e.AddOutputs ?? [])))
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
        foreach (var b in Updated) Solid(b, false);
        foreach (var e in Entities)
        {
            writer.Write(2); writer.Write(e.Id);
            writer.Write(e.Origin == null ? 0 : 1);
            if (e.Origin != null) foreach (var f in e.Origin) writer.Write(f);
            writer.Write(e.Set?.Count ?? 0);
            foreach (var p in e.Set ?? []) { Write(p.Key); Write(p.Value); }
            writer.Write(e.AddOutputs?.Length ?? 0);
            foreach (var c in e.AddOutputs ?? [])
            {
                Write(c.Output); Write(c.Target); Write(c.Input); Write(c.Parameter);
                Write(c.Delay.ToString("G9", CultureInfo.InvariantCulture)); Write(c.TimesToFire.ToString(CultureInfo.InvariantCulture));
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
