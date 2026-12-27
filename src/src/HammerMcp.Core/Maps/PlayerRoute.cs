using System.Numerics;

namespace HammerMcp.Core.Maps;

public sealed record PlayerRouteOptions(float Width = 32, float Depth = 32, float Height = 72, float EyeHeight = 64,
    float StepHeight = 18, float MaxSlopeDegrees = 45, float MoveSpeed = 250, float JumpSpeed = 268.32816f,
    float Gravity = 800, float SampleSpacing = 8, float SupportDepth = 64, int MaxSamples = 4096, bool IncludePlayerClip = true);
public sealed record PlayerRouteIssue(string Code, int Segment, int Sample, Vector3 Position, int? SolidId = null,
    int? SideId = null, bool PlayerClip = false, string? Detail = null);
public sealed record PlayerRouteSample(int Segment, float Fraction, float Time, Vector3 Feet, bool Supported, float? SlopeDegrees, bool Jump);
public sealed record PlayerRouteVisibility(int Sample, int Target, bool Visible, int? BlockingSolidId);
public sealed record PlayerRouteResult(bool IsValid, IReadOnlyList<PlayerRouteSample> Samples, IReadOnlyList<PlayerRouteIssue> Issues,
    IReadOnlyList<PlayerRouteVisibility> Visibility, int SkippedSolids, IReadOnlyList<string> Limitations);
public sealed record PlayerRouteClipResult(bool IsValid, int ClipSolids, PlayerRouteResult Route, IReadOnlyList<PlayerRouteIssue> ClipIssues);

/// <summary>Read-only geometric route checks. Feet are XY hull center / bottom Z; this is not an engine movement emulator.</summary>
public static class PlayerRoute
{
    private sealed record Axis(Vector3 Direction, float Min, float Max);
    private sealed record Collider(int SolidId, int? SideId, bool Clip, Vector3 Min, Vector3 Max, Axis[] Axes);
    private sealed record Contact(Collider Collider, float Fraction, Vector3 Normal);
    private static readonly Vector3[] WorldAxes = [Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ];
    private static readonly string[] Limits = [
        "Saved VMF static geometry only; unsaved edits, props, models, moving/conditional brush entities and game-specific collision rules are excluded.",
        "Axis-aligned rectangular player hull; no crouch transitions, air steering, acceleration, friction, surf, ladders, water, triggers, portals or engine prediction.",
        "Walking follows sampled support with step clearance; unsupported walking is reported rather than integrating a fall. Jump segments use a ballistic arc with bounded horizontal speed and no air steering.",
        "Visibility is geometric line of sight from sampled eye positions, excluding PLAYERCLIP; it does not model FOV, materials/transparency, PVS, lighting, props or runtime occluders.",
        "Displacements use saved tessellated triangles; compile-time collision flags and subdivision are not interpreted. Touching ground is allowed within 0.02 Hammer units."
    ];

