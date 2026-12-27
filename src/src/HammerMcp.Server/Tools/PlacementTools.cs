using System.ComponentModel;
using System.Numerics;
using System.Runtime.Versioning;
using System.Text;
using HammerMcp.Core.Assets;
using HammerMcp.Core.Maps;
using ModelContextProtocol.Server;

namespace HammerMcp.Server.Tools;

/// <summary>Saved-map inspection and generation of separate, verified copies only. Never pastes into Hammer.</summary>
[McpServerToolType]
[SupportedOSPlatform("windows")]
public sealed class PlacementTools(HammerTarget target, GameData data)
{
    private static readonly object Gate = new();
    private sealed record Source(string Path, string Text, Encoding Encoding, long Size, long Written);

    [McpServerTool(Name = "terrain_detect_floating", ReadOnly = true, Destructive = false)]
    [Description("Inspect selected props for vertical support gaps over explicit saved brush/displacement/model surface IDs or triangle triples. Uses actual transformed LOD0 model meshes; fallbackBounds is an explicitly supplied world [min,max] box, never an inferred model box. Missing rays are unknown, not proof of floating. Samples only the lowest model vertices; this is a geometric support probe, not a physics simulation. Reads saved VMF only.")]
    public object DetectFloating(int[]? propIds = null, int[]? surfaceIds = null, float[][]? surfaceTriangles = null,
        float[][]? fallbackBounds = null, float depth = 256, float tolerance = 1,
        string? configName = null) => Run(() =>
    {
        var source = Bind(); var assets = Assets(configName);
        var surfaces = Surfaces(source, surfaceIds, surfaceTriangles, assets);
        var props = Props(source, propIds, assets, fallbackBounds);
        var result = PlacementGeometry.DetectFloating(surfaces, props, depth, tolerance);
        Check(source);
        return new
        {
            ok = true,
            source = "saved VMF",
            path = source.Path,
            rows = result,
            limitation = "Lowest-vertex samples only; unknown means insufficient verified support data."
        };
    });

    [McpServerTool(Name = "clip_generate", Destructive = false)]
    [Description("Propose conservative convex PLAYERCLIP prisms from each selected prop's transformed LOD0 mesh and/or explicit contourPoints [x,y,z]. XY convex hull is extruded over true Z bounds; concavities and gaps inside each hull are filled. Optional minZ/maxZ give an explicit contour height. Preview=true writes nothing. Preview=false writes a distinct validated VMF under generated/, retains every source object, and never opens or changes Hammer/the source map.")]
    public object GenerateClips(int[]? propIds = null, float[][]? contourPoints = null,
        float? minZ = null, float? maxZ = null, float padding = 0, bool preview = true,
        string? configName = null) => Run(() =>
    {
        var source = Bind(); var clouds = new List<Vector3[]>();
        if (propIds is { Length: > 0 }) clouds.AddRange(Props(source, propIds, Assets(configName), null).Select(p => p.Triangles));
        if (contourPoints is { Length: > 0 })
        {
            var points = Points(contourPoints);
            if (minZ is not null || maxZ is not null)
            {
                if (minZ is not { } low || maxZ is not { } high || !float.IsFinite(low) || !float.IsFinite(high) || low >= high)
                    throw new InvalidDataException("Provide both finite minZ<maxZ.");
                points = points.SelectMany(p => new[] { new Vector3(p.X, p.Y, low), new Vector3(p.X, p.Y, high) }).ToArray();
            }
            clouds.Add(points);
        }
        var result = PlacementGeometry.GenerateClips(source.Text, clouds, padding);
        var snapshot = VmfBrushSnapshot.Parse(new StringReader(result.Text));
        var proposed = snapshot.Brushes.Where(b => result.BrushIds.Contains(b.Id)).Select(b => new
        {
            id = b.Id,
            sides = b.Faces.Length,
            material = "TOOLS/TOOLSPLAYERCLIP",
            min = new[] { b.PlanePointMin.X, b.PlanePointMin.Y, b.PlanePointMin.Z },
            max = new[] { b.PlanePointMax.X, b.PlanePointMax.Y, b.PlanePointMax.Z },
        }).ToArray();
        string? copy = Finish(source, result.Text, "clips", preview);
        return new
        {
            ok = true,
            preview,
            source = "saved VMF",
            sourcePath = source.Path,
            copy,
            brushes = proposed,
            method = "convex XY hull extruded over Z; one conservative prism per prop/contour",
            validation = "unique IDs, complete VMF parse, closed convex generated solids; no compile or gameplay check"
        };
    });

