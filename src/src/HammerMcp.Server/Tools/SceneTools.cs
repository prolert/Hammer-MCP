using System.ComponentModel;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.Versioning;
using System.Text.Json;
using HammerMcp.Core.Assets;
using HammerMcp.Core.Maps;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace HammerMcp.Server.Tools;

/// <summary>Software renderer with an optional live displacement layer. No editor camera, clipboard, document or UI commands.</summary>
[McpServerToolType]
[SupportedOSPlatform("windows")]
public sealed partial class SceneTools(HammerTarget target, GameData data, TerrainTools? terrain = null)
{
    private readonly object _sceneGate = new();
    private readonly SavedMapPickingCache _sceneCache = new();
    private sealed record LastScene(string Id, string Binding, SavedMapPickingCache.Entry Source, SceneFrame Frame, NativeTerrain? Live);
    private LastScene? _lastScene;

    [McpServerTool(Name = "scene_render", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("Render the saved VMF as a colored 3D PNG entirely in software, without Hammer or desktop capture. eye and target are world [x,y,z]; fov is horizontal degrees. Returns renderId for scene_pick and exact depth/ID buffers. Uses real brush/displacement triangles and directional lighting. Optional clipMin/clipMax are world AABB slices (open cuts without caps), highlightIds match brush/side/entity IDs; seams show matching displacement boundaries cyan and gaps red. Models and Source textures are loaded through available game assets, otherwise deterministic colors and warnings. Set liveTerrain=true for native unsaved grids in Hammer++ Auto mode. Other solids, props and UV axes come from the saved file. No baked lighting, shaders, sky or transparent material simulation. Only the latest successful frame remains pickable.")]
    public CallToolResult Render(float[] eye, float[] target, int width = 960, int height = 640,
        float fov = 75, float near = 1, float far = 65536, bool includeHidden = false,
        int[]? highlightIds = null, bool seams = false, float[]? clipMin = null, float[]? clipMax = null,
        string? configName = null, bool models = true, bool textures = true, float[]? up = null,
        bool liveTerrain = false, CancellationToken cancellationToken = default)
    {
        lock (_sceneGate)
        {
            _lastScene = null;
            try
            {
                if (width is < 128 or > 2048 || height is < 128 or > 2048 || (long)width * height > 2_100_000)
                    throw new ArgumentException("Scene dimensions must be 128..2048 with at most 2.1 million pixels.");
                if (highlightIds is { Length: > 8192 }) throw new ArgumentException("Highlight at most 8192 IDs.");
                var (path, binding) = SceneSource();
                var saved = _sceneCache.Get(path, binding, includeHidden);
                var live = liveTerrain ? ReadSurface(path) : null;
                var triangles = SceneGeometry.FromPicker(saved.Picker, live, includeHidden).ToList();
                var warnings = new List<string>();
                if (saved.Picker.SkippedSolids > 0) warnings.Add($"Skipped {saved.Picker.SkippedSolids} invalid or ambiguous saved solids.");
                AssetResolver? assets = null;
                if (models || textures)
                {
                    try
                    {
                        var selection = data.Select(configName);
                        if (selection.Active is { } config) assets = data.Assets(config);
                        if (assets is null) warnings.Add(selection.Problem ?? "Game assets unavailable; using material colors and omitting props.");
                    }
                    catch (Exception e) when (SceneError(e)) { warnings.Add("Game assets unavailable: " + e.Message); }
                }
                var modelTriangles = 0;
                if (models)
                {
                    var props = SceneAssets.Models(path, assets);
                    triangles.AddRange(props.Triangles);
                    modelTriangles = props.Triangles.Count;
                    warnings.AddRange(props.Warnings);
                }
                var loadedTextures = 0;
                if (textures && assets is not null)
                {
                    var materialTextures = new Dictionary<string, SceneTexture?>(StringComparer.OrdinalIgnoreCase);
                    for (var i = 0; i < triangles.Count; i++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var triangle = triangles[i];
                        if (triangle.SolidId == 0) continue; // Model UV/material groups are not represented by StudioMesh yet.
                        if (!materialTextures.TryGetValue(triangle.Material, out var texture))
                        {
                            if (materialTextures.Count >= 128) continue;
                            try
                            {
                                var loaded = SceneAssets.Texture(triangle.Material, assets);
                                if (loaded.Warning is { } warning && warnings.Count < 50) warnings.Add(warning);
                                texture = loaded.Fallback ? null : loaded;
                                if (texture is not null) loadedTextures++;
                            }
                            catch (Exception e) when (SceneError(e))
                            {
                                texture = null;
                                if (warnings.Count < 50) warnings.Add($"Texture {triangle.Material}: {e.Message}");
                            }
                            materialTextures[triangle.Material] = texture;
                        }
                        if (texture is not null) triangles[i] = triangle with { Texture = texture };
                    }
                }
                IReadOnlyList<SceneLine>? lines = null;
                if (seams)
                    try
                    {
                        var faces = live == null ? TerrainDocument.Parse(File.ReadAllText(path)).Faces.Values :
                            live.Faces.Values.Where(f => includeHidden || live.Visible(f.SideId));
                        lines = SceneGeometry.Seams(faces.ToArray());
                    }
                    catch (Exception e) when (SceneError(e)) { warnings.Add("Seam overlay unavailable: " + e.Message); }
                var view = new SceneView(SceneVector(eye), SceneVector(target), width, height, fov, near, far)
                {
                    Up = up is null ? null : SceneVector(up),
                    HighlightIds = highlightIds ?? [],
                    ClipMin = clipMin is null ? null : SceneVector(clipMin),
                    ClipMax = clipMax is null ? null : SceneVector(clipMax),
                };
                var frame = SceneRenderer.Render(triangles, view, lines, cancellationToken);
                _sceneCache.EnsureCurrent(saved);
                if (SceneSource() != (path, binding)) throw new InvalidOperationException("The selected saved map changed while rendering.");
                var id = Guid.NewGuid().ToString("N");
                _lastScene = new(id, binding, saved, frame, live);
                return new()
                {
                    Content =
                    [
                        new TextContentBlock { Text = JsonSerializer.Serialize(new
                        {
                            ok = true, renderId = id, path, source = live == null ? "saved VMF" : "native grids + saved scene",
                            nativeRevision = live?.Revision, savedMapVersion = saved.MapVersion,
                            width, height, eye, target, horizontalFov = fov, near, far, triangles = triangles.Count,
                            modelTriangles, loadedTextures, seams, clipMin, clipMax,
                            warnings = warnings.Distinct().Take(50).ToArray(),
                            note = "Software geometry preview; cut surfaces are uncapped. Pick integer pixel coordinates in this original image using renderId.",
                        }) },
                        ImageContentBlock.FromBytes(frame.Png, "image/png"),
                    ],
                };
            }
            catch (Exception e) when (SceneError(e)) { return SceneFailure(e.Message); }
        }
    }

    [McpServerTool(Name = "scene_pick", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("Read the exact visible object and depth at integer pixel x,y of the latest scene_render PNG (origin top-left). Requires its renderId; rendered image coordinates remain valid if chat resized the preview only after converting back to original width/height. With liveTerrain, checks the grid revision again and returns nearest live vertex candidates on the visible side. Returns brush/side/entity IDs, material, XYZ, outward triangle normal, camera-forward depth and eye distance. Background returns hit=null. Refuses old render IDs, changed saved files or a different selected map. No editor actions or raycast against a different state.")]
    public object Pick(string renderId, int x, int y)
    {
        lock (_sceneGate)
        {
            try
            {
                var last = _lastScene ?? throw new InvalidOperationException("Call scene_render first.");
                if (last.Id != renderId) throw new InvalidOperationException("This renderId is not the latest frame; render again.");
                var (path, binding) = SceneSource();
                if (binding != last.Binding || !string.Equals(path, last.Source.Path,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    throw new InvalidOperationException("The selected map changed after rendering.");
                _sceneCache.EnsureCurrent(last.Source);
                if (last.Live != null && ReadSurface(path).Revision != last.Live.Revision)
                    throw new InvalidOperationException("The live terrain changed. Render again before picking.");
                var hit = last.Frame.Pick(x, y);
                var vertices = hit is { Displacement: true } && last.Live?.Faces.TryGetValue(hit.SideId, out var face) == true
                    ? TerrainPicking.Nearest([face], hit.Position, float.MaxValue) : null;
                return new
                {
                    ok = true,
                    renderId,
                    x,
                    y,
                    width = last.Frame.Width,
                    height = last.Frame.Height,
                    hit = hit is null ? null : new
                    {
                        hit.SolidId,
                        hit.SideId,
                        hit.EntityId,
                        hit.Material,
                        hit.Displacement,
                        hit.Depth,
                        hit.Distance,
                        position = SceneCoordinates(hit.Position),
                        normal = SceneCoordinates(hit.Normal),
                        hit.TriangleIndex,
                        vertex = vertices?.Count == 1 ? vertices[0] : null,
                        vertexCandidates = vertices?.Take(8).ToArray(),
                    }
                };
            }
            catch (Exception e) when (SceneError(e)) { return new { ok = false, error = e.Message }; }
        }
    }

    private NativeTerrain ReadSurface(string path) => terrain?.LiveSurface(path) ??
        throw new InvalidOperationException("Live terrain requires an attached native Hammer++ adapter in Auto mode.");

    private (string Path, string Binding) SceneSource()
    {
        if (target.SavedVmf is { } file) return (Path.GetFullPath(file), "file:" + Path.GetFullPath(file));
        var editor = target.Current() ?? throw new InvalidOperationException("Select a saved VMF with --vmf, or attach an editor with a saved VMF open.");
        if (editor.OpenMapPath is not { } path || !Path.IsPathFullyQualified(path) || !path.EndsWith(".vmf", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Scene rendering requires a saved Source 1 VMF.");
        using var process = Process.GetProcessById(editor.ProcessId);
        return (Path.GetFullPath(path), FormattableString.Invariant($"{editor.ProcessId}:{process.StartTime.ToUniversalTime().Ticks}:{path}"));
    }
    private static Vector3 SceneVector(float[] point) => point is { Length: 3 } && point.All(float.IsFinite)
        ? new(point) : throw new ArgumentException("Coordinates must contain three finite numbers.");
    private static float[] SceneCoordinates(Vector3 value) => [value.X, value.Y, value.Z];
    private static bool SceneError(Exception e) => e is TimeoutException or JsonException or ArgumentException or IOException or InvalidDataException or InvalidOperationException or
        UnauthorizedAccessException or NotSupportedException or FormatException or OverflowException or System.ComponentModel.Win32Exception;
    private static CallToolResult SceneFailure(string message) => new() { IsError = true, Content = [new TextContentBlock { Text = message }] };
}
