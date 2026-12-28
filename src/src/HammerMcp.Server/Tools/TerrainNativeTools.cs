using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using HammerMcp.Core.Maps;
using ModelContextProtocol.Server;

namespace HammerMcp.Server.Tools;

public sealed partial class TerrainTools
{
    private readonly TerrainMetrics _metrics = new();
    private sealed record NativeRead(bool Delta, int ChangedTiles, int Bytes, double RequestMs, double UiMs,
        bool Minimized, bool Foreground, int BoostRemainingMs);
    private NativeRead? _lastRead;
    private TerrainVertexHit? _paintHit;
    private int _validatedFaces;
    private (Binding Bound, NativeTerrain Frame)? _preview;

    // Scene rendering and picking must not replace a staged draft. Cache a separate
    // read-only reference, and force a revision check before handing back an old pixel.
    internal NativeTerrain LiveSurface(string path)
    {
        lock (Gate)
        {
            var (bound, editor) = Bind();
            if (editor == null || !string.Equals(path, bound.Path, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Live terrain requires the same saved Hammer++ tab.");
            var old = _preview?.Bound == bound ? _preview.Value.Frame :
                _current?.Bound == bound ? _current.Native : null;
            var frame = ReadNative(bound, old);
            _preview = (bound, frame);
            return frame;
        }
    }

    [McpServerTool(Name = "terrain_pick_vertex", ReadOnly = true, Destructive = false)]
    [Description("Locate the nearest vertex by world position [x,y,z] within tolerance in the current terrain draft. Choose sideIds to narrow the search. Shared edges return all equally near addresses instead of silently choosing one. With no position, read the last actual Hammer++ Paint Geometry/Alpha hit while its tool remains open. This is the last painted index, not a cursor hover. Requires terrain_live for paint hits. Stale native grids require terrain_sync.")]
    public object PickVertex(float[]? position = null, int[]? sideIds = null, float tolerance = 64) => Run(() =>
    {
        var state = Get();
        if (state.Native != null && LiveSurface(state.Bound.Path).Revision != state.Native.Revision)
            throw new InvalidOperationException("Live terrain changed. Run terrain_sync before picking.");
        var ids = sideIds == null ? null : Select(state, sideIds);
        if (position == null)
        {
            if (state.Native == null) throw new InvalidOperationException("Start with terrain_live, or supply position.");
            var last = _paintHit is { } hit && (sideIds == null || sideIds.Contains(hit.SideId)) ? hit : null;
            return new { ok = true, state.Draft.Token, source = "last native paint hit", hit = last };
        }
        var found = TerrainPicking.Nearest(ids ?? state.Draft.Current, V(position), tolerance);
        return new { ok = true, state.Draft.Token, source = "draft", hit = found.Count == 1 ? found[0] : null,
            ambiguous = found.Count > 1, total = found.Count, candidates = found.Take(64).ToArray() };
    });

    [McpServerTool(Name = "terrain_watch", ReadOnly = true, Destructive = false)]
    [Description("Watch native terrain for manual edits, Undo or Redo since a terrain_live token. Returns changed side IDs, then use terrain_sync or scene_render(liveTerrain=true). No VMF export, no draft changes. Polls only for this call, at intervals of 100..2000 ms, for up to 30 seconds. timeoutMs=0 checks once.")]
    public async Task<object> Watch(string token, int timeoutMs = 3000, int intervalMs = 200, CancellationToken cancellationToken = default)
    {
        if (timeoutMs is < 0 or > 30000 || intervalMs is < 100 or > 2000)
            return new { ok = false, error = "Use timeoutMs 0..30000 and intervalMs 100..2000." };
        long start = Stopwatch.GetTimestamp();
        int reads = 0;
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                lock (Gate)
                {
                    var state = Get(token);
                    var before = state.Native ?? throw new InvalidOperationException("Start with terrain_live.");
                    var frame = LiveSurface(state.Bound.Path);
                    ++reads;
                    if (frame.Revision != before.Revision || Elapsed(start) >= timeoutMs)
                    {
                        var diff = frame.Revision == before.Revision ? [] : Differences(before, frame);
                        return new { ok = true, token, changed = diff.Length > 0, needsSync = frame.Revision != before.Revision,
                            changedSides = diff.Length, sideIds = diff.Take(500).ToArray(), reads, elapsedMs = Elapsed(start), nativeRead = _lastRead };
                    }
                }
                await Task.Delay(Math.Min(intervalMs, Math.Max(1, timeoutMs - (int)Elapsed(start))), cancellationToken);
            }
        }
        catch (Exception e) when (Recoverable(e) && e is not OperationCanceledException)
        { return new { ok = false, error = e.Message }; }
        finally { lock (Gate) _metrics.Record("Watch", start); }
    }

