using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace HammerMcp.Core.Maps;

public static class MapWorksetFingerprint
{
    public static IReadOnlyDictionary<string, string> Capture(LiveScene scene, NativeTerrain grids, IEnumerable<string> objectKeys,
        string? expectedRevision = null)
    {
        if (expectedRevision is not null && expectedRevision != scene.Revision + "/" + grids.Revision)
            throw new InvalidOperationException("The live scene revision changed; refresh the ID selection.");
        return Capture(scene.Brushes, scene.Entities, scene.Polygons, grids.Faces, objectKeys);
    }

    public static IReadOnlyDictionary<string, string> Capture(IReadOnlyDictionary<int, VmfBrush> brushes,
        IReadOnlyDictionary<int, VmfEntity> entities, IReadOnlyDictionary<int, Vector3[]> polygons,
        IReadOnlyDictionary<int, TerrainFace> terrain, IEnumerable<string> objectKeys)
    {
        ArgumentNullException.ThrowIfNull(brushes); ArgumentNullException.ThrowIfNull(entities);
        ArgumentNullException.ThrowIfNull(polygons); ArgumentNullException.ThrowIfNull(terrain); ArgumentNullException.ThrowIfNull(objectKeys);
        var keys = objectKeys.Select(MapWorksetStore.ObjectKey).Distinct(StringComparer.Ordinal).Take(65537).ToArray();
        if (keys.Length > 65536) throw new ArgumentException("Validate at most 65536 distinct IDs per live observation; reduce the workset list page.");
        var sideOwners = new Dictionary<int, (VmfBrush Brush, VmfBrushFace Face)>();
        foreach (var brush in brushes.Values)
            foreach (var face in brush.Faces)
                if (!sideOwners.TryAdd(face.Id, (brush, face))) throw new InvalidDataException("The live scene contains ambiguous side IDs.");
        var owned = brushes.Values.Where(b => b.EntityId.HasValue).GroupBy(b => b.EntityId!.Value).ToDictionary(g => g.Key, g => g.OrderBy(b => b.Id).ToArray());
        var brushDigests = new Dictionary<int, string>();
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string key in keys)
        {
            int colon = key.IndexOf(':');
            int id = int.Parse(key[(colon + 1)..], CultureInfo.InvariantCulture);
            string kind = key[..colon];
            if (kind == "solid" && brushes.TryGetValue(id, out var brush)) result.Add(key, BrushDigest(brush));
            else if (kind == "side" && sideOwners.TryGetValue(id, out var owner))
            {
                using var hash = new HashSink();
                hash.Text("map-workset/v1/side"); Owner(hash, owner.Brush); Face(hash, owner.Face);
                result.Add(key, hash.Finish());
            }
            else if (kind == "entity" && entities.TryGetValue(id, out var entity))
            {
                using var hash = new HashSink();
                hash.Text("map-workset/v1/entity"); hash.Int(entity.Id); hash.Text(entity.ClassName); hash.Text(entity.TargetName);
                hash.Int(entity.Hidden ? 1 : 0); hash.Int(entity.HasBrushes ? 1 : 0); hash.Int(entity.Origin.HasValue ? 1 : 0);
                if (entity.Origin is { } origin) hash.Vector(origin);
                hash.Int(entity.KeyValues.Count);
                foreach (var kv in entity.KeyValues.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.Key, StringComparer.Ordinal))
                { hash.Text(kv.Key.ToUpperInvariant()); hash.Text(kv.Value); }
                hash.Int(entity.Connections.Count);
                foreach (var connection in entity.Connections)
                {
                    hash.Text(connection.Output); hash.Text(connection.Target); hash.Text(connection.Input); hash.Text(connection.Parameter);
                    hash.Float(connection.Delay); hash.Int(connection.TimesToFire);
                }
                var solids = owned.GetValueOrDefault(id) ?? [];
                hash.Int(solids.Length);
                foreach (var solid in solids) hash.Text(BrushDigest(solid));
                result.Add(key, hash.Finish());
            }
        }
        return result;

        string BrushDigest(VmfBrush brush)
        {
            if (brushDigests.TryGetValue(brush.Id, out string? digest)) return digest;
            using var hash = new HashSink();
            hash.Text("map-workset/v1/solid"); Owner(hash, brush); hash.Int(brush.Faces.Length);
            foreach (var face in brush.Faces.OrderBy(f => f.Id)) Face(hash, face);
            return brushDigests[brush.Id] = hash.Finish();
        }
        void Face(HashSink hash, VmfBrushFace face)
        {
            hash.Int(face.Id); hash.Text(face.Plane); hash.Text(face.Material); hash.Text(face.UAxis); hash.Text(face.VAxis);
            hash.Int(face.HasDisplacement ? 1 : 0);
            var vertices = polygons.GetValueOrDefault(face.Id) ?? [];
            hash.Int(vertices.Length);
            foreach (var vertex in vertices) hash.Vector(vertex);
            bool displaced = terrain.TryGetValue(face.Id, out var grid);
            if (face.HasDisplacement && !displaced) throw new InvalidDataException($"Displacement side {face.Id} has no live grid; its geometry cannot be fingerprinted reliably.");
            hash.Int(displaced ? 1 : 0);
            if (!displaced) return;
            hash.Int(grid!.BrushId); hash.Int(grid.Power); hash.Text(grid.Material); hash.Int(grid.Base.Length);
            foreach (var vertex in grid.Base) hash.Vector(vertex);
            hash.Int(grid.Points.Length);
            foreach (var vertex in grid.Points) hash.Vector(vertex);
            hash.Int(grid.Alpha.Length);
            foreach (float alpha in grid.Alpha) hash.Float(alpha);
        }
    }

    private static void Owner(HashSink hash, VmfBrush brush)
    {
        hash.Int(brush.Id); hash.Int(brush.EntityId ?? 0); hash.Text(brush.ClassName); hash.Int(brush.Hidden ? 1 : 0);
    }

    /// <summary>Length-framed, deterministic metadata hashing; raw values are never retained or returned.</summary>
    private sealed class HashSink : IDisposable
    {
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        public void Int(int value)
        {
            Span<byte> bytes = stackalloc byte[4]; BinaryPrimitives.WriteInt32LittleEndian(bytes, value); _hash.AppendData(bytes);
        }
        public void Float(float value) => Int(BitConverter.SingleToInt32Bits(value == 0 ? 0 : value));
        public void Vector(Vector3 vector) { Float(vector.X); Float(vector.Y); Float(vector.Z); }
        public void Text(string? value)
        {
            if (value is null) { Int(-1); return; }
            byte[] bytes = Encoding.UTF8.GetBytes(value); Int(bytes.Length); _hash.AppendData(bytes);
        }
        public string Finish() => Convert.ToHexStringLower(_hash.GetHashAndReset());
        public void Dispose() => _hash.Dispose();
    }
}
