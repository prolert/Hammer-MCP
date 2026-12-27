using System.Buffers.Binary;
using System.Numerics;
using System.Text;

namespace HammerMcp.Core.Maps;

/// <summary>Immutable-by-convention frames on the adapter's terrain protocol. No native pointers cross the pipe.</summary>
public sealed class NativeTerrain
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly Dictionary<int, int> _flags;
    public string Revision { get; }
    public IReadOnlyDictionary<int, TerrainFace> Faces { get; }
    public IReadOnlyList<int> Changed { get; }
    public TerrainDraft NewDraft() => new(this);

    public TerrainValidationResult ValidateEdits(IReadOnlyDictionary<int, TerrainFace> edits, out int checkedFaces) =>
        TerrainSeams.ValidateAffected(Faces, edits, out checkedFaces);

    public bool CanPaint(int sideId) => _flags.GetValueOrDefault(sideId) == 3;
    public bool Visible(int sideId) => (_flags.GetValueOrDefault(sideId) & 1) != 0;

    private NativeTerrain(string revision, IReadOnlyDictionary<int, TerrainFace> faces, Dictionary<int, int> flags, int[] changed)
        => (Revision, Faces, _flags, Changed) = (revision, faces, flags, changed);

    public static NativeTerrain Decode(NativeTerrain? before, string revision, bool delta, int count,
        int changed, string removed, string data)
    {
        if (revision.Length is < 1 or > 80 || count is < 0 or > 16384 || changed < 0 || changed > count ||
            data.Length > 128_000_000 || removed.Length > 16384 * 8 || removed.Length % 8 != 0 ||
            delta && before == null || !delta && (removed.Length > 0 || changed != count))
            throw Invalid();
        if (delta && changed == 0 && removed.Length == 0)
        {
            if (data.Length != 0 || count != before!.Faces.Count || revision != before.Revision) throw Invalid();
            return new(revision, before.Faces, before._flags, []);
        }
        if (delta && revision == before!.Revision) throw Invalid();
        var faces = delta ? new Dictionary<int, TerrainFace>(before!.Faces) : new Dictionary<int, TerrainFace>(count);
        var flags = delta ? new Dictionary<int, int>(before!._flags) : new Dictionary<int, int>(count);
        var seen = new HashSet<int>();
        try
        {
            var deleted = new Reader(Convert.FromHexString(removed));
            while (!deleted.Empty)
            {
                int side = deleted.Int();
                if (!seen.Add(side) || !faces.Remove(side) || !flags.Remove(side)) throw Invalid();
            }

            var r = new Reader(Convert.FromHexString(data));
            for (int i = 0; i < changed; ++i)
            {
                int side = r.Int(), brush = r.Int(), power = r.Int(), mask = r.Int(), length = r.Int();
                if (side <= 0 || !seen.Add(side) || brush <= 0 || power is < 2 or > 4 ||
                    mask is < 0 or > 3 || length is < 1 or > 1040) throw Invalid();
                var material = Utf8.GetString(r.Take(length));
                if (material.Contains('\0')) throw Invalid();
                int size = 1 + (1 << power), n = size * size;
                var basis = new Vector3[n];
                var points = new Vector3[n];
                var alpha = new float[n];
                for (int v = 0; v < n; ++v)
                {
                    basis[v] = r.Vector();
                    points[v] = r.Vector();
                    alpha[v] = r.Float();
                    if (alpha[v] is < 0 or > 255) throw Invalid();
                }
                faces[side] = new(side, brush, material, power, basis, points, alpha);
                flags[side] = mask;
            }
            if (!r.Empty || faces.Count != count || faces.Values.Sum(f => f.Points.Length) > 1_500_000) throw Invalid();
        }
        catch (Exception ex) when (ex is FormatException or DecoderFallbackException)
        {
            throw new InvalidDataException("Malformed terrain response.", ex);
        }
        return new(revision, faces, flags, [.. seen]);
    }

    private static InvalidDataException Invalid() => new("Inconsistent terrain response. Refresh the native session.");

    private ref struct Reader(ReadOnlySpan<byte> bytes)
    {
        private ReadOnlySpan<byte> _remaining = bytes;
        public readonly bool Empty => _remaining.IsEmpty;
        public ReadOnlySpan<byte> Take(int length)
        {
            if (length > _remaining.Length) throw Invalid();
            var data = _remaining[..length];
            _remaining = _remaining[length..];
            return data;
        }
        public int Int() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));
        public float Float()
        {
            float value = BinaryPrimitives.ReadSingleLittleEndian(Take(4));
            return float.IsFinite(value) ? value : throw Invalid();
        }
        public Vector3 Vector() => new(Float(), Float(), Float());
    }

    public (string Data, int Vertices) Encode(IReadOnlyDictionary<int, TerrainFace> edits)
    {
        if (edits.Count is < 1 or > 256)
            throw new InvalidDataException("Apply 1..256 native faces at once.");
        using var buffer = new MemoryStream();
        using var w = new BinaryWriter(buffer, Utf8, true);
        w.Write(edits.Count);
        int total = 0;
        foreach (var (side, face) in edits)
        {
            if (!CanPaint(side) || !Faces.TryGetValue(side, out var from) || side != face.SideId ||
                from.BrushId != face.BrushId || from.Power != face.Power || from.Material != face.Material ||
                !from.Base.AsSpan().SequenceEqual(face.Base) || from.Points.Length != face.Points.Length ||
                from.Alpha.Length != face.Alpha.Length)
                throw new InvalidDataException($"Side {side} needs an unchanged visible world brush, material, power and base grid.");
            w.Write(side); w.Write(face.BrushId); w.Write(face.Power);
            long start = buffer.Position;
            int n = 0;
            w.Write(n);
            for (int i = 0; i < face.Points.Length; ++i)
            {
                var point = face.Points[i];
                float alpha = face.Alpha[i];
                if (from.Points[i] == point && from.Alpha[i] == alpha) continue;
                if (++total > 65536 || !float.IsFinite(alpha) || alpha is < 0 or > 255 ||
                    !Valid(point.X, from.Points[i].X) || !Valid(point.Y, from.Points[i].Y) || !Valid(point.Z, from.Points[i].Z))
                    throw new InvalidDataException("Native edit exceeds vertex count, coordinate, distance or alpha limits.");
                ++n;
                w.Write(i); w.Write(point.X); w.Write(point.Y); w.Write(point.Z); w.Write(alpha);
            }
            if (n == 0) throw new InvalidDataException("Unchanged faces must be omitted.");
            buffer.Position = start;
            w.Write(n);
            buffer.Position = buffer.Length;
        }
        return (Convert.ToHexString(buffer.GetBuffer().AsSpan(0, (int)buffer.Length)), total);

        static bool Valid(float x, float from) => float.IsFinite(x) && Math.Abs(x) <= 131072 && Math.Abs(x - from) <= 4096;
    }
}
