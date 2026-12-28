using System.ComponentModel;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;
using HammerMcp.Core.Maps;
using HammerMcp.Shell;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace HammerMcp.Server.Tools;

/// <summary>Explicit repeatable inspection cameras and saved-map geometry under the live camera/selection.</summary>
[McpServerToolType]
[SupportedOSPlatform("windows")]
public sealed class VisionTools(HammerTarget target, TerrainTools? terrain = null)
{
    private sealed record Binding(int Pid, long StartedUtcTicks, nint Document, string Path);
    private sealed record Frame(CameraTourPlan.View View, float? Fov, IReadOnlyList<ImageContentBlock> Images);
    private sealed record Baseline(Binding Binding, CameraTourPlan Plan, int Size, DateTime At, IReadOnlyList<Frame> Frames, string Source);
    private readonly Dictionary<string, Baseline> _baselines = new(StringComparer.Ordinal);
    private SemaphoreSlim _tourGate => target.CameraGate;
    private readonly SavedMapPickingCache _picking = new();

    [McpServerTool(Name = "camera_tour", Destructive = false, OpenWorld = false)]
    [Description("Capture an explicit camera tour and repeat its exact positions for before/after comparison. action=baseline requires 1-6 named views with position [x,y,z] and target [x,y,z]; saves images in server memory under id. action=compare accepts only id and returns paired before/current images from those fixed positions. action=forget removes a baseline. Binds to the same process, document and map path; refuses map switches. Verifies camera pose and FOV before each frame and restores the original camera on completion, failure or cancellation. Moves 2D views too. Requires a connected camera-capable adapter. Captures live unsaved appearance; picking separately reads saved geometry. At most three baselines; not while the user is moving the camera or loading a map.")]
    public async Task<CallToolResult> TourAsync(string id, string action = "baseline", CameraTourView[]? views = null,
        [Description("Baseline source is capture (window) or editor (direct D3D9, including minimized). Compare reuses the saved source.")] string? source = null,
        [Description("Baseline maximum image dimension, 128-1280; comparisons reuse its value.")] int maxSize = 1000,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 80)
            return Error("id must be a nonempty label of at most 80 characters.");
        if (action is not ("baseline" or "compare" or "forget"))
            return Error("action must be baseline, compare or forget.");
        if (!await _tourGate.WaitAsync(0, cancellationToken))
            return Error("Hammer camera busy. Wait until the current operation has finished.");
        try
        {
            if (action == "forget")
                return Text(_baselines.Remove(id) ? $"Forgot baseline '{id}'." : $"No baseline '{id}' is stored.");
            CameraTourPlan plan;
            Baseline? baseline = null;
            if (action == "baseline")
            {
                source ??= "capture";
                if (source is not ("editor" or "capture")) return Error("Choose editor or capture for a camera tour.");
                if (_baselines.ContainsKey(id))
                    return Error("This id already has a baseline. Compare it, or forget it explicitly before replacing it.");
                if (_baselines.Count >= 3)
                    return Error("Three baselines are stored; forget one before creating another.");
                if (maxSize is < 128 or > 1280)
                    return Error("maxSize must be between 128 and 1280.");
                plan = CameraTourPlan.Create(views ?? []);
            }
            else
            {
                if (views is not null)
                    return Error("compare reuses the saved exact viewpoints; omit views.");
                if (!_baselines.TryGetValue(id, out baseline))
                    return Error("No baseline with this id is stored in this server session.");
                if (source != null && source != baseline.Source) return Error("Compare must use the original capture source.");
                source = baseline.Source;
                plan = baseline.Plan;
                maxSize = baseline.Size;
            }
            if (target.Control.Paused)
                return Error("The user paused the agent; resume before moving the camera.");
            if (target.Adapter is not { Connected: true, CanMoveCamera: true } adapter)
                return Error("Camera tours require the connected adapter and a known camera layout. The CLI must be started with --adapter to opt in.");
            var editor = target.Current() ?? throw new InvalidOperationException("No Hammer is attached.");
            var binding = Bind(editor);
            if (baseline is not null && baseline.Binding != binding)
                return Error("The baseline belongs to a different process, active document or saved map. Create a new baseline id.");
            bool direct = source == "editor";
            if (direct && !adapter.CanRenderFrame) return Error("Require hammer_status.adapter.editorFrame.");
            async Task<JsonObject> WaitForPose(CameraTourPlan.View expected, CancellationToken token)
            {
                // Hammer can return the new origin before publishing the new view matrix.
                if (!direct) await Task.Delay(400, token);
                long started = Stopwatch.GetTimestamp();
                while (true)
                {
                    EnsureBound(binding);
                    var current = await adapter.ReadLiveAsync("get_camera", token);
                    CheckAnswer(current);
                    if (expected.Matches(Vector(current, "position"), Vector(current, "forward"))) return current;
                    if (Stopwatch.GetElapsedTime(started).TotalMilliseconds > 700)
                        throw new InvalidOperationException($"Camera did not reach viewpoint '{expected.Name}'.");
                    await Task.Delay(20, token);
                }
            }
            var home = await adapter.ReadLiveAsync("get_camera", cancellationToken);
            CheckAnswer(home);
            var homePosition = Vector(home, "position");
            var homeForward = MapPicking.ScreenDirection(Vector(home, "forward"), .5f, .5f, 90, 1);
            var frames = new List<Frame>();
            var content = new List<ContentBlock>();
            var failed = false;
            using var drawing = !direct && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393) ? HammerViewportCapture.KeepDrawing(editor) : null;
            try
            {
                foreach (var view in plan.Views)
                {
                    EnsureBound(binding);
                    if (target.Control.Paused)
                        throw new InvalidOperationException("The user paused the agent during the tour.");
                    CheckAnswer(await adapter.MoveCameraAsync(view.Position, view.Target, cancellationToken));
                    var camera = await WaitForPose(view, cancellationToken);
                    var fov = Number(camera, "fov");
                    var previous = baseline?.Frames[frames.Count];
                    if (previous is not null && previous.Fov != fov)
                        throw new InvalidOperationException($"Camera FOV changed at '{view.Name}'; comparison would not use the same projection.");
                    var shot = direct
                        ? await ViewportLiveTools.EditorFrameAsync(target, editor, maxSize, cancellationToken)
                        : await new ViewportTools(target).CaptureAsync("3d", maxSize, cancellationToken);
                    if (shot.IsError == true)
                        throw new InvalidOperationException(string.Join(" ", shot.Content.OfType<TextContentBlock>().Select(c => c.Text)));
                    var images = shot.Content.OfType<ImageContentBlock>().ToArray();
                    if (images.Length != 1)
                        throw new InvalidOperationException("A repeatable tour requires exactly one visible 3D viewport. Restore a single camera pane and retry.");
                    var afterCapture = await adapter.ReadLiveAsync("get_camera", cancellationToken);
                    CheckAnswer(afterCapture);
                    if (!view.Matches(Vector(afterCapture, "position"), Vector(afterCapture, "forward")) || Number(afterCapture, "fov") != fov)
                        throw new InvalidOperationException("The camera changed during capture; frame discarded.");
                    EnsureBound(binding);
                    if (previous is not null && !SameImageSize(previous.Images[0], images[0]))
                        throw new InvalidOperationException("Viewport dimensions changed since the baseline; restore the original layout before comparing.");
                    frames.Add(new(view, fov, images));
                    content.Add(new TextContentBlock
                    {
                        Text = JsonSerializer.Serialize(new
                        {
                            source, view = view.Name,
                            position = Coordinates(view.Position),
                            target = Coordinates(view.Target),
                            fov,
                            baselineAt = baseline?.At,
                            projectionVerified = fov is not null,
                            note = fov is null ? "Camera FOV is not exposed by this build; keep editor FOV and viewport layout unchanged." : null,
                        })
                    });
                    if (previous is not null)
                    {
                        content.Add(new TextContentBlock { Text = "BEFORE" });
                        content.AddRange(previous.Images);
                        content.Add(new TextContentBlock { Text = "CURRENT (compare geometry and appearance in these paired frames)" });
                    }
                    content.AddRange(images);
                    content.AddRange(shot.Content.OfType<TextContentBlock>().Where(c => !c.Text.Contains("viewport (", StringComparison.Ordinal)));
                }
            }
            catch (Exception e) when (Expected(e) || e is OperationCanceledException)
            {
                failed = true;
                content.Add(new TextContentBlock { Text = e is OperationCanceledException ? "Tour cancelled." : e.Message });
            }
            finally
            {
                try
                {
                    EnsureBound(binding);
                    // A nested capture retry may have stopped background drawing after a blank frame.
                    // Restore drawing for the turn as well as the position, even on cancellation.
                    using var restoreDrawing = !direct && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)
                        ? HammerViewportCapture.KeepDrawing(editor) : null;
                    CheckAnswer(await adapter.MoveCameraAsync(homePosition, homePosition + homeForward * 256, CancellationToken.None));
                    await WaitForPose(new("original", homePosition, homePosition + homeForward * 256), CancellationToken.None);
                }
                catch (Exception e) when (Expected(e))
                {
                    failed = true;
                    content.Add(new TextContentBlock { Text = $"Original camera could not be restored: {e.Message}" });
                }
            }
            if (!failed && baseline is null)
            {
                _baselines.Add(id, new(binding, plan, maxSize, DateTime.UtcNow, frames, source));
                content.Insert(0, new TextContentBlock { Text = $"Stored baseline '{id}' ({frames.Count} fixed viewpoints). Call camera_tour with action=compare and this id after edits." });
            }
            return new() { Content = content, IsError = failed };
        }
        catch (Exception e) when (Expected(e))
        {
            return Error(e.Message);
        }
        finally
        {
            _tourGate.Release();
        }
    }

    [McpServerTool(Name = "hammer_pick", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Identify the solid/side or displacement triangle under the live 3D camera ray. Default is the exact center ray. Optional screenX/screenY are normalized 0..1, left-to-right and top-to-bottom; pass projectionId from an editor frame with liveScene=true to use its original projection against current geometry (last 32 frames, no FOV/aspect arguments). Otherwise off-center picking requires explicit horizontalFov in degrees and aspectRatio of the rendered scene (exclude viewport title/borders). Uses actual displaced triangles, never the displacement support hull. Returns hit coordinates, outward normal, solid/side/entity IDs, material, and terrain triangle/barycentric coordinates. Set liveScene=true for unsaved brush and displacement geometry with the scene adapter. Default reads saved geometry. layers=1..32 returns distinct sides front to back, including tool brushes. Check coincident layers before editing. Props and rendering filters are excluded from this raycast. Does not select or modify anything. Needs a connected camera-readable adapter.")]
    public async Task<object> PickAsync(float screenX = .5f, float screenY = .5f, float? horizontalFov = null,
        float? aspectRatio = null, float maxDistance = 32768, bool includeHidden = false, bool liveScene = false, int layers = 8, string? projectionId = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (target.Adapter is not { Connected: true, CanReadCamera: true } adapter)
                return new { error = "A connected camera-readable adapter is required (CLI: opt in with --adapter)." };
            var editor = target.Current() ?? throw new InvalidOperationException("No Hammer is attached.");
            var binding = Bind(editor);
            Vector3 origin, direction;
            if (projectionId != null)
            {
                if (!liveScene || horizontalFov != null || aspectRatio != null)
                    return new { error = "Use projectionId with liveScene=true and omit horizontalFov and aspectRatio." };
                var frame = target.Projections.Resolve(projectionId, binding.Pid, binding.StartedUtcTicks, binding.Document, binding.Path);
                origin = frame.Origin;
                direction = frame.Ray(screenX, screenY);
            }
            else
            {
                if ((screenX != .5f || screenY != .5f) && (horizontalFov is null || aspectRatio is null))
                    return new { error = "Off-center picking requires explicit horizontalFov (degrees) and aspectRatio of the rendered scene; the adapter's FOV convention is not assumed." };
                var camera = await adapter.ReadLiveAsync("get_camera", cancellationToken);
                CheckAnswer(camera);
                origin = Vector(camera, "position");
                direction = MapPicking.ScreenDirection(Vector(camera, "forward"), screenX, screenY, horizontalFov ?? 90, aspectRatio ?? 1);
            }
            var world = liveScene ? terrain?.ReadWorld(binding.Path) ??
                throw new InvalidOperationException("Native live scene access unavailable.") : null;
            var saved = world == null ? _picking.Get(binding.Path, PickingBinding(binding), includeHidden) : null;
            var picker = world == null ? saved!.Picker : terrain!.LivePicker(world, includeHidden);
            var surfaces = picker.PickLayers(origin, direction, maxDistance, layers);
            var hit = surfaces.FirstOrDefault();
            if (saved != null) _picking.EnsureCurrent(saved);
            EnsureBound(binding);
            var vertices = hit is { Displacement: true } && world != null &&
                world.Grids.Faces.TryGetValue(hit.SideId, out var surface)
                ? TerrainPicking.Nearest([surface], hit.Position, float.MaxValue) : null;
            return new
            {
                path = binding.Path,
                savedMapVersion = saved?.MapVersion ?? world?.SavedVersion,
                sceneRevision = world?.Revision,
                source = world != null ? "native brush and terrain geometry" : "saved VMF; unsaved changes and props are excluded",
                ray = new { projectionId, origin = Coordinates(origin), direction = Coordinates(direction), screenX, screenY, horizontalFov, aspectRatio },
                skippedInvalidSolids = picker.SkippedSolids,
                layers = surfaces.Select(h => new
                {
                    h.SolidId, h.SideId, h.EntityId, h.Material, h.Displacement, h.Distance,
                    position = Coordinates(h.Position), coincidentWithFirst = h != hit && h.Distance - hit!.Distance <= .03125f
                }),
                hit = hit is null ? null : new
                {
                    hit.SolidId,
                    hit.SideId,
                    hit.EntityId,
                    hit.ClassName,
                    hit.Material,
                    hit.Displacement,
                    hit.Distance,
                    position = Coordinates(hit.Position),
                    normal = Coordinates(hit.Normal),
                    hit.TriangleIndex,
                    vertexCandidates = vertices,
                    triangle = hit.Triangle?.Select(Coordinates),
                    barycentric = Coordinates(hit.Barycentric),
                },
            };
        }
        catch (Exception e) when (Expected(e))
        {
            return new { error = e.Message };
        }
    }

    [McpServerTool(Name = "selection_inspect", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Resolve the current live adapter solid selection against saved VMF geometry and return verified solid IDs, side IDs, materials, bounds and coordinates. Uses full bounds, face count, textures and owner class when exposed. A match is accepted only when unique; coincident duplicates, unsaved geometry and unsupported selection kinds are reported as unresolved. Does not change selection or export/save the map. Displacement coordinates are triangle meshes (bounded response); set liveScene=true for unsaved geometry and exact selected brush or entity IDs with a capable adapter.")]
    public async Task<object> SelectionAsync([Description("Maximum triangles/face vertices returned per selected solid, 0-256.")] int maxVertices = 64, bool liveScene = false,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (maxVertices is < 0 or > 256)
                return new { error = "maxVertices must be between 0 and 256." };
            if (target.Adapter is not { Connected: true, CanReadLive: true } adapter)
                return new { error = "A connected live-selection adapter is required." };
            var binding = Bind(target.Current() ?? throw new InvalidOperationException("No Hammer is attached."));
            var live = await adapter.ReadLiveAsync("get_selection", cancellationToken);
            CheckAnswer(live);
            if (live["items"] is not JsonArray items)
                return new { error = "Adapter did not return a selection items array." };
            if (items.Count > 64)
                return new { error = "Selection inspection is bounded to 64 objects; narrow the current selection." };
            var world = liveScene ? terrain?.ReadWorld(binding.Path) ??
                throw new InvalidOperationException("Native live scene access unavailable.") : null;
            var saved = world == null ? _picking.Get(binding.Path, PickingBinding(binding), includeHidden: true) : null;
            var picker = world == null ? saved!.Picker : terrain!.LivePicker(world, includeHidden: true);
            var result = new List<object>();
            foreach (var item in items.OfType<JsonObject>())
            {
                int? id = world != null ? (int?)item["id"] : null;
                if ((string?)item["kind"] == "entity" && id.HasValue && world != null &&
                    world.Scene.Entities.TryGetValue(id.Value, out var entity) &&
                    string.Equals(entity.ClassName, (string?)item["className"], StringComparison.OrdinalIgnoreCase) &&
                    entity.Origin is { } position && Vector3.Distance(position, Vector(item, "origin")) <= .01f)
                {
                    result.Add(new { resolved = true, kind = "entity", entityId = id.Value,
                        entity.ClassName, entity.TargetName, entity.HasBrushes, origin = Coordinates(position) });
                    continue;
                }
                if ((string?)item["kind"] != "solid")
                {
                    result.Add(new { resolved = false, kind = (string?)item["kind"], reason = "Cannot confirm this selection. Use hammer_selection for live details." });
                    continue;
                }
                // Displacement bounds describe the support brush in the
                // selection and the open sheet in the renderer.
                var candidates = id.HasValue ? picker.Solids.Where(s => s.Brush.Id == id.Value) :
                    picker.MatchBounds(Vector(item, "mins"), Vector(item, "maxs")).AsEnumerable();
                if (item["faces"] is JsonValue count && count.TryGetValue<int>(out var faceCount))
                    candidates = candidates.Where(s => s.Brush.Faces.Length == faceCount);
                if (item["entity"] is JsonValue owner && owner.TryGetValue<string>(out var className))
                    candidates = candidates.Where(s => s.Brush.ClassName.Equals(className, StringComparison.OrdinalIgnoreCase));
                if (item["textures"] is JsonArray textures)
                {
                    var expected = textures.Select(t => (string?)t ?? "").ToHashSet(StringComparer.OrdinalIgnoreCase);
                    candidates = candidates.Where(s => expected.SetEquals(s.Brush.Faces.Select(f => f.Material)));
                }
                var matches = candidates.ToArray();
                if (matches.Length != 1)
                {
                    result.Add(new
                    {
                        resolved = false,
                        kind = "solid",
                        candidateCount = matches.Length,
                        reason = matches.Length == 0 ? "No exact geometry match." : "Ambiguous bounds/materials. No ID selected."
                    });
                    continue;
                }
                var solid = matches[0];
                var budget = maxVertices;
                var faces = solid.Faces.Select(face =>
                {
                    var countVertices = Math.Min(budget, face.Vertices.Length);
                    if (face.Displacement) countVertices -= countVertices % 3;
                    budget -= countVertices;
                    return new
                    {
                        face.SideId,
                        face.Material,
                        face.Displacement,
                        vertexCount = face.Vertices.Length,
                        vertices = face.Vertices.Take(countVertices).Select(Coordinates).ToArray(),
                        truncated = countVertices < face.Vertices.Length
                    };
                }).ToArray();
                result.Add(new
                {
                    resolved = true,
                    kind = "solid",
                    solidId = solid.Brush.Id,
                    solid.Brush.EntityId,
                    solid.Brush.ClassName,
                    bounds = new { min = Coordinates(solid.Min), max = Coordinates(solid.Max) },
                    sideIds = solid.Brush.Faces.Select(f => f.Id).ToArray(),
                    faces
                });
            }
            if (world != null)
            {
                var confirm = await adapter.ReadLiveAsync("get_selection", cancellationToken);
                CheckAnswer(confirm);
                if (!JsonNode.DeepEquals(items, confirm["items"]))
                    return new { error = "Selection changed while reading the scene. Inspect again." };
            }
            if (saved != null) _picking.EnsureCurrent(saved);
            EnsureBound(binding);
            return new
            {
                path = binding.Path,
                savedMapVersion = saved?.MapVersion ?? world?.SavedVersion,
                sceneRevision = world?.Revision,
                source = world != null ? "native scene matched to live selection" : "saved VMF matched to live selection",
                items = result,
                truncatedLiveSelection = live["count"]?.GetValue<int>() > items.Count
            };
        }
        catch (Exception e) when (Expected(e))
        {
            return new { error = e.Message };
        }
    }

    private Binding Bind(HammerProcess editor)
    {
        if (editor.OpenMapPath is not { } path ||
            !Path.GetExtension(path).Equals(".vmf", StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
            throw new InvalidOperationException("A saved VMF must be open in standalone Source 1 Hammer.");
        var document = new HammerBrushWindow(editor).Document;
        if (document == 0)
            throw new InvalidOperationException("No active Hammer document.");
        using var native = Process.GetProcessById(editor.ProcessId);
        return new(editor.ProcessId, native.StartTime.ToUniversalTime().Ticks, document, Path.GetFullPath(path).ToUpperInvariant());
    }

    private void EnsureBound(Binding expected)
    {
        if (target.Current() is not { } editor || Bind(editor) != expected)
            throw new InvalidOperationException("The attached editor, active document or saved map changed; inspection stopped.");
    }

    private static string PickingBinding(Binding binding) =>
        FormattableString.Invariant($"{binding.Pid}:{binding.StartedUtcTicks}:{binding.Document}");

    internal static Vector3 Vector(JsonObject data, string key)
    {
        if (data[key] is not JsonArray { Count: 3 } array)
            throw new InvalidOperationException($"The adapter did not expose a valid {key} vector.");
        var values = array.Select(v => v?.GetValue<float>() ?? float.NaN).ToArray();
        if (values.Any(v => !float.IsFinite(v)))
            throw new InvalidOperationException($"The adapter returned a nonfinite {key} vector.");
        return new(values);
    }

    private static float? Number(JsonObject data, string key) =>
        data[key] is JsonValue value && value.TryGetValue<float>(out var number) && float.IsFinite(number) ? number : null;

    private static bool SameImageSize(ImageContentBlock a, ImageContentBlock b)
    {
        // PNG IHDR width/height are bytes 16..23; compare exact output dimensions without decoding pixels.
        var x = a.DecodedData.Span;
        var y = b.DecodedData.Span;
        return x.Length >= 24 && y.Length >= 24 && x.Slice(16, 8).SequenceEqual(y.Slice(16, 8));
    }

    internal static void CheckAnswer(JsonObject answer)
    {
        if ((string?)answer["type"] == "error")
            throw new InvalidOperationException((string?)answer["message"] ?? "The adapter could not complete the request.");
    }

    private static float[] Coordinates(Vector3 v) => [v.X, v.Y, v.Z];
    private static bool Expected(Exception e) => e is ArgumentException or InvalidOperationException or InvalidDataException or IOException or
        UnauthorizedAccessException or TimeoutException or ExternalException or JsonException;
    private static CallToolResult Error(string message) => new() { IsError = true, Content = [new TextContentBlock { Text = message }] };
    private static CallToolResult Text(string message) => new() { Content = [new TextContentBlock { Text = message }] };
}
