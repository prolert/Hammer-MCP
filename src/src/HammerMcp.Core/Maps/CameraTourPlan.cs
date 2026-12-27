using System.ComponentModel;
using System.Numerics;

namespace HammerMcp.Core.Maps;

public sealed record CameraTourView(
    [property: Description("Unique short label for this viewpoint.")] string Name,
    [property: Description("Exact camera position [x,y,z] in Hammer units.")] float[] Position,
    [property: Description("Exact point the camera looks at [x,y,z] in Hammer units.")] float[] Target);

/// <summary>Validated immutable positions reused for camera tours and before/after captures.</summary>
public sealed class CameraTourPlan
{
    public sealed record View(string Name, Vector3 Position, Vector3 Target)
    {
        public Vector3 Forward => Vector3.Normalize(Target - Position);
        public bool Matches(Vector3 position, Vector3 forward) =>
            float.IsFinite(forward.LengthSquared()) && forward.LengthSquared() > 1e-8f &&
            Vector3.Distance(position, Position) <= .25f && Vector3.Dot(Vector3.Normalize(forward), Forward) >= .9999f;
    }

    public IReadOnlyList<View> Views { get; }
    private CameraTourPlan(View[] views) => Views = Array.AsReadOnly(views);

    public static CameraTourPlan Create(IReadOnlyList<CameraTourView> views)
    {
        if (views.Count is < 1 or > 6)
            throw new ArgumentException("Supply between one and six explicit viewpoints.");
        var names = new HashSet<string>(StringComparer.Ordinal);
        return new(views.Select(v =>
        {
            if (v is null || string.IsNullOrWhiteSpace(v.Name) || v.Name.Length > 80 || !names.Add(v.Name))
                throw new ArgumentException("Each viewpoint needs a unique nonempty name of at most 80 characters.");
            Vector3 Point(float[] coordinates)
            {
                if (coordinates is not { Length: 3 } || coordinates.Any(c => !float.IsFinite(c) || MathF.Abs(c) > 131072))
                    throw new ArgumentException("Positions and targets must contain three finite world coordinates within +/-131072.");
                return new(coordinates);
            }
            var position = Point(v.Position);
            var target = Point(v.Target);
            if (Vector3.Distance(position, target) < 1)
                throw new ArgumentException("Each camera target must be at least one Hammer unit from its position.");
            return new View(v.Name, position, target);
        }).ToArray());
    }
}
