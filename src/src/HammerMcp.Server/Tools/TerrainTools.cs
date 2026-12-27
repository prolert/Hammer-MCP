using System.ComponentModel;
using System.Numerics;
using System.Runtime.Versioning;
using System.Text;
using HammerMcp.Core.Maps;
using HammerMcp.Core.Registry;
using HammerMcp.Shell;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace HammerMcp.Server.Tools;

public sealed record TerrainVertex(int SideId, int Row, int Column, float[]? Position = null, float? Alpha = null);

/// <summary>One bounded, explicitly versioned terrain workspace per editor server. Brushes are immutable until Apply.</summary>
[McpServerToolType]
[SupportedOSPlatform("windows")]
public sealed partial class TerrainTools(HammerTarget target, BrushTools brushes, HammerRegistry registry, GameData data, ActivityLog log)
{
    private sealed record Binding(int Pid, nint Window, string Path, long Size, long Written, int? Version, bool LiveAvailable);
    private sealed record Workspace(Binding Bound, TerrainDocument? Vmf, TerrainDraft Draft, bool Live, Encoding Encoding,
        NativeTerrain? Native = null)
    {
        public TerrainDocument Source => Vmf ?? throw new InvalidOperationException("This workspace has no VMF export.");
        public IReadOnlyDictionary<int, TerrainFace> Baseline => Native?.Faces ?? Source.Faces;
        public TerrainSeamAnalysis? Index { get; set; }
        public TerrainSeamAnalysis Analysis => Index ??= TerrainSeams.Analyze(Draft.Current);
    }
    private Workspace? _current;
    private (int Pid, string Exe, bool PlusPlus)? _verifiedEditor;

    // The loaded editor family stays constant over a process lifetime. Avoid rehashing
    // a large editor DLL on each read and stroke. Recheck on attachment changes.
    private bool IsPlusPlus(HammerProcess p)
    {
        if (_verifiedEditor is { } known && known.Pid == p.ProcessId && known.Exe == p.ExePath)
            return known.PlusPlus;
        bool plusPlus = StatusTools.Identify(registry, p.ExePath).Build?.Family == "hammerplusplus";
        _verifiedEditor = (p.ProcessId, p.ExePath, plusPlus);
        return plusPlus;
    }
    private object Gate => brushes.DocumentGate;
    private static float[] XYZ(Vector3 v) => [v.X, v.Y, v.Z];
    private static Vector3 V(float[] xyz) => xyz is { Length: 3 } && xyz.All(float.IsFinite) ? new(xyz) :
        throw new ArgumentException("Expected [x,y,z] with finite coordinates.");
    private static bool Recoverable(Exception e) => e is InvalidDataException or IOException or InvalidOperationException
        or UnauthorizedAccessException or ArgumentException or KeyNotFoundException or FormatException or NotSupportedException or OverflowException
        or TimeoutException or System.Text.Json.JsonException or OperationCanceledException;