    public static PlayerRouteResult Analyze(MapPicking map, IReadOnlyList<Vector3> waypoints, PlayerRouteOptions? options = null,
        IReadOnlyCollection<int>? jumpSegments = null, IReadOnlyList<Vector3>? visibilityTargets = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(map); ArgumentNullException.ThrowIfNull(waypoints);
        var o = options ?? new(); Validate(o, waypoints, visibilityTargets);
        var jumps = jumpSegments?.ToHashSet() ?? [];
        if (jumps.Any(i => i < 0 || i >= waypoints.Count - 1)) throw new ArgumentOutOfRangeException(nameof(jumpSegments));
        var region = waypoints.Concat(visibilityTargets ?? []).ToArray();
        var margin = new Vector3(Math.Max(o.Width, o.Depth), Math.Max(o.Width, o.Depth), o.Height + o.SupportDepth + o.StepHeight + o.JumpSpeed * o.JumpSpeed / (2 * o.Gravity));
        var min = region.Aggregate(Vector3.Min) - margin; var max = region.Aggregate(Vector3.Max) + margin;
        var colliders = Build(map, min, max, cancellationToken);
        var samples = new List<PlayerRouteSample>(); var issues = new List<PlayerRouteIssue>(); var visibility = new List<PlayerRouteVisibility>();
        var half = new Vector3(o.Width / 2, o.Depth / 2, o.Height / 2); var clock = 0f;
        var slopeLimit = MathF.Cos(o.MaxSlopeDegrees * MathF.PI / 180);
        Vector3? previous = null;
        for (var segment = 0; segment < waypoints.Count - 1; segment++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var from = waypoints[segment]; var to = waypoints[segment + 1]; var jump = jumps.Contains(segment);
            var horizontal = new Vector2(to.X - from.X, to.Y - from.Y).Length();
            var duration = Vector3.Distance(from, to) / o.MoveSpeed;
            if (jump)
            {
                var takeoff = Support(from, o, half, colliders);
                var takeoffZ = takeoff is null ? (float?)null : from.Z + o.StepHeight - (o.StepHeight + o.SupportDepth) * takeoff.Fraction;
                if (takeoff is null || Math.Abs(takeoffZ!.Value - from.Z) > .5f || takeoff.Normal.Z < slopeLimit)
                    issues.Add(new("jump_takeoff_unsupported", segment, samples.Count, from, Detail: "Ballistic jumps require walkable support at takeoff."));
                var discriminant = o.JumpSpeed * o.JumpSpeed - 2 * o.Gravity * (to.Z - from.Z);
                duration = discriminant < 0 ? 0 : (o.JumpSpeed + MathF.Sqrt(discriminant)) / o.Gravity;
                if (duration <= 0 || horizontal > o.MoveSpeed * duration + .01f)
                { issues.Add(new("jump_unreachable", segment, samples.Count, from, Detail: "Landing requires more horizontal speed or jump height than configured.")); continue; }
            }
            var count = Math.Max(1, (int)MathF.Ceiling(Math.Max(Vector3.Distance(from, to), jump ? duration * (o.MoveSpeed + o.JumpSpeed) : 0) / o.SampleSpacing));
            if (count > o.MaxSamples || samples.Count + count + 1 > o.MaxSamples) throw new ArgumentException("Route exceeds maxSamples; shorten it or increase sampleSpacing.");
            if (visibilityTargets is { Count: > 0 } && (long)(samples.Count + count + 1) * visibilityTargets.Count > 32768)
                throw new ArgumentException("Route visibility exceeds 32768 sample/target pairs; shorten the route or reduce targets.");
            for (var step = segment == 0 ? 0 : 1; step <= count; step++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var fraction = (float)step / count; var feet = Vector3.Lerp(from, to, fraction);
                if (jump) feet.Z = from.Z + o.JumpSpeed * duration * fraction - .5f * o.Gravity * duration * duration * fraction * fraction;
                var support = Support(feet, o, half, colliders);
                var supportZ = support is null ? (float?)null : feet.Z + o.StepHeight - (o.StepHeight + o.SupportDepth) * support.Fraction;
                var supported = support is not null && (!jump || Math.Abs(supportZ!.Value - feet.Z) <= .5f);
                float? slope = support is null ? null : MathF.Acos(Math.Clamp(support.Normal.Z, -1, 1)) * 180 / MathF.PI;
                if (!jump)
                {
                    if (support is null) issues.Add(new("unsupported", segment, samples.Count, feet, Detail: "No support within the configured step/support search."));
                    else
                    {
                        feet.Z = feet.Z + o.StepHeight - (o.StepHeight + o.SupportDepth) * support.Fraction;
                        if (support.Normal.Z < slopeLimit) issues.Add(new("steep_slope", segment, samples.Count, feet, support.Collider.SolidId, support.Collider.SideId, support.Collider.Clip, $"Slope {slope:F2} degrees exceeds {o.MaxSlopeDegrees}."));
                    }
                }
                else if (step == count)
                {
                    if (support is null || Math.Abs((feet.Z + o.StepHeight - (o.StepHeight + o.SupportDepth) * support.Fraction) - to.Z) > .5f)
                        issues.Add(new("landing_unsupported", segment, samples.Count, feet));
                    else if (support.Normal.Z < slopeLimit) issues.Add(new("steep_landing", segment, samples.Count, feet, support.Collider.SolidId));
                }
                var start = previous ?? feet;
                var collision = Sweep(start + new Vector3(0, 0, o.Height / 2), feet - start, half, colliders, o.IncludePlayerClip, .02f);
                if (collision is not null && !jump && previous is not null && feet.Z > start.Z + .02f && feet.Z - start.Z <= o.StepHeight + .02f)
                {
                    var raised = new Vector3(start.X, start.Y, feet.Z);
                    if (Sweep(start + new Vector3(0, 0, o.Height / 2), raised - start, half, colliders, o.IncludePlayerClip, .02f) is null &&
                       Sweep(raised + new Vector3(0, 0, o.Height / 2), feet - raised, half, colliders, o.IncludePlayerClip, .02f) is null) collision = null;
                }
                if (collision is not null)
                    issues.Add(new("collision", segment, samples.Count, Vector3.Lerp(start, feet, collision.Fraction), collision.Collider.SolidId, collision.Collider.SideId, collision.Collider.Clip, "Swept player hull intersects saved geometry; possible obstruction or snag."));
                samples.Add(new(segment, fraction, clock + duration * fraction, feet, supported, slope, jump));
                if (visibilityTargets is not null)
                    for (var target = 0; target < visibilityTargets.Count; target++)
                    {
                        var eye = feet + new Vector3(0, 0, o.EyeHeight); var ray = visibilityTargets[target] - eye;
                        var hit = Sweep(eye, ray, Vector3.Zero, colliders, includeClip: false, skin: 0);
                        visibility.Add(new(samples.Count - 1, target, hit is null || hit.Fraction >= .9999f, hit?.Collider.SolidId));
                    }
                previous = feet;
            }
            clock += duration;
        }
        return new(issues.Count == 0 && map.SkippedSolids == 0, samples, issues, visibility, map.SkippedSolids, Limits);
    }

