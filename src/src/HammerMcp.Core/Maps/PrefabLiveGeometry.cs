using System.Numerics;
using System.Security.Cryptography;

namespace HammerMcp.Core.Maps;

public sealed record PrefabLiveReport(int[] SourceBrushIds, BrushPoint Translation)
{
    public int Brushes { get; init; }
    public int Sides { get; init; }
    public BrushPoint Anchor { get; init; }
    public BrushPoint Position { get; init; }
    public string[] Limitations { get; init; } = [
        "Geometry-only copies of explicitly addressed visible ordinary world brushes; source objects remain unchanged.",
        "Live group hierarchy is not represented by the scene snapshot. Explicit brush IDs are flattened; group/entity creation is unsupported.",
        "Translation and UV lock only. Hammer assigns new brush and side IDs; re-read after apply and Undo/Redo.",
        "Native creation retains shape, materials and UV axes, not source group/visibility/custom side metadata, lightmap or smoothing settings.",
        "No collision, compile or gameplay certification."
    ];
}
public sealed record PrefabLivePrepared(IReadOnlyList<VmfBrush> Solids, PrefabLiveReport Report);

/// <summary>In-memory, brush-only prefab preparation for native creation. No file or editor writes.</summary>
public static class PrefabLiveGeometry
{
    public static PrefabLivePrepared FromLive(IReadOnlyDictionary<int, VmfBrush> brushes, int[] brushIds,
        Vector3 anchor, Vector3 position)
    {
        ArgumentNullException.ThrowIfNull(brushes);
        ArgumentNullException.ThrowIfNull(brushIds);
        if (brushIds.Length is < 1 or > 256 || brushIds.Any(id => id <= 0) || brushIds.Distinct().Count() != brushIds.Length)
            throw new ArgumentException("Supply 1..256 distinct positive live world brush IDs.", nameof(brushIds));
        var selected = brushIds.Select(id => brushes.TryGetValue(id, out var brush) && brush.Id == id ? brush :
            throw new InvalidDataException($"World brush #{id} does not exist. Entity and group IDs cannot be created as prefabs.")).ToArray();
        return Prepare(selected, anchor, position);
    }

    public static PrefabLivePrepared FromVmf(string text, Vector3 anchor, Vector3 position)
    {
        var document = PrefabDocument.Parse(text);
        if (document.Root.Descendants().Any(n => n.Is("entity") && n.Value is null))
            throw new InvalidDataException("Native prefab creation supports world brushes only; entity creation is unavailable. Use prefab_insert on a saved copy for entities.");
        if (document.Root.Descendants().Any(n => n.Is("group") || n.Is("visgroup") || n.Is("groupid") || n.Is("visgroupid")))
            throw new InvalidDataException("Native prefab creation cannot preserve or create group/VisGroup hierarchy. Export an ungrouped brush-only prefab.");
        // The existing prefab validator refuses unknown object containers, displacement/extended
        // geometry, nontrivial worldspawn settings and unsafe dependencies before any metadata is lost.
        _ = PrefabVmf.Insert(PrefabDocument.Empty().Write(), text, Vector3.Zero, "validate");
        var objects = document.Objects();
        var ids = objects.Where(o => o.Node.Is("solid")).Select(o => o.Node.Id).ToArray();
        if (ids.Length is < 1 or > 256) throw new InvalidDataException("A live prefab must contain 1..256 ordinary world brushes.");
        var canonical = PrefabVmf.Export(text, ids, Vector3.Zero).Text;
        var snapshot = VmfBrushSnapshot.Parse(new StringReader(canonical));
        return Prepare(ids.Select(id => snapshot.FindUnique(id) ?? throw new InvalidDataException("Prefab brush ID is ambiguous.")).ToArray(), anchor, position);
    }