    private (Binding Bound, TerrainLive? Editor) Bind()
    {
        if (target.Control.Paused) throw new InvalidOperationException("The agent is paused.");
        var process = target.SavedVmf is null ? target.Current() : null;
        var path = target.SavedVmf ?? process?.OpenMapPath;
        if (process is { IsSource2: true } || path is null || !Path.IsPathFullyQualified(path) ||
            !path.EndsWith(".vmf", StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
            throw new InvalidOperationException("Open a saved Source 1 VMF in Hammer or start the CLI with --vmf FILE.");

        var file = new FileInfo(path);
        int? version;
        try { version = VmfVersionInfo.Read(path).MapVersion; }
        catch (InvalidDataException) { version = null; } // Some external VMF exporters omit versioninfo.
        TerrainLive? editor = null;
        nint document = 0;
        if (version is not null && process is { HasShellChannel: true } p && IsPlusPlus(p))
        {
            var known = _current?.Native != null ? _current.Bound : _preview?.Bound;
            var window = target.Adapter?.CanUseTerrain == true && known != null && known.Pid == p.ProcessId &&
                string.Equals(known.Path, path, StringComparison.OrdinalIgnoreCase)
                ? HammerBrushWindow.ForNativeTerrain(p, known.Window)
                : new HammerBrushWindow(p);
            document = window.Document;
            editor = new(target, p, window, path, start => _metrics.Record("VMF export", start));
        }
        return (new(process?.ProcessId ?? 0, document, path, file.Length, file.LastWriteTimeUtc.Ticks,
            version, editor is not null), editor);
    }

    // Only numeric rows change. Preserve unrelated bytes, even in old code-page VMFs,
    // without guessing which Windows locale the mapper used.
    internal static (string Text, Encoding Encoding) ReadSaved(string path)
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble))
            return (new UTF8Encoding(true, true).GetString(bytes, 3, bytes.Length - 3), new UTF8Encoding(true, true));
        if (bytes.AsSpan().Contains((byte)0))
            throw new InvalidDataException("Expected a text VMF in UTF-8 or an 8-bit encoding.");
        try { return (new UTF8Encoding(false, true).GetString(bytes), new UTF8Encoding(false, true)); }
        catch (DecoderFallbackException) { return (Encoding.Latin1.GetString(bytes), Encoding.Latin1); }
    }

    private Workspace Get(string token)
    {
        var state = Get();
        state.Draft.Require(token);
        return state;
    }

    private Workspace Get()
    {
        var current = _current ?? throw new InvalidOperationException("Start with terrain_inspect.");
        if (Bind().Bound != current.Bound)
            throw new InvalidOperationException("The active document or saved revision changed. Discard the old draft and inspect again.");
        return current;
    }

    private object Run(Func<object> action, [System.Runtime.CompilerServices.CallerMemberName] string operation = "")
    {
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        lock (Gate)
        {
            try { return action(); }
            catch (Exception e) when (Recoverable(e)) { return new { ok = false, error = e.Message }; }
            finally { _metrics.Record(operation, started); }
        }
    }

    [McpServerTool(Name = "terrain_inspect", Destructive = false)]
    [Description("Inspect Source 1 displacement grids. Defaults to native live grids in Auto with the matching Hammer++ adapter. Checks for new grid data on each clean native read. Staged edits stay local until terrain_sync. Use native=false for legacy VMF export or live=false for the saved file. Legacy snapshots are cached until refresh=true. Returns a revision token for staging. Optional center [x,y,z] and radius filter grid bounds, sideIds filters faces. vertices=true returns XYZ and alpha per vertex. No map changes.")]
    public object Inspect(int[]? sideIds = null, float[]? center = null, float radius = 512, bool vertices = false,
        int offset = 0, int limit = 32, bool live = true, bool refresh = false, bool? native = null, int[]? brushIds = null) =>
        Run(() => InspectCore(sideIds, center, radius, vertices, offset, limit, live, refresh, native, brushIds));

    private object InspectCore(int[]? sideIds, float[]? center, float radius, bool vertices, int offset, int limit,
        bool live, bool refresh, bool? native, int[]? brushIds, int? boostSeconds = null)
    {
        if (boostSeconds is < 0 or > 30) throw new ArgumentException("Use boostSeconds 0..30.");
        var (bound, editor) = Bind();
        bool useNative = native ?? (live && editor != null && (_current is { Live: true } && _current.Bound == bound
            ? _current.Native != null : target.Adapter?.CanUseTerrain == true));
        if (useNative && (!live || editor == null || target.Adapter?.CanUseTerrain != true))
            throw new InvalidOperationException("Native terrain requires Hammer++ 8873 x64 with the current adapter and Auto mode. Use native=false for ordinary inspection.");
        live &= editor is not null;
        if (refresh || useNative && _current?.Draft.ChangedCount == 0 || _current is null || _current.Bound != bound || _current.Live != live || (_current.Native != null) != useNative)
        {
            if (_current?.Draft.ChangedCount > 0) throw new InvalidOperationException("Apply or discard staged changes first.");
            if (useNative)
            {
                var old = _current?.Bound == bound ? _current.Native : null;
                var frame = ReadNative(bound, _preview?.Bound == bound ? _preview.Value.Frame : old, boostSeconds ?? -1);
                if (old?.Revision != frame.Revision) _current = NativeWorkspace(bound, frame);
                _preview = (bound, frame);
            }
            else
            {
                var (text, encoding) = live ? (editor!.Capture(), new UTF8Encoding(false, true)) : ReadSaved(bound.Path);
                var terrain = TerrainDocument.Parse(text);
                if (Bind().Bound != bound) throw new InvalidOperationException("Document changed during inspection.");
                _current = new(bound, terrain, new(terrain.Faces.Values), live, encoding);
            }
        }
        var state = _current!;
        var draft = state.Draft;
        IEnumerable<TerrainFace> faces = sideIds != null ? Select(state, sideIds) :
            state.Native != null && draft.ChangedCount == 0 ? state.Native.Faces.Values : draft.Current;
        if (brushIds != null)
        {
            if (brushIds.Length is < 1 or > 8192) throw new ArgumentException("Supply 1..8192 brush IDs.");
            var ids = brushIds.ToHashSet();
            faces = faces.Where(f => ids.Contains(f.BrushId));
        }
        var c = center == null ? (Vector3?)null : V(center);
        if (offset < 0 || limit < 1 || !float.IsFinite(radius) || radius < 0)
            throw new ArgumentException("offset and radius must be nonnegative and limit positive.");
        var region = faces.Select(f => (face: f, lo: f.Points.Aggregate(Vector3.Min), hi: f.Points.Aggregate(Vector3.Max)))
            .Where(a => c is not { } v || Vector3.Distance(Vector3.Clamp(v, a.lo, a.hi), v) <= radius).ToArray();
        var page = region.Skip(offset).Take(Math.Min(limit, vertices ? 8 : 500)).ToArray();
        return new
        {
            ok = true,
            token = draft.Token,
            source = useNative ? "native grids" : live ? "live snapshot" : "saved VMF",
            nativeAvailable = editor != null && target.Adapter?.CanUseTerrain == true,
            nativeRead = useNative ? _lastRead : null,
            nativeRevision = state.Native?.Revision,
            paintHit = useNative && draft.ChangedCount == 0 ? _paintHit : null,
            bound.LiveAvailable,
            directCandidate = live && target.Adapter is { Connected: true, CanMoveCamera: true,
                Hello: { Build: TerrainLive.PaintBuild } hello } && hello.Pid == bound.Pid,
            copyOnly = !bound.LiveAvailable,
            encoding = state.Encoding.WebName,
            path = bound.Path,
            mapVersion = bound.Version,
            total = region.Length,
            staged = draft.ChangedCount,
            nextOffset = offset + page.Length < region.Length ? offset + page.Length : (int?)null,
            faces = page.Select(x => new
            {
                x.face.SideId,
                x.face.BrushId,
                x.face.Material,
                x.face.Power,
                x.face.Size,
                nativeEditable = state.Native?.CanPaint(x.face.SideId),
                min = XYZ(x.lo),
                max = XYZ(x.hi),
                alphaRange = new[] { x.face.Alpha.Min(), x.face.Alpha.Max() },
                vertices = vertices ? x.face.Points.Select((p, i) => new
                {
                    row = i / x.face.Size,
                    column = i % x.face.Size,
                    position = XYZ(p),
                    alpha = x.face.Alpha[i],
                    basis = XYZ(x.face.Base[i])
                }) : null
            })
        };
    }

    private static TerrainFace[] Select(Workspace s, int[] ids)
    {
        if (ids is not { Length: > 0 and <= 8192 } || ids.Distinct().Count() != ids.Length)
            throw new ArgumentException("Supply 1..8192 distinct displacement side IDs.");
        return ids.Select(s.Draft.Face).ToArray();
    }

    [McpServerTool(Name = "terrain_neighbors", ReadOnly = true)]
    [Description("Find full or partial base-edge neighbors of a face, including reversed edges, XYZ and alpha mismatches. Edge 0 is first column downward, 1 last row rightward, 2 last column upward, 3 first row leftward.")]
    public object Neighbors(int sideId) => Run(() =>
    {
        var s = Get();
        _ = s.Draft.Face(sideId);
        return new { token = s.Draft.Token, seams = s.Analysis.Seams.Where(x => x.SideA == sideId || x.SideB == sideId).ToArray() };
    });

    [McpServerTool(Name = "terrain_find_gaps", ReadOnly = true)]
    [Description("Measure XYZ and optionally alpha differences along matching base edges. Includes neighbors outside sideIds. Review intentional openings before sewing. Tolerances are HU and alpha 0..255.")]
    public object Gaps(int[]? sideIds = null, float tolerance = .1f, float? alphaTolerance = null, int offset = 0, int limit = 50) => Run(() =>
    {
        var s = Get();
        if (sideIds != null) _ = Select(s, sideIds);
        if (!float.IsFinite(tolerance) || tolerance < 0 || alphaTolerance is < 0 or > 255 || offset < 0 || limit < 1)
            throw new ArgumentException("Check tolerance, alphaTolerance, offset and limit.");
        var subset = sideIds?.ToHashSet();
        var all = s.Analysis.Seams.Where(e => subset == null || subset.Contains(e.SideA) || subset.Contains(e.SideB)).ToArray();
        var hits = all.Where(e => e.MaxGap > tolerance || e.MaxAlphaGap > alphaTolerance)
            .OrderByDescending(e => e.MaxGap).ToArray();
        return new { token = s.Draft.Token, edges = all.Length, total = hits.Length, hits = hits.Skip(offset).Take(Math.Min(limit, 500)).ToArray() };
    });

    [McpServerTool(Name = "terrain_validate", ReadOnly = true)]
    [Description("Check all terrain triangles and changes to XYZ and alpha seams, including outside neighbors. Existing defects and newly introduced defects are reported separately.")]
    public object Validate() => Run(() =>
    {
        var s = Get();
        var result = TerrainSeams.Validate(s.Draft.Current, s.Draft.Original);
        return new
        {
            token = s.Draft.Token,
            result.IsValid,
            result.DegenerateTriangles,
            result.InvertedTriangles,
            result.NewDegenerateTriangles,
            result.NewInvertedTriangles,
            result.RegressedSeams,
            total = result.Issues.Count,
            issues = result.Issues.Take(100).ToArray(),
            seamCount = s.Analysis.Seams.Count,
            s.Analysis.MaxGap,
            s.Analysis.MaxAlphaGap
        };
    });

    private static object Stage(Workspace state, IEnumerable<TerrainFace> faces, object? details = null)
    {
        var draft = state.Draft;
        int changed = draft.Stage(faces);
        if (changed > 0) state.Index = null;
        return new
        {
            ok = true,
            draft.Token,
            changedFaces = changed,
            stagedFaces = draft.ChangedCount,
            draft.UndoDepth,
            details,
            next = "In memory only. Use terrain_preview, terrain_validate, then terrain_apply or terrain_history."
        };
    }
    private static object Stroke(Workspace state, TerrainEditResult result) =>
        Stage(state, result.Faces, new
        {
            changedVertices = result.Deltas.Count,
            result.MissedVertices,
            maxMovement = result.Deltas.Select(d => Vector3.Distance(d.Before, d.After)).DefaultIfEmpty().Max()
        });

    [McpServerTool(Name = "terrain_dab", Destructive = false)]
    [Description("Stage one Hammer++ non-spatial Add brush dab at a zero-based interior row and column. Channel x, y or z with signed amount up to 128 HU, or alpha up to ±255. Size 1, 3, 5 or 7. The footprint must avoid borders. Preview and validate, then terrain_apply with direct=true for one native Undo on supported editors, otherwise a separate VMF.")]
    public object Dab(string token, int sideId, int row, int column, string channel, float amount, int size = 1) => Run(() =>
    {
        var s = Get(token);
        var dab = new TerrainDab(sideId, row, column, channel, amount, size);
        return Stage(s, [dab.Apply(s.Draft.Face(sideId))]);
    });

    [McpServerTool(Name = "terrain_sculpt", Destructive = false)]
    [Description("Stage a batch sculpt with a circular brush. center and optional axis are XYZ arrays. mode: raise, lower, smooth or flatten. amount in HU, smooth uses 0..1. Falloff: smooth, constant, linear, gaussian. Boundaries protected by default. Returns the next token.")]
    public object Sculpt(string token, int[] sideIds, float[] center, float radius, string mode, float amount = 1,
        float strength = 1, string falloff = "smooth", bool preserveBorders = true, float maxMove = 256,
        float? flattenHeight = null, int iterations = 1, float[]? axis = null) => Run(() =>
    {
        var s = Get(token);
        return Stroke(s, TerrainEdits.Sculpt(Select(s, sideIds), mode, new(V(center), radius, strength, falloff, preserveBorders, maxMove),
            amount, flattenHeight, iterations, axis == null ? null : V(axis)));
    });

    [McpServerTool(Name = "terrain_paint_alpha", Destructive = false)]
    [Description("Stage a batch Paint Alpha stroke, alpha 0..255. Only VMF alpha rows change. center=[x,y,z]. Falloff: smooth, constant, linear or gaussian. Returns the next token.")]
    public object Paint(string token, int[] sideIds, float[] center, float radius, float alpha, float strength = 1,
        string falloff = "smooth", bool preserveBorders = true) => Run(() =>
    {
        var s = Get(token);
        return Stroke(s, TerrainEdits.PaintAlpha(Select(s, sideIds), new(V(center), radius, strength, falloff, preserveBorders), alpha));
    });

    [McpServerTool(Name = "terrain_sew", Destructive = false)]
    [Description("Stage Sew for selected connected edges. Anchor average, source or target, first side is source unless sourceSideId given. Handles mixed powers and partial matches. Caps movement and rejects new damage to other neighbors. Alpha sewing is optional.")]
    public object Sew(string token, int[] sideIds, float maxMove = 64, bool sewAlpha = false, string anchor = "average", int? sourceSideId = null) => Run(() =>
    {
        var s = Get(token);
        _ = Select(s, sideIds);
        if (!Enum.TryParse<TerrainSeamAnchor>(anchor, true, out var type)) throw new ArgumentException("Use average, source or target.");
        var result = TerrainSeams.Sew(s.Draft.Current, sideIds, new(MaxMovement: maxMove, SewAlpha: sewAlpha, Anchor: type, SourceSideId: sourceSideId));
        return Stage(s, result.ChangedSideIds.Select(id => result.Faces.First(f => f.SideId == id)),
            new { result.ChangedVertices, result.MaxMovement });
    });

    [McpServerTool(Name = "terrain_conform", Destructive = false)]
    [Description("Stage projection onto targetIds (saved prop, brush or face IDs) and/or triangles (flat array of XYZ vectors, triples per triangle). Use configName for props. direction defaults to down, depth is ray length, offset shifts back against ray. Center is XYZ.")]
    public object Conform(string token, int[] sideIds, float[] center, float radius, int[]? targetIds = null, float[][]? triangles = null,
        float[]? direction = null, float depth = 256, float offset = 0, string? configName = null, float strength = 1, string falloff = "smooth",
        bool preserveBorders = true, float maxMove = 256, bool requireAll = false) => Run(() =>
    {
        var s = Get(token);
        var selected = Select(s, sideIds);
        var config = targetIds is { Length: > 0 } ? data.Select(configName).Active : null;
        var mesh = TerrainEdits.BuildTarget(s.Bound.Path, targetIds, config == null ? null : data.Assets(config), triangles?.Select(V).ToArray());
        return Stroke(s, TerrainEdits.Conform(selected, mesh, new(V(center), radius, strength, falloff, preserveBorders, maxMove),
            direction == null ? null : V(direction), depth, offset, requireAll));
    });

    [McpServerTool(Name = "terrain_set_vertices", Destructive = false)]
    [Description("Stage exact world XYZ positions and/or alpha by face, row and column. Bounded by maxMove from current grid. No file or editor changes before terrain_apply.")]
    public object Vertices(string token, TerrainVertex[] vertices, float maxMove = 64) => Run(() =>
    {
        var s = Get(token);
        return Stage(s, PlanVertices(s.Draft.Face, vertices, maxMove));
    });

    private static List<TerrainFace> PlanVertices(Func<int, TerrainFace> read, TerrainVertex[] vertices, float maxMove)
    {
        if (vertices is not { Length: > 0 and <= 250000 } || vertices.Any(x => x == null) ||
            maxMove < 0 || !float.IsFinite(maxMove))
            throw new ArgumentException("Supply 1..250000 vertices and a nonnegative movement limit.");
        var changed = new List<TerrainFace>();
        foreach (var group in vertices.GroupBy(x => x.SideId))
        {
            var f = read(group.Key);
            var p = (Vector3[])f.Points.Clone();
            var a = (float[])f.Alpha.Clone();
            var seen = new HashSet<int>();
            foreach (var v in group)
            {
                int i = v.Row * f.Size + v.Column;
                if ((uint)v.Row >= f.Size || (uint)v.Column >= f.Size || !seen.Add(i) || v.Position == null && v.Alpha == null)
                    throw new ArgumentException("Invalid or duplicate vertex address.");
                if (v.Position != null && Vector3.Distance(f.Points[i], p[i] = V(v.Position)) > maxMove)
                    throw new ArgumentException("Movement exceeds maxMove.");
                if (v.Alpha is float alpha)
                    a[i] = float.IsFinite(alpha) && alpha >= 0 && alpha <= 255 ? alpha : throw new ArgumentException("Alpha outside 0..255.");
            }
            changed.Add(f with { Points = p, Alpha = a });
        }
        return changed;
    }

    [McpServerTool(Name = "terrain_power", Destructive = false)]
    [Description("Stage a power 2, 3 or 4 resampling for selected standard displacement grids. Review topology and neighboring edges before applying.")]
    public object Power(string token, int[] sideIds, int power) => Run(() =>
    {
        var s = Get(token);
        return Stage(s, Select(s, sideIds).Select(f => TerrainDocument.Resample(f, power)).ToArray());
    });

    [McpServerTool(Name = "terrain_history", Destructive = false)]
    [Description("Undo one staged stroke or discard this whole in-memory draft. Does not issue Hammer Undo.")]
    public object History(string token, string action = "undo") => Run(() =>
    {
        var s = _current ?? throw new InvalidOperationException("No draft.");
        s.Draft.Require(token);
        if (action == "discard") { _current = null; return new { ok = true, discarded = true }; }
        if (action != "undo") throw new ArgumentException("Use undo or discard.");
        s.Draft.Undo();
        s.Index = null;
        return new { ok = true, s.Draft.Token, s.Draft.UndoDepth, stagedFaces = s.Draft.ChangedCount };
    });

    [McpServerTool(Name = "terrain_preview", ReadOnly = true)]
    [Description("Render comparative PNG of original and staged terrain. view: isometric, perspective, top, front, side, alpha or seams. Optionally add nearby PLAYERCLIP lines from the saved VMF. Give sideIds or stage an edit first.")]
    public CallToolResult Preview(int[]? sideIds = null, string view = "isometric", int size = 1400, bool playerClip = false)
    {
        lock (Gate)
        {
            try
            {
                var s = Get();
                var ids = sideIds ?? s.Draft.Changes.Keys.ToArray();
                var current = Select(s, ids);
                if (current.Length > 256) throw new ArgumentException("Preview a local region of at most 256 faces.");
                var before = ids.Select(i => s.Baseline[i]).ToArray();
                var clip = playerClip ? TerrainPreview.BuildPlayerClipOverlays(s.Bound.Path, current) : null;
                var png = TerrainPreview.Render(before, current, view, size, clip);
                return new()
                {
                    Content = [new TextContentBlock{ Text=$"Terrain {view}, {ids.Length} sides, token {s.Draft.Token}. Geometry preview, not a game render."},
                    ImageContentBlock.FromBytes(png,"image/png")]
                };
            }
            catch (Exception e) when (Recoverable(e))
            {
                return new() { IsError = true, Content = [new TextContentBlock { Text = e.Message }] };
            }
        }
    }

    [McpServerTool(Name = "terrain_apply", Destructive = true)]
    [Description("Use direct=true on native grids for a validated multi-face Hammer++ batch with unchanged IDs and one native Undo. Does not export, move camera, change selection or restore a minimized window. Native refusals never replace brushes. Default writes a checked VMF copy in generated/ (live exports require a restored window). Legacy live snapshots allow a single direct dab with camera movement or explicit allowClipboardOverwrite=true replacement with new IDs. Never saves original. On mode=inspect stop and review the editor before doing anything else.")]
    public TerrainApplied Apply(string token, bool live = true, bool allowClipboardOverwrite = false, bool openCopy = false,
        bool direct = false)
    {
        TerrainApplied Refuse(string reason) => new(false, "refused", reason);
        try
        {
            Workspace state;
            lock (Gate)
            {
                state = Get(token);
                if (state.Draft.ChangedCount == 0) return Refuse("No staged changes.");
            }
            if (direct && (!live || allowClipboardOverwrite || openCopy))
                return Refuse("Use direct=true with live=true, allowClipboardOverwrite=false and openCopy=false.");
            if (state.Native != null && (allowClipboardOverwrite || openCopy))
                return Refuse("Native sessions never replace brushes or switch tabs. Use direct=true or request a VMF copy.");
            bool replace = !direct && state.Bound.LiveAvailable && live && allowClipboardOverwrite;
            openCopy &= state.Bound.LiveAvailable && !direct;
            string detail = direct && state.Native != null ? $"paint {state.Draft.ChangedCount} displacement(s), one native Undo, no file or clipboard changes" :
                direct ? "write a separate VMF and attempt one native paint dab (moves camera and selects face, same IDs)" :
                replace ? "replace terrain in Hammer (new IDs, clipboard overwritten) and write a separate VMF" :
                "write a separate terrain VMF" + (openCopy ? " and open it" : "");
            return target.Changes.Run($"Terrain on {Path.GetFileName(state.Bound.Path)}: {detail}", () =>
            {
                lock (Gate)
                {
                    try
                    {
                        if (Get(token) != state) return Refuse("Draft changed before approval.");
                        long started = System.Diagnostics.Stopwatch.GetTimestamp();
                        var result = Commit(state, replace, openCopy, direct);
                        _metrics.Record("Apply", started);
                        if (result.Mode == "inspect" || result.Ok && result.Token == null) _current = null;
                        log.Write($"terrain: {result.Mode}, {result.Message}");
                        return result;
                    }
                    catch (Exception ex) when (Recoverable(ex)) { return Refuse(ex.Message); }
                }
            }, a => (a.Ok, a.Message), Refuse);
        }
        catch (Exception ex) when (Recoverable(ex)) { return Refuse(ex.Message); }
    }

    private TerrainApplied Commit(Workspace s, bool replace, bool openCopy, bool direct)
    {
        var (bound, editor) = Bind();
        if (bound != s.Bound) throw new InvalidOperationException("The selected document changed.");
        if (s.Native != null && editor != null)
        {
            if (direct) return CommitNative(s);
            return CopyNative(s, editor);
        }
        var changes = s.Draft.Changes;
        var path = bound.Path;
        string text;
        TerrainDocument source;
        string? failure = null;
        var encoding = s.Encoding;
        if (editor is not null && (s.Live || replace))
        {
            try
            {
                text = editor.Capture();
                encoding = new UTF8Encoding(false, true);
                source = s.Source.MatchesSource(text) ? s.Source : TerrainDocument.Parse(text);
                if (!ReferenceEquals(source, s.Source) && !SameSurface(source, s.Source))
                    throw new InvalidDataException("Live terrain changed since inspection. Sync the draft with terrain_sync.");
            }
            catch (Exception ex) when ((ex is InvalidOperationException or IOException) && !target.Control.Paused)
            {
                // Capture failed. The saved source or the explicitly inspected export still yields a separate draft.
                editor.Check();
                failure = $"Live capture unavailable ({ex.Message}). Copy based on the inspected snapshot only.";
                replace = false;
                source = s.Source;
                encoding = s.Encoding;
                text = source.Render(new Dictionary<int, TerrainFace>());
            }
        }
        else
        {
            (text, encoding) = ReadSaved(path);
            source = s.Source;
            if (!encoding.Equals(s.Encoding) || !source.MatchesSource(text))
                throw new InvalidDataException("Saved VMF content changed.");
        }

        var (edited, roundTrip) = source.RenderChecked(changes);
        var report = TerrainSeams.Validate(roundTrip.Values.ToArray(), source.Faces.Values.ToArray());
        if (!report.IsValid) throw new InvalidDataException($"Cannot apply: {report.Issues.First().Message}");
        editor?.Check();
        if (Bind().Bound != bound) throw new InvalidOperationException("Map changed before writing.");
        string copy = TerrainLive.WriteNew(path, edited, "edit", encoding);
        if (File.ReadAllText(copy, encoding) != edited) throw new IOException("VMF copy verification failed.");
        if (editor is null)
            return new(true, "copy", "Verified separate VMF. Original unchanged. No editor or clipboard operations.", copy);
        if (direct)
        {
            if (failure != null || !s.Live)
                return new(true, "copy", failure ?? "Direct painting requires a live inspection. Verified separate VMF only.", copy);
            if (changes.Count != 1 || changes.Values.First() is not { } expected ||
                TerrainDab.Match(source.Faces[expected.SideId], expected) is not { } dab)
                return new(true, "copy", "This edit cannot be made with one native dab. Verified separate VMF only.", copy);
            return editor.PaintDirect(text, source, expected, dab, copy);
        }
        int[] brushIds = changes.Values.Select(f => f.BrushId).Distinct().ToArray();
        var result = editor.Apply(text, edited, roundTrip, brushIds, copy, replace, openCopy);
        return failure == null ? result : result with { Message = failure + " " + result.Message };
    }

    private static bool SameSurface(TerrainDocument now, TerrainDocument original) =>
        now.Faces.Count == original.Faces.Count &&
        original.Faces.All(p => now.Faces.TryGetValue(p.Key, out var f) && f.BrushId == p.Value.BrushId &&
            f.Base.AsSpan().SequenceEqual(p.Value.Base) && TerrainPatch.Equivalent(f, p.Value, 0) &&
            f.Alpha.AsSpan().SequenceEqual(p.Value.Alpha));
}