    internal static int[] Differences(NativeTerrain before, NativeTerrain frame) =>
        before.Faces.Keys.Union(frame.Faces.Keys).Where(id =>
            !before.Faces.TryGetValue(id, out var a) || !frame.Faces.TryGetValue(id, out var b) ||
            before.CanPaint(id) != frame.CanPaint(id) || before.Visible(id) != frame.Visible(id) ||
            !ReferenceEquals(a, b) && (a.BrushId != b.BrushId || a.Material != b.Material || !TerrainPatch.Equivalent(a, b, 0) ||
                !a.Base.AsSpan().SequenceEqual(b.Base) || !a.Alpha.AsSpan().SequenceEqual(b.Alpha))).ToArray();

    [McpServerTool(Name = "terrain_live", Destructive = false)]
    [Description("Start or refresh a native terrain session without VMF export, focus, camera or clipboard changes. Requires hammer_status.adapter.nativeTerrain. Includes unsaved world displacement grids. Keep the token, stage ordinary terrain operations, then terrain_apply with direct=true for ONE Hammer Undo and a new token. For outstanding edits use terrain_sync instead. Filter by brushIds or sideIds. Optional boostSeconds=1..30 temporarily enables full-rate UI processing while minimized. This can increase CPU/GPU usage. Use 0 to release early. Center is optional XYZ, indices are zero-based.")]
    public object Live(int[]? sideIds = null, float[]? center = null, float radius = 512, bool vertices = false,
        int offset = 0, int limit = 32, int[]? brushIds = null, int? boostSeconds = null) =>
        Run(() => InspectCore(sideIds, center, radius, vertices, offset, limit, true, true, true, brushIds, boostSeconds));

    [McpServerTool(Name = "terrain_profile", ReadOnly = true)]
    [Description("Session-local counts and timings for terrain requests, UI calls, native transactions, validation and complete VMF exports. No map reads, disk log, background tasks or editor operations.")]
    public object Profile()
    {
        lock (Gate) return new { operations = _metrics.Report(), lastNative = _lastRead, lastValidationFaces = _validatedFaces };
    }

    private static Workspace NativeWorkspace(Binding bound, NativeTerrain frame) =>
        new(bound, null, frame.NewDraft(), true, Encoding.UTF8, frame);

    private NativeTerrain ReadNative(Binding bound, NativeTerrain? previous, int boostSeconds = -1)
    {
        if (target.Adapter is not { CanUseTerrain: true } adapter || adapter.Hello?.Pid != bound.Pid)
            throw new InvalidOperationException("Native terrain requires Auto mode and a matching adapter. Check hammer_status.");
        long start = Stopwatch.GetTimestamp();
        var answer = adapter.TerrainAsync(bound.Window, previous?.Revision, boostSeconds: boostSeconds).GetAwaiter().GetResult();
        var frame = DecodeFrame(answer, previous, start, false);
        if (Bind().Bound != bound) throw new InvalidOperationException("The tab or saved revision changed during the read.");
        return frame;
    }

