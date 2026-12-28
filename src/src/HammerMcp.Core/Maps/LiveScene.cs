using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Text;

namespace HammerMcp.Core.Maps;

/// <summary>Versioned, immutable-by-convention live brush polygons and entity data. No native pointers cross the pipe.</summary>
public sealed class LiveScene
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    public string Revision { get; }
    public IReadOnlyDictionary<int, VmfBrush> Brushes { get; }
    public IReadOnlyDictionary<int, VmfEntity> Entities { get; }
    public IReadOnlyDictionary<int, Vector3[]> Polygons { get; }

    private LiveScene(string revision, Dictionary<int, VmfBrush> brushes,
        Dictionary<int, VmfEntity> entities, Dictionary<int, Vector3[]> polygons) =>
        (Revision, Brushes, Entities, Polygons) = (revision, brushes, entities, polygons);

    // A reconnect or a competing reader can force a full frame. Object
    // references alone do not describe what changed in that case.
    public int[] ChangedBrushes(LiveScene before) => Changed(before.Brushes, Brushes, (a, b) =>
        a.ClassName == b.ClassName && a.Hidden == b.Hidden && a.EntityId == b.EntityId && a.SameGeometry(b) &&
        a.Faces.All(f => before.Polygons[f.Id].AsSpan().SequenceEqual(Polygons[f.Id])));

    public int[] ChangedEntities(LiveScene before) => Changed(before.Entities, Entities, (a, b) =>
        a.ClassName == b.ClassName && a.Hidden == b.Hidden && a.HasBrushes == b.HasBrushes &&
        a.Origin == b.Origin && a.Connections.SequenceEqual(b.Connections) && a.KeyValues.Count == b.KeyValues.Count &&
        a.KeyValues.All(k => b.KeyValues.TryGetValue(k.Key, out string? value) && value == k.Value));

    private static int[] Changed<T>(IReadOnlyDictionary<int, T> a, IReadOnlyDictionary<int, T> b,
        Func<T, T, bool> equivalent) where T : class => ReferenceEquals(a, b) ? [] : a.Keys.Union(b.Keys)
        .Where(id => !a.TryGetValue(id, out var first) || !b.TryGetValue(id, out var second) ||
            !ReferenceEquals(first, second) && !equivalent(first, second)).Order().ToArray();

    public static LiveScene Decode(LiveScene? previous, string revision, bool delta, int brushCount,
        int entityCount, int changed, string removed, string data)
    {
        if (revision is null || revision.Length is < 1 or > 80 || revision.Any(char.IsControl) ||
            brushCount is < 0 or > 100000 || entityCount is < 0 or > 100000 ||
            changed < 0 || changed > brushCount + entityCount || data is null || removed is null ||
            data.Length > 256_000_000 || data.Length % 2 != 0 || removed.Length > 200000 * 16 || removed.Length % 16 != 0 ||
            delta && previous == null || !delta && (removed.Length != 0 || changed != brushCount + entityCount))
            throw Invalid();
        if (delta && changed == 0 && removed.Length == 0)
        {
            if (data.Length != 0 || brushCount != previous!.Brushes.Count || entityCount != previous.Entities.Count ||
                revision != previous.Revision) throw Invalid();
            return previous;
        }
        if (delta && revision == previous!.Revision) throw Invalid();

        var brushes = delta ? new Dictionary<int, VmfBrush>(previous!.Brushes) : new(brushCount);
        var entities = delta ? new Dictionary<int, VmfEntity>(previous!.Entities) : new(entityCount);
        var polygons = delta ? new Dictionary<int, Vector3[]>(previous!.Polygons) : [];
        var seen = new HashSet<(int Kind, int Id)>();
        try
        {
            var deleted = new Reader(Convert.FromHexString(removed));
            while (!deleted.Empty)
            {
                int kind = deleted.Int(), id = deleted.Id();
                if (!seen.Add((kind, id))) throw Invalid();
                if (kind == 1)
                {
                    if (!brushes.Remove(id, out var old)) throw Invalid();
                    foreach (var face in old.Faces) polygons.Remove(face.Id);
                }
                else if (kind != 2 || !entities.Remove(id)) throw Invalid();
            }
            var r = new Reader(Convert.FromHexString(data));
            // Defer polygon ownership until all replacement brushes are read. Side
            // IDs can legitimately migrate from one replaced solid to another.
            var replacements = new Dictionary<int, Vector3[]>();
            for (int record = 0; record < changed; ++record)
            {
                int kind = r.Int(), id = r.Id();
                bool withOutputs = kind == 3;
                if (withOutputs) kind = 2;
                if (!seen.Add((kind, id))) throw Invalid();
                if (kind == 1)
                {
                    bool hidden = r.Bool();
                    int owner = r.Int(), n = r.Count(1, 512);
                    if (owner < 0) throw Invalid();
                    var faces = new VmfBrushFace[n];
                    var lo = new Vector3(float.PositiveInfinity);
                    var hi = new Vector3(float.NegativeInfinity);
                    for (int i = 0; i < n; ++i)
                    {
                        int side = r.Id();
                        bool displacement = r.Bool();
                        string material = r.Text(1040, false);
                        var a = r.Vector(); var b = r.Vector(); var c = r.Vector();
                        lo = Vector3.Min(lo, Vector3.Min(a, Vector3.Min(b, c)));
                        hi = Vector3.Max(hi, Vector3.Max(a, Vector3.Max(b, c)));
                        string u = r.Axis(), v = r.Axis();
                        int vertices = r.Count(3, 512);
                        var polygon = new Vector3[vertices];
                        for (int j = 0; j < vertices; ++j) polygon[j] = r.Vector();
                        if (!replacements.TryAdd(side, polygon)) throw Invalid();
                        faces[i] = new(side, $"{Point(a)} {Point(b)} {Point(c)}", material)
                        { HasDisplacement = displacement, UAxis = u, VAxis = v };
                    }
                    if (brushes.TryGetValue(id, out var old))
                        foreach (var face in old.Faces) polygons.Remove(face.Id);
                    brushes[id] = new(id, owner == 0 ? null : owner, "worldspawn", hidden, faces,
                        new(lo.X, lo.Y, lo.Z), new(hi.X, hi.Y, hi.Z));
                }
                else if (kind == 2)
                {
                    bool hidden = r.Bool(), hasBrushes = r.Bool();
                    var origin = r.Vector();
                    string className = r.Text(256, false);
                    int n = r.Count(0, 512);
                    var keys = new Dictionary<string, string>(n, StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < n; ++i)
                        if (!keys.TryAdd(r.Text(4096, false), r.Text(65536, true))) throw Invalid();
                    var outputs = new VmfConnection[withOutputs ? r.Count(0, 4096) : 0];
                    for (int j = 0; j < outputs.Length; ++j)
                        outputs[j] = new(r.Text(1024, true), r.Text(1024, true), r.Text(1024, true),
                            r.Text(1024, true), r.Float(), r.Int());
                    entities[id] = new(id, className, origin, keys.GetValueOrDefault("targetname"), hidden, hasBrushes, keys)
                        { Connections = outputs };
                }
                else throw Invalid();
            }
            if (!r.Empty || brushes.Count != brushCount || entities.Count != entityCount) throw Invalid();
            foreach (var (side, polygon) in replacements) polygons[side] = polygon;
            var sideIds = new HashSet<int>();
            foreach (var (id, brush) in brushes)
            {
                string className = "worldspawn";
                if (brush.EntityId is int owner)
                {
                    if (!entities.TryGetValue(owner, out var entity)) throw Invalid();
                    className = entity.ClassName;
                }
                if (className != brush.ClassName) brushes[id] = brush with { ClassName = className };
                foreach (var face in brush.Faces)
                    if (!sideIds.Add(face.Id) || !polygons.ContainsKey(face.Id)) throw Invalid();
            }
            if (sideIds.Count != polygons.Count) throw Invalid();
        }
        catch (Exception ex) when (ex is FormatException or DecoderFallbackException)
        {
            throw new InvalidDataException("Malformed live scene response.", ex);
        }
        return new(revision, brushes, entities, polygons);
    }

    private static string Number(float value) => value.ToString("G9", CultureInfo.InvariantCulture);
    private static string Point(Vector3 p) => $"({Number(p.X)} {Number(p.Y)} {Number(p.Z)})";
    private static InvalidDataException Invalid() => new("Inconsistent live scene response. Refresh the native scene.");

    private ref struct Reader(ReadOnlySpan<byte> bytes)
    {
        private ReadOnlySpan<byte> _remaining = bytes;
        public readonly bool Empty => _remaining.IsEmpty;
        private ReadOnlySpan<byte> Take(int length)
        {
            if (length < 0 || length > _remaining.Length) throw Invalid();
            var value = _remaining[..length];
            _remaining = _remaining[length..];
            return value;
        }
        public int Int() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));
        public int Id() { int id = Int(); return id > 0 ? id : throw Invalid(); }
        public int Count(int min, int max) { int value = Int(); return value >= min && value <= max ? value : throw Invalid(); }
        public bool Bool() => Int() switch { 0 => false, 1 => true, _ => throw Invalid() };
        public float Float()
        {
            float value = BinaryPrimitives.ReadSingleLittleEndian(Take(4));
            return float.IsFinite(value) ? value : throw Invalid();
        }
        public Vector3 Vector() => new(Float(), Float(), Float());
        public string Text(int max, bool empty)
        {
            string value = Utf8.GetString(Take(Count(empty ? 0 : 1, max)));
            return value.Contains('\0') ? throw Invalid() : value;
        }
        public string Axis() => $"[{Number(Float())} {Number(Float())} {Number(Float())} {Number(Float())}] {Number(Float())}";
    }
}
