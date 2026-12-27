using System.Numerics;

namespace HammerMcp.Core.Maps;

/// <summary>One nonspatial native Paint Geometry or Paint Alpha Add filter dab on a saved face grid.</summary>
public sealed record TerrainDab(int SideId, int Row, int Column, string Channel, float Amount, int Size = 1)
{
    private const float ExportTolerance = .01f;
    private static readonly int[] SupportedSizes = [1, 3, 5, 7];

    /// <summary>Predict a native dab without mutating its input. Refuses footprints touching a displacement boundary.</summary>
    public TerrainFace Apply(TerrainFace face)
    {
        ArgumentNullException.ThrowIfNull(face);
        if (!Valid(face)) throw new ArgumentException("The displacement must have valid power 2..4 grids, finite points and alpha 0..255.", nameof(face));
        if (face.SideId != SideId) throw new ArgumentException("The dab side ID does not match the displacement.", nameof(face));
        if (Channel is not ("x" or "y" or "z" or "alpha")) throw new ArgumentException("Use channel x, y, z or alpha.", nameof(Channel));
        float cap = Channel == "alpha" ? 255 : 128;
        if (!float.IsFinite(Amount) || Amount == 0 || MathF.Abs(Amount) > cap)
            throw new ArgumentException($"The dab amount must be finite, nonzero and within -{cap}..{cap}.", nameof(Amount));
        if (!SupportedSizes.Contains(Size)) throw new ArgumentException("Native Add filter sizes are 1, 3, 5 or 7.", nameof(Size));
        int radius = Size / 2, n = face.Size;
        if (Row <= radius || Row >= n - 1 - radius || Column <= radius || Column >= n - 1 - radius)
            throw new ArgumentException("The entire native filter footprint must stay inside the displacement boundary. Reduce size or move the center.");

        var points = (Vector3[])face.Points.Clone();
        var alpha = (float[])face.Alpha.Clone();
        var axis = Channel switch { "x" => Vector3.UnitX, "y" => Vector3.UnitY, "z" => Vector3.UnitZ, _ => Vector3.Zero };
        for (int dr = -radius; dr <= radius; dr++)
            for (int dc = -radius; dc <= radius; dc++)
            {
                float weight = Weight(radius, dr, dc);
                if (weight == 0) continue;
                int at = (Row + dr) * n + Column + dc;
                if (Channel == "alpha") alpha[at] = Math.Clamp(alpha[at] + Amount * weight, 0, 255);
                else
                {
                    points[at] += axis * (Amount * weight);
                    if (!Finite(points[at])) throw new ArgumentException("The dab would produce a nonfinite world coordinate.");
                }
            }
        return face with { Base = (Vector3[])face.Base.Clone(), Points = points, Alpha = alpha };
    }

    /// <summary>Recognize one native dab. Unknown changes and mixed channels return null. Saturated alpha uses an equivalent bounded amount.</summary>
    public static TerrainDab? Match(TerrainFace before, TerrainFace after)
    {
        if (!Valid(before) || !Valid(after) || !SameMetadata(before, after)) return null;
        string? channel = null;
        int sign = 0;
        for (int i = 0; i < before.Points.Length; i++)
        {
            var delta = after.Points[i] - before.Points[i];
            if (!Observe(delta.X, "x") || !Observe(delta.Y, "y") || !Observe(delta.Z, "z") ||
                !Observe(after.Alpha[i] - before.Alpha[i], "alpha")) return null;
        }
        if (channel is null) return null;
        int n = before.Size;
        foreach (int size in SupportedSizes)
        {
            int radius = size / 2;
            for (int row = radius + 1; row < n - 1 - radius; row++)
                for (int column = radius + 1; column < n - 1 - radius; column++)
                {
                    float amount = 0;
                    bool outside = false;
                    for (int i = 0; i < before.Points.Length; i++)
                    {
                        float delta = Difference(before, after, i, channel);
                        if (delta == 0) continue;
                        float weight = Weight(radius, i / n - row, i % n - column);
                        if (weight == 0) { outside = true; break; }
                        amount = Math.Max(amount, MathF.Abs(delta) / weight);
                    }
                    if (outside || amount == 0 || amount > (channel == "alpha" ? 255 : 128)) continue;
                    var dab = new TerrainDab(before.SideId, row, column, channel, amount * sign, size);
                    if (SameValues(dab.Apply(before), after, ExportTolerance)) return dab;
                }
        }
        return null;

        bool Observe(float delta, string next)
        {
            if (delta == 0) return true;
            if (!float.IsFinite(delta)) return false;
            int direction = Math.Sign(delta);
            if (channel is not null && (channel != next || sign != direction)) return false;
            channel = next;
            sign = direction;
            return true;
        }
    }