    public static PlayerRouteClipResult ValidateClip(MapPicking map, IReadOnlyList<Vector3> waypoints, PlayerRouteOptions? options = null,
        IReadOnlyCollection<int>? jumpSegments = null, CancellationToken cancellationToken = default)
    {
        var route = Analyze(map, waypoints, (options ?? new()) with { IncludePlayerClip = true }, jumpSegments, cancellationToken: cancellationToken);
        return new(route.IsValid, map.Solids.Count(s => s.Brush.Faces.Any(f => IsClip(f.Material))), route, route.Issues.Where(i => i.PlayerClip).ToArray());
    }

    private static Contact? Support(Vector3 feet, PlayerRouteOptions o, Vector3 half, List<Collider> colliders) =>
        Sweep(feet + new Vector3(0, 0, o.StepHeight), new(0, 0, -o.StepHeight - o.SupportDepth), new(half.X, half.Y, 0), colliders, o.IncludePlayerClip, 0);

    // Continuous separating-axis interval intersection. For a convex solid, face normals,
    // box axes and edge cross box axes cover the exact Minkowski hull, rather than a bounds approximation.
    private static Contact? Sweep(Vector3 center, Vector3 delta, Vector3 half, List<Collider> colliders, bool includeClip, float skin)
    {
        Contact? best = null; var end = center + delta;
        var min = Vector3.Min(center, end) - half; var max = Vector3.Max(center, end) + half;
        foreach (var c in colliders)
        {
            if (c.Clip && !includeClip || !Overlap(min, max, c.Min, c.Max)) continue;
            var enter = float.NegativeInfinity; var exit = float.PositiveInfinity; var normal = Vector3.UnitZ; var separated = false;
            foreach (var axis in c.Axes)
            {
                var radius = Vector3.Dot(Vector3.Abs(axis.Direction), half);
                var lo = axis.Min - radius + skin; var hi = axis.Max + radius - skin;
                if (lo > hi) { separated = true; break; }
                var p = Vector3.Dot(center, axis.Direction); var v = Vector3.Dot(delta, axis.Direction);
                if (MathF.Abs(v) < 1e-8f) { if (p < lo || p > hi) { separated = true; break; } continue; }
                var a = (lo - p) / v; var b = (hi - p) / v; var n = v > 0 ? -axis.Direction : axis.Direction;
                if (a > b) (a, b) = (b, a);
                if (a > enter) { enter = a; normal = n; }
                exit = Math.Min(exit, b);
                if (enter > exit) { separated = true; break; }
            }
            if (!separated && exit >= 0 && enter <= 1 && (best is null || Math.Max(0, enter) < best.Fraction))
                best = new(c, Math.Max(0, enter), normal);
        }
        return best;
    }

