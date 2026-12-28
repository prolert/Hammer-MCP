using System.ComponentModel;
using System.Numerics;
using System.Runtime.Versioning;
using HammerMcp.Core.Assets;
using HammerMcp.Core.Maps;
using ModelContextProtocol.Server;

namespace HammerMcp.Server.Tools;

/// <summary>Reads physical/render geometry and proposes PLAYERCLIP only in separate VMF copies.</summary>
[McpServerToolType]
[SupportedOSPlatform("windows")]
public sealed class ModelCollisionTools(HammerTarget target, GameData data, TerrainTools? terrain)
{
    internal object GenerateLive(string revision, int[]? propIds = null, int[]? brushIds = null,
        string geometry = "physics", string fallback = "none", float sliceHeight = 32, float padding = 0,
        float precision = .01f, int maxBrushes = 256, bool preview = true, bool includeHidden = false,
        string? configName = null)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(revision) || revision.Length > 512 || revision.Any(char.IsControl))
                throw new ArgumentException("Supply a current scene_live revision.");
            if (maxBrushes is < 1 or > 256)
                throw new ArgumentException("Use maxBrushes 1..256 for one native workshop operation.");
            if (target.Control.Paused) throw new InvalidOperationException("The agent is paused.");
            var live = terrain ?? throw new InvalidOperationException("Native live scene reader is unavailable.");
            var frame = live.ReadWorld();
            if (frame.Revision != revision) throw new InvalidOperationException("Stale scene revision. Refresh scene_live before generating clips.");
            var bodies = Bodies("", frame, propIds, brushIds, geometry, fallback, includeHidden, configName);
            var result = ModelCollisionClips.Generate(PreviewBase(frame), bodies, sliceHeight, padding, precision, maxBrushes);
            var generated = result.BrushIds.ToHashSet();
            var solids = VmfBrushSnapshot.Parse(new StringReader(result.Text)).Brushes.Where(b => generated.Contains(b.Id)).ToArray();
            if (solids.Length != generated.Count || solids.Any(b => b.EntityId != null || b.Hidden ||
                b.Faces.Any(f => f.HasDisplacement || !f.Material.Equals("TOOLS/TOOLSPLAYERCLIP", StringComparison.OrdinalIgnoreCase))))
                throw new InvalidDataException("Native autoclip requires only generated ordinary world PLAYERCLIP solids.");
            var proposal = GenerationReport(result, bodies, frame);
            CheckFrame(frame);
            // ApplySolids owns the final revision/adapter check, change approval, one Undo group and native verification.
            // Do not re-check the old revision after a verified commit or retry an inspect result.
            var applied = live.ApplySolids(revision, solids, preview, "autoclip_live");
            return new
            {
                ok = applied.Ok,
                source = "native live scene",
                sourcePath = frame.Path,
                baseRevision = revision,
                revision = applied.Revision ?? revision,
                preview,
                mode = applied.Mode,
                message = applied.Message,
                error = applied.Ok ? null : applied.Message,
                createdBrushIds = applied.CreatedBrushIds,
                copy = (string?)null,
                workshop = applied,
                proposal
            };
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or
            InvalidDataException or ArgumentException or FormatException or OverflowException or NotSupportedException)
        { return new { ok = false, source = "native live scene", mode = "refused", error = ex.Message }; }
    }

    [McpServerTool(Name = "model_collision", ReadOnly = true, Destructive = false)]
    [Description("Inspect exact transformed Source 1 .phy convex parts or LOD0 render triangles for explicit propIds/brushIds. points are [x,y,z]; rays are [originX,originY,originZ,dirX,dirY,dirZ], normalized internally, in world Hammer units. Physics rays intersect the union of separate parts and preserve holes; exitDistance=null means no exit within maxDistance. geometry=mesh uses StudioPose's first sequence/frame, never the running animation. Open meshes return unknown containment. fallback=mesh must be explicit; missing physics is never silently replaced by model bounds. liveScene=true reads unsaved Hammer++ objects directly through the native scene adapter. No full VMF read, hash, export or write. The document check can read saved header metadata. Saved VMF is the default. No writes or Hammer commands.")]
    public object Inspect(int[]? propIds = null, int[]? brushIds = null, float[][]? points = null, float[][]? rays = null,
        string geometry = "physics", string fallback = "none", float tolerance = .01f, float maxDistance = 8192,
        bool liveScene = false, bool includeHidden = false, string? configName = null)
    {
        if (liveScene)
            return RunLive(frame => InspectionReport("", frame, propIds, brushIds, points, rays, geometry, fallback,
                tolerance, maxDistance, includeHidden, configName));
        return WorkshopFile.Run(target, true, null, text =>
            (text, InspectionReport(text, null, propIds, brushIds, points, rays, geometry, fallback,
                tolerance, maxDistance, includeHidden, configName)));
    }

    private object InspectionReport(string text, WorldRead? frame, int[]? propIds, int[]? brushIds,
        float[][]? points, float[][]? rays, string geometry, string fallback, float tolerance, float maxDistance,
        bool includeHidden, string? configName)
    {
        var bodies = Bodies(text, frame, propIds, brushIds, geometry, fallback, includeHidden, configName);
        var p = Points(points); var r = Rays(rays);
        if (!float.IsFinite(tolerance) || tolerance is < 0 or > 16 || !float.IsFinite(maxDistance) || maxDistance is <= 0 or > 262144)
            throw new InvalidDataException("Use tolerance 0..16 and maxDistance in (0,262144].");
        if (bodies.Sum(b => (long)b.TriangleCount) * (p.Length + r.Length) > 20_000_000)
            throw new InvalidDataException("Query triangle budget exceeded; use fewer points, rays or IDs.");
        var rows = bodies.Select(b => new
        {
            id = b.Id,
            b.Source,
            parts = b.Parts.Count,
            triangles = b.TriangleCount,
            convexParts = b.ConvexParts,
            closed = b.Closed,
            min = ModelCollisionGeometry.Xyz(b.Parts.SelectMany(x => x).Aggregate(new Vector3(float.PositiveInfinity), Vector3.Min)),
            max = ModelCollisionGeometry.Xyz(b.Parts.SelectMany(x => x).Aggregate(new Vector3(float.NegativeInfinity), Vector3.Max)),
            points = p.Select(point => ModelCollisionGeometry.Point(b, point, tolerance)).ToArray(),
            rays = r.Select(ray => ModelCollisionGeometry.Ray(b, ray.Origin, ray.Direction, maxDistance)).ToArray()
        }).ToArray();
        return new
        {
            source = frame == null ? "saved VMF" : "native live scene",
            revision = frame?.Revision,
            rows,
            pointCount = p.Length,
            rayCount = r.Length,
            limitations = "PHY supports one solid with convex parts, excludes solid=0 and nonzero body. Mesh pose is the first sequence/frame; external animation is not simulated. SurfaceDistance measures input triangles, including internal faces of overlapping physical parts. Brush displacements require terrain tools. No compile/gameplay check."
        };
    }

    [McpServerTool(Name = "autoclip_generate", Destructive = false)]
    [Description("Generate conservative TOOLS/TOOLSPLAYERCLIP contours for explicit Source 1 propIds/brushIds from real .phy convex parts, separated into horizontal bands of sliceHeight HU. Thin bands follow taper more closely; physical parts and disconnected mesh islands remain separate. geometry=mesh or fallback=mesh explicitly uses posed LOD0 triangles; each connected contour is convexified, filling its concavities. precision controls mesh component welding and geometric coverage tolerance, not vertex snapping. padding offsets each XY side plane and expands Z. maxBrushes/bounded triangle work fail atomically without partial output. Preview=true writes nothing; false writes only a new validated VMF copy through outputPath, never the source or Hammer. expectedHash protects only saved generation. liveScene=true is preview-only: no full VMF read, hash, export or write; the document check can read saved header metadata. A minimal in-memory base allocates provisional IDs above observed native IDs. These IDs must not be applied to the live map; save and generate from its saved revision to create a copy.")]
    public object Generate(int[]? propIds = null, int[]? brushIds = null, string geometry = "physics", string fallback = "none",
        float sliceHeight = 32, float padding = 0, float precision = .01f, int maxBrushes = 512,
        bool preview = true, string? outputPath = null, string? expectedHash = null, bool liveScene = false,
        bool includeHidden = false, string? configName = null)
    {
        if (liveScene)
        {
            if (!preview) return new
            {
                ok = false,
                source = "native live scene",
                error = "Live autoclip is preview-only. Save the document, then generate a copy from the saved revision."
            };
            if (expectedHash != null) return new
            {
                ok = false,
                source = "native live scene",
                error = "expectedHash protects saved generation. Omit it for native live preview, which checks the scene revision."
            };
            return RunLive(frame =>
            {
                var bodies = Bodies("", frame, propIds, brushIds, geometry, fallback, includeHidden, configName);
                var result = ModelCollisionClips.Generate(PreviewBase(frame), bodies, sliceHeight, padding, precision, maxBrushes);
                return GenerationReport(result, bodies, frame);
            });
        }
        return WorkshopFile.Run(target, preview, outputPath, text =>
        {
            var bodies = Bodies(text, null, propIds, brushIds, geometry, fallback, includeHidden, configName);
            var result = ModelCollisionClips.Generate(text, bodies, sliceHeight, padding, precision, maxBrushes);
            return (result.Text, GenerationReport(result, bodies, null));
        }, expectedHash);
    }

    private static object GenerationReport(ModelCollisionClipResult result, ModelCollisionBody[] bodies, WorldRead? frame) => new
    {
        geometrySource = frame == null ? "saved VMF" : "native live scene",
        revision = frame?.Revision,
        provisionalIds = frame != null,
        result.BrushIds,
        result.Prisms,
        result.InputParts,
        result.InputTriangles,
        result.TriangleVisits,
        result.SliceHeight,
        result.Padding,
        result.Precision,
        statistics = new
        {
            objects = bodies.Length,
            brushes = result.BrushIds.Count,
            meshFallbackObjects = bodies.Count(b => !b.ConvexParts),
            summedPrismVolume = result.Prisms.Sum(p => (double)p.Volume)
        },
        validation = frame == null
            ? "Complete VMF parse, fresh unique IDs, closed convex generated solids and clipped contour vertex coverage. Original text/objects retained; no map compile or gameplay check."
            : "Minimal in-memory VMF parse, closed convex generated solids and clipped contour vertex coverage. Provisional IDs reserve only observed native IDs, not saved groups or metadata. No full VMF read, hash, export or write. The document check can read saved header metadata. Save and regenerate to create a copy.",
        limitations = "Conservative horizontal prisms fill per-band slope space and contour concavities; overlaps/padding can close narrow gaps. Summed prism volume counts overlaps. Mesh surfaces are not game collision, and poses are first sequence/frame."
    };

    private object RunLive(Func<WorldRead, object> action)
    {
        try
        {
            if (target.Control.Paused) throw new InvalidOperationException("The agent is paused.");
            var frame = terrain?.ReadWorld() ?? throw new InvalidOperationException("Native live scene reader is unavailable; use liveScene=false.");
            var report = action(frame);
            CheckFrame(frame);
            return new
            {
                ok = true,
                source = "native live scene",
                sourcePath = frame.Path,
                revision = frame.Revision,
                savedMapVersion = frame.SavedVersion,
                savedOnly = false,
                preview = true,
                changed = false,
                path = (string?)null,
                copy = (string?)null,
                report
            };
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or
            InvalidDataException or ArgumentException or FormatException or OverflowException or NotSupportedException)
        { return new { ok = false, source = "native live scene", error = ex.Message }; }
    }

    private static string PreviewBase(WorldRead frame)
    {
        int reserved = frame.Scene.Brushes.Values.SelectMany(b => b.Faces.Select(f => f.Id).Append(b.Id))
            .Concat(frame.Scene.Entities.Keys).DefaultIfEmpty(1).Max();
        return "versioninfo\n{\n\"mapversion\" \"0\"\n}\nworld\n{\n\"id\" \"" +
            reserved.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\"\n\"classname\" \"worldspawn\"\n}\n";
    }

    private void CheckFrame(WorldRead? frame)
    {
        if (target.Control.Paused) throw new InvalidOperationException("The agent is paused.");
        if (frame != null && terrain!.ReadWorld(frame.Path).Revision != frame.Revision)
            throw new InvalidOperationException("The live scene changed during the operation; retry from its new revision.");
    }
    private ModelCollisionBody[] Bodies(string text, WorldRead? frame, int[]? propIds, int[]? brushIds,
        string geometry, string fallback, bool hidden, string? config)
    {
        int[] props = propIds ?? [], brushes = brushIds ?? [];
        if (props.Length + brushes.Length is < 1 or > 128 || props.Concat(brushes).Any(id => id <= 0) ||
            props.Distinct().Count() != props.Length || brushes.Distinct().Count() != brushes.Length || props.Intersect(brushes).Any())
            throw new InvalidDataException("Supply 1..128 distinct positive propIds/brushIds, with no overlapping IDs.");
        if (geometry is not ("physics" or "mesh") || fallback is not ("none" or "mesh"))
            throw new InvalidDataException("geometry must be physics or mesh; fallback must be none or mesh.");
        IReadOnlyList<VmfEntity> entities = frame == null ? VmfEntities.Parse(new StringReader(text)) : frame.Scene.Entities.Values.ToArray();
        IReadOnlyList<VmfBrush> solids = frame == null ? VmfBrushSnapshot.Parse(new StringReader(text)).Brushes : frame.Scene.Brushes.Values.ToArray();
        AssetResolver? assets = null;
        if (props.Length > 0)
        {
            var selected = data.Select(config);
            assets = selected.Active is { } active ? data.Assets(active) : null;
            if (assets == null) throw new InvalidOperationException("Resolve a Source 1 game configuration/assets before querying props.");
        }
        var result = new List<ModelCollisionBody>();
        foreach (int id in props)
        {
            var matches = entities.Where(e => e.Id == id && (hidden || !e.Hidden)).ToArray();
            if (matches.Length != 1) throw new InvalidDataException("Prop ID missing, hidden or ambiguous: " + id);
            result.Add(ModelCollisionGeometry.LoadProp(matches[0], assets!, geometry, fallback));
        }
        foreach (int id in brushes)
        {
            var matches = solids.Where(b => b.Id == id && (hidden || !b.Hidden)).ToArray();
            if (matches.Length != 1) throw new InvalidDataException("Brush ID missing, hidden or ambiguous: " + id);
            result.Add(ModelCollisionGeometry.FromBrush(matches[0]));
        }
        if (result.Sum(b => (long)b.TriangleCount) > 1_000_000) throw new InvalidDataException("Selected geometry exceeds 1000000 triangles.");
        return result.ToArray();
    }
    private static Vector3[] Points(float[][]? values)
    {
        if (values == null) return [];
        if (values.Length > 128 || values.Any(p => p is not { Length: 3 } || p.Any(v => !float.IsFinite(v))))
            throw new InvalidDataException("Supply at most 128 finite [x,y,z] points.");
        return values.Select(p => new Vector3(p)).ToArray();
    }
    private static (Vector3 Origin, Vector3 Direction)[] Rays(float[][]? values)
    {
        if (values == null) return [];
        if (values.Length > 128 || values.Any(p => p is not { Length: 6 } || p.Any(v => !float.IsFinite(v))))
            throw new InvalidDataException("Supply at most 128 finite rays [originX,originY,originZ,dirX,dirY,dirZ].");
        return values.Select(p => (new Vector3(p[0], p[1], p[2]), new Vector3(p[3], p[4], p[5]))).ToArray();
    }
}
