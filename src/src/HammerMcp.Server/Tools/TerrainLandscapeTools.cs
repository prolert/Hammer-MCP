using System.ComponentModel;
using HammerMcp.Core.Maps;
using ModelContextProtocol.Server;

namespace HammerMcp.Server.Tools;

public sealed partial class TerrainTools
{
    [McpServerTool(Name = "terrain_fit_road", Destructive = false)]
    [Description("Stage terrain heights along a finite XYZ road centerline (2..4096 points). width is the full flat/banked width in HU; transition is the smooth shoulder width on each side. Nearest XY segment interpolates Z, with optional bank degrees (-80,80). Circular center/radius limits the operation. Borders protected by default. Rejects total maxMove, new invalid triangles or regressing seams; draft only.")]
    public object FitRoad(string token, int[] sideIds, float[][] centerline, float width, float transition,
        float[] center, float radius, float bankDegrees = 0, float strength = 1, string falloff = "smooth",
        bool preserveBorders = true, float maxMove = 256) => Run(() =>
    {
        var s = Get(token);
        if (centerline is not { Length: >= 2 and <= 4096 }) throw new ArgumentException("Supply 2..4096 XYZ road points.");
        return LandscapeStroke(s, TerrainLandscape.FitRoad(Select(s, sideIds), centerline.Select(V).ToArray(), width, transition,
            new(V(center), radius, strength, falloff, preserveBorders, maxMove), bankDegrees));
    });

    [McpServerTool(Name = "terrain_fit_prop", Destructive = false)]
    [Description("Stage terrain against actual Source model LOD-0 triangles, saved brush/face/prop targetIds, or explicit world triangles (three XYZ arrays per triangle). model is models/*.mdl with optional origin/angles/scale/body; assets use configName. Vertical ray nearest/up/down, depth HU, offset is world Z. Circular brush controls transition. Reports misses; requireAll rejects misses. Draft only, bounded by maxMove and global seam/triangle validation.")]
    public object FitProp(string token, int[] sideIds, float[] center, float radius, string? model = null,
        float[]? origin = null, float[]? angles = null, float scale = 1, int body = 0,
        int[]? targetIds = null, float[][]? triangles = null, string? configName = null,
        string ray = "nearest", float depth = 256, float offset = 0, float strength = 1,
        string falloff = "smooth", bool preserveBorders = true, float maxMove = 256, bool requireAll = false) => Run(() =>
    {
        var s = Get(token);
        var selected = Select(s, sideIds);
        var mesh = new List<System.Numerics.Vector3>();
        var config = model is not null || targetIds is { Length: > 0 } ? data.Select(configName).Active : null;
        var assets = config is null ? null : data.Assets(config);
        if (model is not null)
            mesh.AddRange(TerrainLandscape.PropTriangles(assets ?? throw new InvalidOperationException("Select a game configuration for model assets."),
                model, origin is null ? default : V(origin), angles is null ? default : V(angles), scale, body));
        if (triangles is { Length: > 0 } || targetIds is { Length: > 0 })
            mesh.AddRange(TerrainEdits.BuildTarget(s.Bound.Path, targetIds, assets, triangles?.Select(V).ToArray()));
        return LandscapeStroke(s, TerrainLandscape.FitProp(selected, mesh.ToArray(),
            new(V(center), radius, strength, falloff, preserveBorders, maxMove), depth, offset, ray, requireAll));
    });

    [McpServerTool(Name = "terrain_erosion", Destructive = false)]
    [Description("Stage deterministic thermal erosion by transferring height to lower grid neighbors beyond talusDegrees. iterations 1..128, rate 0..0.5. Conserves discrete unique-vertex height, not hydraulic flow or physical volume on mixed grids. Circular falloff, protected borders and total maxMove bound the batch. Rejects new triangles/seam defects; no map writes.")]
    public object Erosion(string token, int[] sideIds, float[] center, float radius, int iterations = 16,
        float talusDegrees = 30, float rate = .25f, float strength = 1, string falloff = "smooth",
        bool preserveBorders = true, float maxMove = 64) => Run(() =>
    {
        var s = Get(token);
        return LandscapeStroke(s, TerrainLandscape.Erode(Select(s, sideIds),
            new(V(center), radius, strength, falloff, preserveBorders, maxMove), iterations, talusDegrees, rate));
    });

    [McpServerTool(Name = "terrain_auto_blend", Destructive = false)]
    [Description("Stage VMF alpha 0..255 from weighted increasing slope degrees, world-Z height and proximity to explicit environmentPoints XYZ. slopeMin/Max and heightMin/Max define smooth memberships. Nonnegative slopeWeight/heightWeight/environmentWeight are normalized; environmentWeight requires points and positive radius. Changes alpha only, with circular falloff and protected borders. Materials/shaders remain unchanged. Global alpha seam regressions are rejected.")]
    public object AutoBlend(string token, int[] sideIds, float[] center, float radius,
        float slopeMin = 15, float slopeMax = 60, float heightMin = 0, float heightMax = 512,
        float slopeWeight = 1, float heightWeight = 0, float[][]? environmentPoints = null,
        float environmentRadius = 128, float environmentWeight = 0, float strength = 1,
        string falloff = "smooth", bool preserveBorders = true) => Run(() =>
    {
        var s = Get(token);
        if (environmentPoints is { Length: > 10000 }) throw new ArgumentException("Use at most 10000 environment points.");
        return LandscapeStroke(s, TerrainLandscape.AutoBlend(Select(s, sideIds),
            new(V(center), radius, strength, falloff, preserveBorders), slopeMin, slopeMax, heightMin, heightMax,
            slopeWeight, heightWeight, environmentPoints?.Select(V).ToArray(), environmentRadius, environmentWeight));
    });

    [McpServerTool(Name = "terrain_continuous_smooth", Destructive = false)]
    [Description("Stage 1..32 synchronous height-smoothing passes with shared neighborhoods across already sewn selected terrain. Reconciles mixed-power edge knots every pass, including partial edges. amount 0..1. preserveBorders protects exposed selection boundaries while internal seams can smooth. Requires selected edge gaps <=0.01 HU; sew first if needed. Total maxMove and global seam/triangle validation apply; draft only.")]
    public object ContinuousSmooth(string token, int[] sideIds, float[] center, float radius,
        int iterations = 4, float amount = .5f, float strength = 1, string falloff = "smooth",
        bool preserveBorders = true, float maxMove = 64) => Run(() =>
    {
        var s = Get(token);
        return LandscapeStroke(s, TerrainLandscape.ContinuousSmooth(Select(s, sideIds),
            new(V(center), radius, strength, falloff, preserveBorders, maxMove), iterations, amount));
    });

    private static object LandscapeStroke(Workspace state, TerrainEditResult result)
    {
        var changes = result.Faces.ToDictionary(f => f.SideId);
        var merged = state.Draft.Current.Select(f => changes.GetValueOrDefault(f.SideId) ?? f).ToArray();
        var validation = TerrainSeams.Validate(merged, state.Draft.Current);
        if (!validation.IsValid)
            throw new InvalidOperationException("Landscape edit would damage neighboring terrain: " +
                string.Join(" ", validation.Issues.Take(4).Select(i => i.Message)));
        return Stroke(state, result);
    }
}