    private NativeTerrain DecodeFrame(JsonObject response, NativeTerrain? before, long started, bool writing)
    {
        if ((string?)response["type"] != "terrain")
            throw new InvalidOperationException((string?)response["message"] ?? "Unexpected native terrain response.");
        string data = (string?)response["data"] ?? throw new InvalidDataException("Missing native grid data.");
        bool delta = (bool?)response["delta"] == true;
        var frame = NativeTerrain.Decode(before, (string?)response["revision"] ?? "", delta,
            (int?)response["count"] ?? -1, (int?)response["changed"] ?? -1, (string?)response["removed"] ?? "", data);
        int paintSide = (int?)response["paintSide"] ?? 0;
        int paintIndex = (int?)response["paintIndex"] ?? -1;
        _paintHit = frame.Visible(paintSide) && frame.Faces.TryGetValue(paintSide, out var painted) &&
            (uint)paintIndex < painted.Points.Length ? TerrainPicking.At(painted, paintIndex) : null;
        _lastRead = new(delta, frame.Changed.Count, data.Length, Elapsed(started), (double?)response["uiMs"] ?? 0,
            (bool?)response["minimized"] == true, (bool?)response["foreground"] == true, (int?)response["boostRemainingMs"] ?? 0);
        _metrics.Record(writing ? "Native transaction" : "Native snapshot", started);
        return frame;
    }

    private static double Elapsed(long start) => Math.Round(Stopwatch.GetElapsedTime(start).TotalMilliseconds, 3);

    private object SyncNative(Workspace old, Binding bound)
    {
        var before = old.Native!;
        var latest = _preview?.Bound == bound ? _preview.Value.Frame : before;
        var frame = ReadNative(bound, latest);
        _preview = (bound, frame);
        if (frame.Revision == before.Revision)
        {
            _current = old with { Bound = bound };
            return new { ok = true, changed = false, token = old.Draft.Token, stagedFaces = old.Draft.ChangedCount, nativeRead = _lastRead };
        }
        // A reconnect may have lost the adapter's delta cache. Reconcile from the actual grids.
        var diff = _lastRead!.Delta && latest.Revision == before.Revision ? frame.Changed.ToArray() : Differences(before, frame);
        var edits = old.Draft.Changes;
        var conflicts = diff.Where(edits.ContainsKey).ToArray();
        if (conflicts.Length > 0) return new { ok = false, error = "Edited sides changed externally. Original draft retained.", conflicts, token = old.Draft.Token };
        var next = NativeWorkspace(bound, frame);
        if (edits.Count > 0)
        {
            next.Draft.Stage(edits.Values);
            ValidateNative(next);
        }
        _current = next;
        return new { ok = true, changed = true, next.Draft.Token, stagedFaces = edits.Count, next.Draft.UndoDepth,
            changedSides = diff.Length, sideIds = diff.Take(500).ToArray(), nativeRead = _lastRead };
    }

    private void ValidateNative(Workspace state)
    {
        long start = Stopwatch.GetTimestamp();
        var report = state.Native!.ValidateEdits(state.Draft.Changes, out _validatedFaces);
        _metrics.Record("Native validation", start);
        if (!report.IsValid) throw new InvalidDataException($"Cannot apply: {report.Issues.First().Message}");
    }

