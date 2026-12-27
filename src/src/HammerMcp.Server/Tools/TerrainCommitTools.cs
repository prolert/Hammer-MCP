using System.ComponentModel;
using System.Diagnostics;
using HammerMcp.Core.Maps;
using ModelContextProtocol.Server;

namespace HammerMcp.Server.Tools;

public sealed partial class TerrainTools
{
    [McpServerTool(Name = "terrain_commit_batch", Destructive = true, Idempotent = false)]
    [Description("Apply one checked native transaction in a clean terrain_live session. Writes the unsaved Hammer++ document with one Undo and returns a fresh token. Runs, in order, 1..128 optional terrain_batch strokes, up to 4096 additive dabs (sideId,row,column,channel,amount,size), up to 65536 absolute vertices (sideId,row,column,position and/or alpha), then optional Sew on sewSideIds. maxMove bounds absolute edits from the preceding result and Sew movement. Limit 256 changed visible world faces. No camera movement, VMF export, clipboard or brush replacement. For preview or copy, stage regular tools instead. On mode=inspect stop and inspect before continuing.")]
    public TerrainApplied CommitBatch(string token, TerrainStroke[]? strokes = null, TerrainDab[]? dabs = null,
        TerrainVertex[]? vertices = null, float maxMove = 64, int[]? sewSideIds = null, bool sewAlpha = false)
    {
        static TerrainApplied Refuse(string reason) => new(false, "refused", reason, Transport: "native");
        long start = Stopwatch.GetTimestamp();
        try
        {
            Workspace current, plan;
            lock (Gate)
            {
                current = Get(token);
                if (current.Native == null || current.Draft.ChangedCount != 0)
                    return Refuse("Use a clean terrain_live session. Apply or discard staged changes first.");
                if (!float.IsFinite(maxMove) || maxMove < 0 || dabs is { Length: > 4096 } ||
                    vertices is { Length: > 65536 } || sewSideIds is { Length: < 2 or > 256 } ||
                    sewAlpha && sewSideIds == null)
                    return Refuse("Invalid movement, dab, vertex or Sew limits.");
                var pending = strokes is { Length: > 0 } ? PlanStrokes(current, strokes, out _) : [];
                TerrainFace Read(int id) => pending.TryGetValue(id, out var face) ? face : current.Draft.Face(id);
                foreach (var dab in dabs ?? [])
                {
                    if (dab == null) return Refuse("A dab cannot be null.");
                    pending[dab.SideId] = dab.Apply(Read(dab.SideId));
                }
                if (vertices is { Length: > 0 })
                    foreach (var face in PlanVertices(Read, vertices, maxMove)) pending[face.SideId] = face;
                if (sewSideIds != null)
                {
                    if (sewSideIds.Distinct().Count() != sewSideIds.Length) return Refuse("Duplicate Sew sides.");
                    var result = TerrainSeams.Sew(sewSideIds.Select(Read).ToArray(), sewSideIds,
                        new(MaxMovement: maxMove, SewAlpha: sewAlpha));
                    foreach (var face in result.Faces) pending[face.SideId] = face;
                }
                if (pending.Count is < 1 or > 256) return Refuse("Supply 1..256 target faces.");
                // Isolate the plan so a failed stroke or rejected approval leaves no staged edits.
                plan = NativeWorkspace(current.Bound, current.Native);
                if (plan.Draft.Stage(pending.Values) == 0) return Refuse("The batch produced no net change.");
            }

            return target.Changes.Run(
                $"Paint {plan.Draft.ChangedCount} displacement(s) on {Path.GetFileName(current.Bound.Path)} in one native Undo",
                () =>
                {
                    lock (Gate)
                    {
                        try
                        {
                            if (!ReferenceEquals(Get(token), current)) return Refuse("Draft changed before approval.");
                            var result = Commit(plan, replace: false, openCopy: false, direct: true);
                            if (result.Mode == "inspect") _current = null;
                            log.Write($"terrain batch: {result.Mode}, {result.Message}");
                            return result;
                        }
                        catch (Exception e) when (Recoverable(e)) { return Refuse(e.Message); }
                    }
                }, a => (a.Ok, a.Message), Refuse);
        }
        catch (Exception e) when (Recoverable(e)) { return Refuse(e.Message); }
        finally { lock (Gate) _metrics.Record("CommitBatch", start); }
    }
}