    [McpServerTool(Name = "prop_scatter", Destructive = false)]
    [Description("Scatter explicit models/*.mdl on upward saved surface IDs or supplied triangle triples with deterministic seed, maximum slope and minimum 3D origin distance from new/existing props. Models stay vertical with random yaw. Actual model minimum Z anchors to the sampled surface when assets exist; modelOriginFallback=true explicitly permits origin anchoring without assets. Does not verify full footprints/prop collisions. Preview=true writes nothing; false creates a separate validated VMF, never changes the source or Hammer.")]
    public object Scatter(string[] models, int count, int seed, int[]? surfaceIds = null, float[][]? surfaceTriangles = null,
        float maxSlope = 45, float minDistance = 64, bool preview = true, bool modelOriginFallback = false,
        string? configName = null) => Run(() =>
    {
        var source = Bind(); var assets = Assets(configName);
        var surfaces = Surfaces(source, surfaceIds, surfaceTriangles, assets);
        var bottoms = new Dictionary<string, float>(StringComparer.Ordinal);
        if (assets is not null)
            foreach (string model in models.Distinct())
            {
                var fake = new VmfEntity(0, "prop_static", Vector3.Zero, null, false, false,
                    new Dictionary<string, string> { ["model"] = model });
                var mesh = PlacementGeometry.LoadProp(fake, assets);
                var mdl = assets.Read(model.Replace('\\', '/'))?.Data;
                if (mdl is null) throw new InvalidDataException("Static model data disappeared during resolution.");
                PlacementGeometry.RequireStaticModel(mdl);
                bottoms[model] = mesh.Triangles.Min(p => p.Z);
            }
        else if (!modelOriginFallback) throw new InvalidDataException("Resolve game assets or explicitly allow modelOriginFallback=true.");
        var result = PlacementGeometry.Scatter(source.Text, surfaces, models, count, seed, maxSlope, minDistance, bottoms);
        string? copy = Finish(source, result.Text, "scatter", preview);
        return new
        {
            ok = true,
            preview,
            source = "saved VMF",
            sourcePath = source.Path,
            copy,
            seed,
            anchor = assets is null ? "explicit model-origin fallback" : "LOD0 model minimum Z",
            placements = result.Placements.Select(p => new { p.Id, p.Model, origin = new[] { p.Origin.X, p.Origin.Y, p.Origin.Z }, p.Yaw }),
            validation = "unique IDs and complete VMF parse; footprints, collisions and compilation not checked"
        };
    });