    private TerrainApplied CommitNative(Workspace state)
    {
        long start = Stopwatch.GetTimestamp();
        var bound = state.Bound;
        var before = state.Native!;
        var edits = state.Draft.Changes;
        var patch = before.Encode(edits);
        ValidateNative(state);
        if (Bind().Bound != bound || target.Adapter is not { CanUseTerrain: true } adapter || adapter.Hello?.Pid != bound.Pid)
            throw new InvalidOperationException("The attached editor changed before native apply.");
        try
        {
            long sent = Stopwatch.GetTimestamp();
            var response = adapter.TerrainAsync(bound.Window, before.Revision, patch.Data).GetAwaiter().GetResult();
            if ((string?)response["type"] == "refused")
                return new(false, "refused", (string?)response["message"] ?? "Native terrain refused the request.");
            var frame = DecodeFrame(response, before, sent, true);
            if (Bind().Bound != bound || !_lastRead!.Delta || !edits.Keys.ToHashSet().SetEquals(frame.Changed))
                throw new InvalidDataException("Unexpected changed faces or active tab.");
            foreach (var (side, expected) in edits)
            {
                if (!frame.Faces.TryGetValue(side, out var actual) || actual.BrushId != expected.BrushId ||
                    !frame.CanPaint(side) || !TerrainPatch.Equivalent(actual, expected, .02f) ||
                    !actual.Alpha.AsSpan().SequenceEqual(expected.Alpha))
                    throw new InvalidDataException($"Grid {side} differs from the plan.");
            }
            var next = NativeWorkspace(bound, frame);
            _current = next;
            _preview = (bound, frame);
            MapActivity.Record(bound.Path, () => new("terrain_edit", "verified")
            {
                MapVersionBefore = bound.Version, MapVersionAfter = bound.Version,
                RevisionBefore = before.Revision, RevisionAfter = frame.Revision,
                Objects = edits.Values.Select(f => MapActivity.Side(f.SideId, f.BrushId)).ToArray()
            });
            return new(true, "direct", "Verified native batch. Same IDs, unsaved, one Hammer Undo. No VMF export or clipboard use.",
                BrushIds: edits.Values.Select(f => f.BrushId).Distinct().ToDictionary(id => id),
                SideIds: edits.Keys.ToDictionary(id => id), UndoSteps: 1, Token: next.Draft.Token,
                ChangedVertices: patch.Vertices, Transport: "native", ElapsedMs: Elapsed(start));
        }
        catch (Exception ex)
        {
            // After dispatch even a disconnected pipe can mean the edit ran. Never retry or undo automatically.
            return new(false, "inspect", $"Stop. Inspect Hammer and its history before any further edit. Do not retry. {ex.Message}",
                Transport: "native");
        }
    }

    private TerrainApplied CopyNative(Workspace state, TerrainLive editor)
    {
        // Explicit copy requests need the complete document, including unrelated unsaved work.
        var frame = ReadNative(state.Bound, state.Native);
        if (frame.Revision != state.Native!.Revision) throw new InvalidDataException("Native terrain changed. Run terrain_sync.");
        if (_lastRead!.Minimized) throw new InvalidOperationException("An explicit VMF export requires the editor window. Native direct edits work while minimized.");
        var document = TerrainDocument.Parse(editor.Capture());
        if (document.Faces.Count != frame.Faces.Count || document.Faces.Any(p =>
            !frame.Faces.TryGetValue(p.Key, out var f) || f.BrushId != p.Value.BrushId || !TerrainPatch.Equivalent(f, p.Value)))
            throw new InvalidDataException("Exported terrain differs from the native grids. Inspect a fresh VMF snapshot.");
        // Hammer exports uppercase material names and rounds numeric fields. Keep
        // the verified VMF spelling, basis and untouched channel values verbatim.
        var changes = state.Draft.Changes.ToDictionary(p => p.Key, p =>
        {
            var f = p.Value;
            var saved = document.Faces[p.Key];
            var live = frame.Faces[p.Key];
            if (f.Power != saved.Power)
                return f with { Material = saved.Material, Base = TerrainDocument.Resample(saved, f.Power).Base };
            for (int i = 0; i < f.Points.Length; ++i)
            {
                if (f.Points[i] == live.Points[i]) f.Points[i] = saved.Points[i];
                if (f.Alpha[i] == live.Alpha[i]) f.Alpha[i] = saved.Alpha[i];
            }
            return f with { Material = saved.Material, Base = saved.Base };
        });
        var (edited, roundTrip) = document.RenderChecked(changes);
        var report = TerrainSeams.Validate(roundTrip.Values.ToArray(), document.Faces.Values.ToArray());
        if (!report.IsValid) throw new InvalidDataException($"Cannot apply: {report.Issues.First().Message}");
        editor.Check();
        if (Bind().Bound != state.Bound) throw new InvalidOperationException("Document changed before writing.");
        string copy = TerrainLive.WriteNew(state.Bound.Path, edited, "edit");
        if (File.ReadAllText(copy) != edited) throw new IOException("VMF copy verification failed.");
        return new(true, "copy", "Verified full VMF copy. Original unchanged.", copy);
    }
}
