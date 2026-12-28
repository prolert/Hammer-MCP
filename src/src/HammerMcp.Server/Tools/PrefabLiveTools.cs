using System.ComponentModel;
using System.Numerics;
using System.Runtime.Versioning;
using HammerMcp.Core.Maps;
using ModelContextProtocol.Server;

namespace HammerMcp.Server.Tools;

/// <summary>Brush-only prefab insertion directly into a revision-checked native document.</summary>
[McpServerToolType]
[SupportedOSPlatform("windows")]
public sealed class PrefabLiveTools(HammerTarget target, TerrainTools terrain)
{
    [McpServerTool(Name = "prefab_live", Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description("Create native world-brush copies directly in the open unsaved Hammer++ document. Requires hammer_status.adapter.nativeWorkshop, explicit current scene_live/workshop_inspect revision, and exactly one source: 1..256 live brushIds OR an absolute local prefabPath .vmf. anchor and position default to [0,0,0]; translates by position-anchor and locks texture phase. Explicit live brush IDs copy GEOMETRY ONLY, flattening any source grouping: group hierarchy is absent from the live snapshot and is not preserved. Entity/group IDs and file prefabs containing entities/groups/VisGroups, hidden brushes, displacement/extended geometry or world settings are refused. Native entity/group creation is unsupported. File preview returns raw-byte prefabHash; preview=false REQUIRES expectedPrefabHash from that preview and rechecks the file. preview=true changes nothing; false uses one native Undo group, no disk copy, save, clipboard or fallback. Source objects stay unchanged. Hammer allocates all new brush/side IDs; re-read actual IDs after apply/Undo/Redo. Shape, material and UV axes are retained; group/visibility/custom side metadata, lightmap and smoothing settings are not. On mode=inspect stop and inspect Undo history; never retry automatically.")]
    public object Insert(string revision, int[]? brushIds = null, string? prefabPath = null,
        float[]? anchor = null, float[]? position = null, string? expectedPrefabHash = null, bool preview = true)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(revision)) throw new ArgumentException("Supply an explicit current scene_live/workshop_inspect revision.", nameof(revision));
            if ((brushIds is null) == (prefabPath is null)) throw new ArgumentException("Supply exactly one source: live brushIds or prefabPath.");
            if (brushIds is not null && expectedPrefabHash is not null) throw new ArgumentException("expectedPrefabHash applies only to a file prefab.");
            var from = Coordinate(anchor ?? [0,0,0], nameof(anchor));
            var to = Coordinate(position ?? [0,0,0], nameof(position));
            if (target.Control.Paused || target.Adapter?.CanEditScene != true)
                throw new InvalidOperationException("Require an active nativeWorkshop Hammer++ adapter in Auto mode.");
            var frame = terrain.ReadWorld();
            if (!string.Equals(frame.Revision, revision, StringComparison.Ordinal))
                throw new InvalidOperationException("Stale live scene revision. Inspect the current document and preview again.");
            PrefabLivePrepared prepared;
            string? prefabHash = null;
            FileStream? locked = null;
            try
            {
                if (brushIds is not null)
                    prepared = PrefabLiveGeometry.FromLive(frame.Scene.Brushes, brushIds, from, to);
                else
                {
                    if (!Path.IsPathFullyQualified(prefabPath!) || !Path.GetExtension(prefabPath!).Equals(".vmf", StringComparison.OrdinalIgnoreCase) ||
                        new Uri(prefabPath!).IsUnc || prefabPath!.StartsWith(@"\\", StringComparison.Ordinal))
                        throw new ArgumentException("prefabPath must be an absolute local .vmf path.", nameof(prefabPath));
                    locked = new FileStream(prefabPath!, FileMode.Open, FileAccess.Read, FileShare.Read);
                    if (locked.Length > 64 * 1024 * 1024) throw new InvalidDataException("Prefab exceeds the 64 MiB input budget.");
                    var bytes = new byte[checked((int)locked.Length)];
                    locked.ReadExactly(bytes);
                    prefabHash = PrefabLiveGeometry.VerifyFileHash(bytes, expectedPrefabHash, requireHash:!preview);
                    // Keep the same file locked across encoding detection, preparation and dispatch.
                    // No destination file is created; all generated fragments remain in memory.
                    var saved = TerrainTools.ReadSaved(prefabPath!);
                    prepared = PrefabLiveGeometry.FromVmf(saved.Text, from, to);
                }
                var result = terrain.ApplySolids(revision, prepared.Solids, preview, "prefab_live");
                return new
                {
                    ok = result.Ok, mode = result.Mode, result,
                    source = brushIds is null ? "file prefab" : "explicit live brush geometry",
                    prefabPath = prefabPath is null ? null : Path.GetFullPath(prefabPath), prefabHash,
                    report = prepared.Report, saved = false, copy = (string?)null
                };
            }
            finally { locked?.Dispose(); }
        }
        catch (Exception ex) when (ex is InvalidDataException or TimeoutException or IOException or InvalidOperationException or ArgumentException or
            UnauthorizedAccessException or FormatException or OverflowException or NotSupportedException)
        {
            return new { ok = false, mode = "refused", error = ex.Message };
        }
    }

    private static Vector3 Coordinate(float[] value, string name) => value is { Length:3 } && value.All(v => float.IsFinite(v) && Math.Abs(v) <= 65536) ?
        new(value) : throw new ArgumentException("Use [x,y,z] with finite coordinates within +/-65536 HU.", name);
}
