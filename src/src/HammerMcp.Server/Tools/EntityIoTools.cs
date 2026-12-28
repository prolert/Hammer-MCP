using System.ComponentModel;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using HammerMcp.Core.Maps;
using ModelContextProtocol.Server;

namespace HammerMcp.Server.Tools;

[McpServerToolType]
[SupportedOSPlatform("windows")]
public sealed class EntityIoTools(HammerTarget target, TerrainTools? terrain)
{
    [McpServerTool(Name = "entity_io", ReadOnly = true, Destructive = false, Idempotent = true)]
    [Description("Read Source 1 entity input/output links by positive entityId or exact targetname (omit both for all). Duplicate output names and duplicate targetnames are retained. direction is inbound, outbound or both; offset>=0, limit=1..500. SelectedEntities and target candidates include id/targetname/classname; lists over 500 are counted and flagged truncated. OutputIndex is a zero-based per-entity snapshot index usable by entity_batch_copy. Target IDs are exact-name or * wildcard candidates; !self resolves to source, other runtime tokens remain unresolved. Default reads saved VMF and returns sourceHash for expectedHash. Explicit liveScene=true requires Hammer++ scene_edit support and reads unsaved scene outputs; no fallback to saved data. Does not verify FGD inputs, game execution, class-name fallback, scripts or templates.")]
    public object EntityIo(int? entityId = null, string? targetname = null, string direction = "both", int offset = 0,
        int limit = 100, bool includeHidden = false, bool liveScene = false)
    {
        try
        {
            if (target.Control.Paused) throw new InvalidOperationException("The agent is paused.");
            if (liveScene)
            {
                var adapter = target.Adapter;
                if (adapter?.CanEditScene != true || terrain is null)
                    throw new InvalidOperationException("Live I/O requires attached Hammer++ scene_edit support; inspect hammer_status.adapter. Saved I/O requires liveScene=false.");
                var world = terrain.ReadWorld();
                var graph = HammerMcp.Core.Maps.EntityIo.Query(world.Scene.Entities.Values, entityId, targetname, direction, offset, limit, includeHidden);
                if (!ReferenceEquals(adapter, target.Adapter) || !adapter.CanEditScene) throw new InvalidOperationException("The live scene capability changed during I/O analysis.");
                return new { ok = true, source = "live scene", savedOnly = false, path = world.Path, revision = world.Revision, result = graph };
            }
            string path = target.SavedVmf ?? target.Current()?.OpenMapPath ?? throw new InvalidOperationException("Open a saved Source 1 VMF or bind --vmf.");
            if (!Path.IsPathFullyQualified(path) || !path.EndsWith(".vmf", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("A saved Source 1 .vmf is required.");
            var before = new FileInfo(path);
            var stamp = (before.Length, before.LastWriteTimeUtc);
            var read = TerrainTools.ReadSaved(path);
            var result = HammerMcp.Core.Maps.EntityIo.Query(HammerMcp.Core.Maps.EntityIo.Read(read.Text), entityId, targetname, direction, offset, limit, includeHidden);
            string sourceHash = Convert.ToHexStringLower(SHA256.HashData(read.Encoding.GetBytes(read.Text)));
            before.Refresh();
            string? after = target.SavedVmf ?? target.Current()?.OpenMapPath;
            if (!before.Exists || stamp != (before.Length, before.LastWriteTimeUtc) || !string.Equals(path, after, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Saved source or selected map changed during I/O analysis; read again.");
            return new { ok = true, source = "saved VMF", savedOnly = true, path, sourceHash, result };
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or ArgumentException or FormatException or OverflowException or KeyNotFoundException)
        { return new { ok = false, error = ex.Message }; }
    }

    [McpServerTool(Name = "entity_batch_copy", Destructive = false)]
    [Description("Apply 1..256 entity edits to a separate saved Source 1 VMF copy through WorkshopFile; preview=true validates and reports without writing. Never changes the open map. editsJson array: entityId, optional set object of key/value strings, deleteKeys array, position [x,y,z] for POINT entities only, outputs array with action add/replace/remove. Output add/replace requires output,target,input and optional parameter='', delay=0, timesToFire=-1. replace/remove requires index from entity_io of the SAME saved snapshot; indices refer to original outputs, each once per batch. Pass saved entity_io sourceHash as expectedHash. Duplicate outputs are retained. Commas in fields use ESC output separators. New fields containing embedded quotes/control characters/consecutive or trailing backslashes are refused for portable Source 1 syntax; ordinary backslashes are preserved. IDs are immutable, classname cannot be removed, use position for origin, and use output edits for output keys. Other blocks/comments/geometry remain verbatim. Position coordinateLimit defaults to +/-16384. FGD semantics, references, collisions and runtime execution are not certified.")]
    public object EntityBatchCopy(string editsJson, bool preview = true, string? outputPath = null,
        double coordinateLimit = 16384, string? expectedHash = null) =>
        WorkshopFile.Run(target, preview, outputPath, text =>
        {
            var result = HammerMcp.Core.Maps.EntityIo.Apply(text, editsJson, coordinateLimit);
            return (result.Text, result.Report);
        }, expectedHash);
}