    /// <summary>Verify the complete post-edit face set, retaining all IDs and exactly preserving unrelated faces.</summary>
    public static bool Verify(IReadOnlyDictionary<int, TerrainFace> before, IReadOnlyDictionary<int, TerrainFace> after, TerrainFace expected)
    {
        if (before is null || after is null || !Valid(expected) || before.Count != after.Count ||
            !before.TryGetValue(expected.SideId, out var original) || !Valid(original) || !SameMetadata(original, expected)) return false;
        foreach (var (id, face) in before)
        {
            if (!Valid(face) || face.SideId != id || !after.TryGetValue(id, out var actual) ||
                !Valid(actual) || !SameMetadata(face, actual)) return false;
            if (id == expected.SideId)
            {
                if (!SameValues(expected, actual, ExportTolerance) || SameValues(face, actual, 0)) return false;
                for (int i = 0; i < face.Points.Length; i++)
                {
                    if (face.Points[i] == expected.Points[i] && face.Points[i] != actual.Points[i]) return false;
                    if (face.Alpha[i] == expected.Alpha[i] && face.Alpha[i] != actual.Alpha[i]) return false;
                    if (face.Points[i] != expected.Points[i] && face.Points[i] == actual.Points[i]) return false;
                    if (face.Alpha[i] != expected.Alpha[i] && face.Alpha[i] == actual.Alpha[i]) return false;
                }
            }
            else if (!SameValues(face, actual, 0)) return false;
        }
        return true;
    }

    private static float Weight(int radius, int dr, int dc)
    {
        int distance = Math.Abs(dr) + Math.Abs(dc);
        return distance > radius ? 0 : MathF.Pow(.5f, distance);
    }

    private static float Difference(TerrainFace before, TerrainFace after, int index, string channel) => channel switch
    {
        "x" => after.Points[index].X - before.Points[index].X,
        "y" => after.Points[index].Y - before.Points[index].Y,
        "z" => after.Points[index].Z - before.Points[index].Z,
        _ => after.Alpha[index] - before.Alpha[index]
    };

    private static bool Valid(TerrainFace? f) => f is { Power: >= 2 and <= 4, SideId: > 0, BrushId: > 0 } &&
        !string.IsNullOrEmpty(f.Material) && f.Base is not null && f.Points is not null && f.Alpha is not null &&
        f.Base.Length == f.Size * f.Size && f.Points.Length == f.Base.Length && f.Alpha.Length == f.Points.Length &&
        f.Base.All(Finite) && f.Points.All(Finite) && f.Alpha.All(a => float.IsFinite(a) && a is >= 0 and <= 255);

    private static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
    private static bool SameMetadata(TerrainFace a, TerrainFace b) => a.SideId == b.SideId && a.BrushId == b.BrushId &&
        a.Power == b.Power && string.Equals(a.Material, b.Material, StringComparison.OrdinalIgnoreCase) &&
        a.Base.AsSpan().SequenceEqual(b.Base);

    private static bool SameValues(TerrainFace a, TerrainFace b, float tolerance)
    {
        if (!SameMetadata(a, b) || a.Points.Length != b.Points.Length || a.Alpha.Length != b.Alpha.Length) return false;
        if (tolerance == 0) return a.Points.AsSpan().SequenceEqual(b.Points) && a.Alpha.AsSpan().SequenceEqual(b.Alpha);
        for (int i = 0; i < a.Points.Length; i++)
            if (Vector3.Distance(a.Points[i], b.Points[i]) > tolerance || MathF.Abs(a.Alpha[i] - b.Alpha[i]) > tolerance)
                return false;
        return true;
    }
}
