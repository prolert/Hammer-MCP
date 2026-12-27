using System.ComponentModel;
using System.Numerics;
using System.Runtime.Versioning;
using System.Text.Json;
using HammerMcp.Core.Maps;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace HammerMcp.Server.Tools;

[McpServerToolType]
[SupportedOSPlatform("windows")]
public sealed class PlayerRouteTools(HammerTarget target)
{
    private readonly SavedMapPickingCache _cache = new();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { IncludeFields = true };

    [McpServerTool(Name = "player_route", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Check a Source 1 saved-VMF player route without moving the editor. waypoints are 2-256 [x,y,z] feet positions (XY hull center, bottom Z). Sweeps an axis-aligned player hull against actual static convex brush / PLAYERCLIP / displacement triangles, checks support, steps, slope, ceiling and snags. jumpSegments lists zero-based segments that use a ballistic jump with bounded horizontal speed and no air steering. Optional visibilityTargets are geometric eye-position line-of-sight queries, not rendered visibility. Returns samples, blockers and explicit limitations. Excludes props, moving entities and engine movement rules; saved geometry only. Works in --vmf and attached Basic/Shell modes.")]
    public CallToolResult Route(float[][] waypoints, float width = 32, float depth = 32, float height = 72, float eyeHeight = 64,
        float stepHeight = 18, float maxSlopeDegrees = 45, float moveSpeed = 250, float jumpSpeed = 268.32816f, float gravity = 800,
        float sampleSpacing = 8, float supportDepth = 64, int maxSamples = 4096, int[]? jumpSegments = null,
        float[][]? visibilityTargets = null, bool includePlayerClip = true, bool includeHidden = false, CancellationToken cancellationToken = default) =>
        Run(waypoints, new(width, depth, height, eyeHeight, stepHeight, maxSlopeDegrees, moveSpeed, jumpSpeed, gravity, sampleSpacing, supportDepth, maxSamples, includePlayerClip),
            jumpSegments, visibilityTargets, includeHidden, clipOnly: false, cancellationToken);

    [McpServerTool(Name = "clip_validate", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Validate PLAYERCLIP against an explicit saved-map player route. Same feet-position/hull/step/jump semantics as player_route. Always includes PLAYERCLIP, reports total clip brush count, clip-specific obstructions and full route support/collision findings. Uses real convex brush and displacement geometry, never just clip AABBs. Read-only; does not create or change clips. Does not certify compile-time collision flags, props, dynamic entities or full engine movement. Works in --vmf and attached Basic/Shell modes.")]
    public CallToolResult Validate(float[][] waypoints, float width = 32, float depth = 32, float height = 72, float eyeHeight = 64,
        float stepHeight = 18, float maxSlopeDegrees = 45, float moveSpeed = 250, float jumpSpeed = 268.32816f, float gravity = 800,
        float sampleSpacing = 8, float supportDepth = 64, int maxSamples = 4096, int[]? jumpSegments = null, bool includeHidden = false,
        CancellationToken cancellationToken = default) =>
        Run(waypoints, new(width, depth, height, eyeHeight, stepHeight, maxSlopeDegrees, moveSpeed, jumpSpeed, gravity, sampleSpacing, supportDepth, maxSamples, true),
            jumpSegments, null, includeHidden, clipOnly: true, cancellationToken);

    private CallToolResult Run(float[][] waypoints, PlayerRouteOptions options, int[]? jumps, float[][]? targets, bool hidden, bool clipOnly, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            var (path, source) = target.MapSource(fromAutosave: false);
            if (path is null) throw new InvalidOperationException("Open a saved Source 1 VMF or start with --vmf.");
            if (!Path.GetExtension(path).Equals(".vmf", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("Player route tools support Source 1 .vmf files only.");
            var editor = target.Current();
            var binding = editor is null ? "file:" + Path.GetFullPath(path) : $"{editor.ProcessId}:{editor.MainWindow}:{Path.GetFullPath(path)}";
            var saved = _cache.Get(path, binding, hidden);
            var points = Vectors(waypoints, nameof(waypoints));
            object result = clipOnly ? PlayerRoute.ValidateClip(saved.Picker, points, options, jumps, ct) :
                PlayerRoute.Analyze(saved.Picker, points, options, jumps, targets is null ? null : Vectors(targets, "visibilityTargets"), ct);
            _cache.EnsureCurrent(saved);
            var after = target.MapSource(fromAutosave: false);
            if (!StringComparer.OrdinalIgnoreCase.Equals(after.Path, path) || target.Current()?.ProcessId != editor?.ProcessId)
                throw new IOException("The active map/editor changed during route analysis; result discarded.");
            return new() { Content = [new TextContentBlock { Text = JsonSerializer.Serialize(new { source, mapVersion = saved.MapVersion, includeHidden = hidden, result }, Json) }] };
        }
        catch (Exception e) when (e is ArgumentException or IOException or InvalidDataException or InvalidOperationException
            or FormatException or OverflowException or UnauthorizedAccessException)
        { return new() { IsError = true, Content = [new TextContentBlock { Text = e.Message }] }; }
    }

    private static Vector3[] Vectors(float[][] values, string name)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (values.Any(v => v is null || v.Length != 3)) throw new ArgumentException("Every coordinate must be [x,y,z].", name);
        return values.Select(v => new Vector3(v[0], v[1], v[2])).ToArray();
    }
}