    private static List<Collider> Build(MapPicking map, Vector3 min, Vector3 max, CancellationToken ct)
    {
        var result = new List<Collider>();
        foreach (var solid in map.Solids)
        {
            ct.ThrowIfCancellationRequested();
            var brush = solid.Brush;
            if (!Overlap(min, max, solid.Min, solid.Max) || brush.EntityId is not null && brush.ClassName is not ("func_detail" or "func_wall")) continue;
            if (solid.Faces.Any(f => f.Displacement))
            {
                foreach (var face in solid.Faces.Where(f => f.Displacement))
                    for (var i = 0; i + 2 < face.Vertices.Length; i += 3)
                    {
                        Vector3[] vertices = [face.Vertices[i], face.Vertices[i + 1], face.Vertices[i + 2]];
                        var lo = vertices.Aggregate(Vector3.Min); var hi = vertices.Aggregate(Vector3.Max);
                        if (!Overlap(min, max, lo, hi)) continue;
                        var axes = new List<Vector3>(WorldAxes); AddAxis(axes, Vector3.Cross(vertices[1] - vertices[0], vertices[2] - vertices[0]));
                        for (var edge = 0; edge < 3; edge++) foreach (var axis in WorldAxes) AddAxis(axes, Vector3.Cross(vertices[(edge + 1) % 3] - vertices[edge], axis));
                        result.Add(Create(brush.Id, face.SideId, IsClip(face.Material), vertices, lo, hi, axes));
                    }
            }
            else if (ConvexSolid.FromBrush(brush) is { } body)
            {
                var vertices = body.Faces.SelectMany(f => f).Distinct().ToArray(); var axes = new List<Vector3>(WorldAxes);
                foreach (var side in body.Sides) AddAxis(axes, side.Normal);
                foreach (var polygon in body.Faces) for (var edge = 0; edge < polygon.Length; edge++) foreach (var axis in WorldAxes)
                    AddAxis(axes, Vector3.Cross(polygon[(edge + 1) % polygon.Length] - polygon[edge], axis));
                result.Add(Create(brush.Id, null, brush.Faces.Any(f => IsClip(f.Material)), vertices, body.Min, body.Max, axes));
            }
            if (result.Count > 200_000) throw new ArgumentException("Route region exceeds 200000 collision primitives; shorten the route / visibility range.");
        }
        return result;
    }

    private static Collider Create(int id, int? side, bool clip, Vector3[] points, Vector3 min, Vector3 max, List<Vector3> axes) =>
        new(id, side, clip, min, max, axes.Select(a => new Axis(a, points.Min(p => Vector3.Dot(a, p)), points.Max(p => Vector3.Dot(a, p)))).ToArray());
    private static void AddAxis(List<Vector3> axes, Vector3 axis)
    {
        if (axis.LengthSquared() < 1e-10f) return; axis = Vector3.Normalize(axis);
        if (!axes.Any(a => Vector3.Cross(a, axis).LengthSquared() < 1e-12f)) axes.Add(axis);
    }
    private static bool IsClip(string material) => material.Replace('\\', '/').Equals("tools/toolsplayerclip", StringComparison.OrdinalIgnoreCase) || material.Equals("tools/toolsclip", StringComparison.OrdinalIgnoreCase);
    private static bool Overlap(Vector3 a, Vector3 b, Vector3 c, Vector3 d) => a.X <= d.X && b.X >= c.X && a.Y <= d.Y && b.Y >= c.Y && a.Z <= d.Z && b.Z >= c.Z;
    private static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z) && MathF.Abs(v.X) <= 262144 && MathF.Abs(v.Y) <= 262144 && MathF.Abs(v.Z) <= 262144;
    private static void Validate(PlayerRouteOptions o, IReadOnlyList<Vector3> points, IReadOnlyList<Vector3>? targets)
    {
        if (points.Count is < 2 or > 256 || points.Any(p => !Finite(p))) throw new ArgumentException("Supply 2-256 finite feet-position waypoints.", nameof(points));
        if (targets is not null && (targets.Count > 32 || targets.Any(p => !Finite(p)))) throw new ArgumentException("Supply at most 32 finite visibility targets.", nameof(targets));
        float[] numbers = [o.Width, o.Depth, o.Height, o.EyeHeight, o.StepHeight, o.MaxSlopeDegrees, o.MoveSpeed, o.JumpSpeed, o.Gravity, o.SampleSpacing, o.SupportDepth];
        if (numbers.Any(n => !float.IsFinite(n)) || o.Width is <= 0 or > 256 || o.Depth is <= 0 or > 256 || o.Height is <= 0 or > 512 || o.EyeHeight < 0 || o.EyeHeight > o.Height ||
           o.StepHeight is < 0 or > 128 || o.MaxSlopeDegrees is <= 0 or >= 90 || o.MoveSpeed is <= 0 or > 4000 || o.JumpSpeed is <= 0 or > 4000 || o.Gravity is <= 0 or > 10000 ||
           o.SampleSpacing is < .25f or > 128 || o.SupportDepth is <= 0 or > 1024 || o.MaxSamples is < 2 or > 16384) throw new ArgumentOutOfRangeException(nameof(o), "Invalid player dimensions, physics, sampling or support limits.");
    }
}