    /// <summary>Raw-byte SHA-256 integrity guard. Preview can discover the hash; commits require it.</summary>
    public static string VerifyFileHash(ReadOnlySpan<byte> bytes, string? expectedHash, bool requireHash)
    {
        if (bytes.Length > 64 * 1024 * 1024) throw new InvalidDataException("Prefab exceeds the 64 MiB input budget.");
        if (requireHash && string.IsNullOrEmpty(expectedHash))
            throw new ArgumentException("expectedPrefabHash from the file preview is required before live insertion.", nameof(expectedHash));
        if (expectedHash is not null && (expectedHash.Length != 64 || expectedHash.Any(c => !char.IsAsciiHexDigit(c))))
            throw new ArgumentException("expectedPrefabHash must be a 64-digit SHA-256 hex string.", nameof(expectedHash));
        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        if (expectedHash is not null && !string.Equals(expectedHash, hash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Prefab bytes no longer match expectedPrefabHash. Preview the current file before inserting.");
        return hash;
    }

    private static PrefabLivePrepared Prepare(IReadOnlyList<VmfBrush> selected, Vector3 anchor, Vector3 position)
    {
        Position(anchor, nameof(anchor));
        Position(position, nameof(position));
        var sideIds = new HashSet<int>();
        int nextId = 1;
        // Local fragment IDs are deliberately unrelated to editor IDs. World uses 1;
        // the native creation packet has zero IDs and lets Hammer allocate the real IDs.
        var local = selected.Select(brush =>
        {
            NativeBrush(brush);
            if (brush.Hidden || brush.EntityId is not null || !brush.ClassName.Equals("worldspawn", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Brush #{brush.Id} is hidden or entity-owned. Native prefabs require visible ordinary world brushes.");
            int id = ++nextId;
            var faces = brush.Faces.Select(face =>
            {
                if (face.Id <= 0 || !sideIds.Add(face.Id)) throw new InvalidDataException("Source side IDs must be positive and unique.");
                return face with { Id = ++nextId };
            }).ToArray();
            return brush with { Id = id, Faces = faces };
        }).ToArray();
        var fragment = WorkshopPlan.Fragment(local);
        var transformed = PrefabVmf.Export(fragment, local.Select(b => b.Id).ToArray(), anchor - position);
        var result = VmfBrushSnapshot.Parse(new StringReader(transformed.Text)).Brushes.ToArray();
        foreach (var brush in result) NativeBrush(brush);
        var delta = position - anchor;
        return new(result, new(selected.Select(b => b.Id).ToArray(), Point(delta))
        {
            Brushes = result.Length, Sides = result.Sum(b => b.Faces.Length), Anchor = Point(anchor), Position = Point(position)
        });
    }

    private static void NativeBrush(VmfBrush brush)
    {
        if (brush.Id <= 0 || brush.Faces is not { Length: >= 4 and <= 128 } || brush.Faces.Any(f => f.HasDisplacement))
            throw new InvalidDataException("Native prefab brushes require 4..128 planar ordinary faces; displacement geometry is unsupported.");
        foreach (var face in brush.Faces)
        {
            Field(face.Material, 220, "material");
            Field(face.UAxis, 180, "uaxis");
            Field(face.VAxis, 180, "vaxis");
            var points = VmfEntities.PlanePoints(face.Plane).ToArray();
            if (points.Length != 3 || points.Any(v => !Finite(v)))
                throw new InvalidDataException("Native prefab plane samples must be finite and within +/-65536 HU.");
        }
        if (VmfBrushBounds.FromFaces(brush.Faces) is null)
            throw new InvalidDataException("Prefab brush is not a verified closed convex planar solid.");
    }
    private static void Field(string? text, int limit, string name)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > limit || text.Any(c => c is < ' ' or > '~' or '"'))
            throw new InvalidDataException($"Native prefab {name} must be bounded printable ASCII without quotes.");
    }
    private static bool Finite(Vector3 point) => float.IsFinite(point.X) && float.IsFinite(point.Y) && float.IsFinite(point.Z) &&
        Math.Abs(point.X) <= 65536 && Math.Abs(point.Y) <= 65536 && Math.Abs(point.Z) <= 65536;
    private static void Position(Vector3 point, string name)
    { if (!Finite(point)) throw new ArgumentException("Use three finite coordinates within +/-65536 HU.", name); }
    private static BrushPoint Point(Vector3 point) => new(point.X, point.Y, point.Z);
}
