using System.ComponentModel;
using System.Text;
using HammerMcp.Core.Maps;
using ModelContextProtocol.Server;

namespace HammerMcp.Server.Tools;

public sealed record TerrainStroke(string Mode, int[] SideIds, float[] Center, float Radius, float Amount = 1,
    float Strength = 1, string Falloff = "smooth", bool PreserveBorders = true, float MaxMove = 256,
    float? FlattenHeight = null, int Iterations = 1, float[]? Axis = null);

public sealed partial class TerrainTools
{
    [McpServerTool(Name = "terrain_batch", Destructive = false)]
    [Description("Stage 1..128 ordered strokes with one document check and one draft Undo. Each stroke needs mode (raise/lower/smooth/continuous_smooth/flatten/alpha), sideIds, center [x,y,z] and radius. Amount is height, 0..1 for smooth or 0..255 for alpha. All or nothing. No editor or clipboard operations. Validate before terrain_apply.")]
    public object Batch(string token, TerrainStroke[] strokes) => Run(() =>
    {
        var state = Get(token);
        var pending = PlanStrokes(state, strokes, out int moved);
        return Stage(state, pending.Values, new { strokes = strokes.Length, vertexEdits = moved, undo = "one draft step" });
    });

    private static Dictionary<int, TerrainFace> PlanStrokes(Workspace state, TerrainStroke[] strokes, out int moved)
    {
        if (strokes is not { Length: >= 1 and <= 128 })
            throw new ArgumentException("Supply 1..128 strokes.");
        var pending = new Dictionary<int, TerrainFace>();
        int visited = 0;
        moved = 0;
        foreach (var op in strokes)
        {
            if (op is null || string.IsNullOrWhiteSpace(op.Mode) || string.IsNullOrEmpty(op.Falloff) ||
                op.SideIds is not { Length: > 0 } || (visited += op.SideIds.Length) > 8192 ||
                op.SideIds.Distinct().Count() != op.SideIds.Length)
                throw new ArgumentException("Invalid brush, duplicate sides in a stroke or over 8192 total side visits.");
            var faces = op.SideIds.Select(id => pending.TryGetValue(id, out var face) ? face : state.Draft.Face(id)).ToArray();
            var brush = new TerrainBrush(V(op.Center), op.Radius, op.Strength, op.Falloff, op.PreserveBorders, op.MaxMove);
            var edit = op.Mode.Equals("alpha", StringComparison.OrdinalIgnoreCase)
                ? TerrainEdits.PaintAlpha(faces, brush, op.Amount)
                : op.Mode.Equals("continuous_smooth", StringComparison.OrdinalIgnoreCase)
                ? TerrainLandscape.ContinuousSmooth(faces, brush, op.Iterations, op.Amount)
                : TerrainEdits.Sculpt(faces, op.Mode, brush, op.Amount, op.FlattenHeight, op.Iterations,
                    op.Axis is null ? null : V(op.Axis));
            moved += edit.Deltas.Count;
            foreach (var face in edit.Faces) pending[face.SideId] = face;
        }
        return pending;
    }

    [McpServerTool(Name = "terrain_sync", Destructive = false)]
    [Description("Refresh this draft from the same saved VMF or the same live Hammer++ tab (native deltas or one legacy VMF export, including unsaved edits). Reconcile unrelated map changes and return the new token. Keeps staged edits as one draft undo after rebasing. Refuses conflicts on edited faces, changed tabs and new seam damage. Does not write to Hammer.")]
    public object Sync(string token) => Run(() =>
    {
        var old = _current ?? throw new InvalidOperationException("Start with terrain_inspect.");
        old.Draft.Require(token);
        var (bound, editor) = Bind();
        if (old.Bound.Pid != bound.Pid || old.Bound.Window != bound.Window ||
            old.Bound.LiveAvailable != bound.LiveAvailable ||
            !string.Equals(old.Bound.Path, bound.Path, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Different document. Return to the original document or discard the old draft.");
        if (old.Native != null) return SyncNative(old, bound);
        var (text, encoding) = old.Live ? (editor!.Capture(), new UTF8Encoding(false, true)) : ReadSaved(bound.Path);
        if (Bind().Bound != bound) throw new InvalidOperationException("Document changed during synchronization.");
        if (old.Source.MatchesSource(text) && old.Encoding.Equals(encoding))
        {
            _current = old with { Bound = bound };
            return new { ok = true, changed = false, token, stagedFaces = old.Draft.ChangedCount };
        }
        var fresh = TerrainDocument.Parse(text);
        var diff = old.Source.Faces.Keys.Union(fresh.Faces.Keys).Where(id =>
            !old.Source.Faces.TryGetValue(id, out var a) || !fresh.Faces.TryGetValue(id, out var b) ||
            a.BrushId != b.BrushId || !TerrainPatch.Equivalent(a, b, 0) || !a.Alpha.AsSpan().SequenceEqual(b.Alpha)).ToArray();
        var edits = old.Draft.Changes;
        var conflicts = diff.Where(edits.ContainsKey).ToArray();
        if (conflicts.Length > 0)
            return new { ok = false, error = "Edited sides changed externally. Original draft retained.", conflicts, token };
        var draft = new TerrainDraft(fresh.Faces.Values);
        if (edits.Count > 0)
        {
            draft.Stage(edits.Values);
            var validation = TerrainSeams.Validate(draft.Current, draft.Original);
            if (!validation.IsValid)
                throw new InvalidDataException("Rebase would damage the updated surface. Original draft retained.");
        }
        if (Bind().Bound != bound) throw new InvalidOperationException("Document changed during synchronization.");
        _current = new(bound, fresh, draft, old.Live, encoding);
        return new
        {
            ok = true,
            changed = true,
            draft.Token,
            stagedFaces = draft.ChangedCount,
            draft.UndoDepth,
            changedSides = diff.Length,
            sideIds = diff.Take(500).ToArray()
        };
    });
}