    private Source Bind()
    {
        if (target.Control.Paused) throw new InvalidOperationException("The agent is paused.");
        string? path = target.SavedVmf ?? target.Current()?.OpenMapPath;
        if (path is null || !Path.IsPathFullyQualified(path) || !path.EndsWith(".vmf", StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
            throw new InvalidOperationException("Use a saved Source 1 VMF in Hammer or --vmf FILE.");
        var file = new FileInfo(path); var saved = TerrainTools.ReadSaved(path);
        return new(path, saved.Text, saved.Encoding, file.Length, file.LastWriteTimeUtc.Ticks);
    }
    private static void Check(Source source)
    {
        var file = new FileInfo(source.Path);
        if (!file.Exists || file.Length != source.Size || file.LastWriteTimeUtc.Ticks != source.Written)
            throw new InvalidOperationException("The saved source changed during generation; retry from the new revision.");
    }
    private string? Finish(Source source, string text, string label, bool preview)
    {
        PlacementGeometry.Validate(text); Check(source);
        if (preview) return null;
        if (target.Control.Paused) throw new InvalidOperationException("The agent is paused; no copy was written.");
        string? currentPath = target.SavedVmf ?? target.Current()?.OpenMapPath;
        if (currentPath is null || !StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(currentPath), Path.GetFullPath(source.Path)))
            throw new InvalidOperationException("The active source path changed; no copy was written.");
        if (target.Changes.AskUser)
            throw new InvalidOperationException("Approval mode is enabled. Copy generation is preview-only until write approval is resolved; no copy was written.");
        if (source.Encoding.GetString(source.Encoding.GetBytes(text)) != text)
            throw new InvalidDataException("Generated content cannot be represented in the source VMF encoding.");
        string copy = TerrainLive.WriteNew(source.Path, text, label, source.Encoding);
        var saved = TerrainTools.ReadSaved(copy);
        if (saved.Text != text) throw new IOException("Generated copy failed encoding roundtrip verification: " + copy);
        PlacementGeometry.Validate(saved.Text);
        return copy;
    }
    private AssetResolver? Assets(string? configName)
    {
        var selected = data.Select(configName);
        return selected.Active is { } config ? data.Assets(config) : null;
    }
    private static Vector3[] Surfaces(Source source, int[]? ids, float[][]? triangles, AssetResolver? assets)
    {
        if (ids is not { Length: > 0 } && triangles is not { Length: > 0 }) throw new InvalidDataException("Supply surfaceIds and/or explicit surfaceTriangles.");
        if (ids is { Length: > 128 }) throw new InvalidDataException("At most 128 surface IDs are supported per call.");
        return TerrainEdits.BuildTarget(source.Path, ids, assets, triangles is null ? null : Points(triangles));
    }
    private static PlacementMesh[] Props(Source source, int[]? ids, AssetResolver? assets, float[][]? fallback)
    {
        if (fallback is not null)
        {
            if (fallback.Length != 2 || ids is { Length: > 1 }) throw new InvalidDataException("Explicit fallbackBounds is one world [min,max] box for at most one prop ID.");
            var b = Points(fallback); return [new(ids?.FirstOrDefault() ?? 0, "explicit world-bounds fallback", PlacementGeometry.Box(b[0], b[1]))];
        }
        if (ids is not { Length: > 0 } || ids.Length > 64 || ids.Distinct().Count() != ids.Length || assets is null)
            throw new InvalidDataException("Supply 1..64 distinct propIds and resolved assets, or explicit fallbackBounds.");
        var entities = VmfEntities.Parse(new StringReader(source.Text));
        return ids.Select(id =>
        {
            var matches = entities.Where(e => e.Id == id && !e.Hidden).ToArray();
            return matches.Length == 1 ? PlacementGeometry.LoadProp(matches[0], assets) : throw new InvalidDataException("Prop ID missing, hidden or ambiguous: " + id);
        }).ToArray();
    }
    private static Vector3[] Points(float[][] points)
    {
        if (points.Length > 300000 || points.Any(p => p is not { Length: 3 } || p.Any(v => !float.IsFinite(v))))
            throw new ArgumentException("Supply at most 300000 finite [x,y,z] points.");
        return points.Select(p => new Vector3(p)).ToArray();
    }
    private static object Run(Func<object> action)
    {
        lock (Gate)
        {
            try { return action(); }
            catch (Exception e) when (e is InvalidDataException or IOException or InvalidOperationException or ArgumentException
                or NotSupportedException or FormatException or OverflowException or UnauthorizedAccessException)
            { return new { ok = false, error = e.Message }; }
        }
    }
}
