using System.Numerics;

namespace HammerMcp.Core.Maps;

/// <summary>Source ClientToWorld, with y flipped and the near plane at z=0.</summary>
public sealed class EditorProjection
{
    private readonly float[] _m;
    public Vector3 Origin { get; }

    private EditorProjection(ReadOnlySpan<float> values)
    {
        Origin = new Vector3(values[..3]);
        _m = values[3..].ToArray();
    }

    public static EditorProjection Parse(ReadOnlySpan<float> values)
    {
        if (values.Length != 19) throw new InvalidDataException("Expected an eye and 4x4 inverse view-projection.");
        foreach (float f in values)
            if (!float.IsFinite(f)) throw new InvalidDataException("Invalid camera values.");
        var p = new EditorProjection(values);
        var center = p.Ray(.5f, .5f);
        var right = p.Ray(1, .5f);
        var up = p.Ray(.5f, 0);
        if (Math.Abs(Vector3.Dot(Vector3.Cross(right, up), center)) < 1e-6f)
            throw new InvalidDataException("Degenerate viewport projection.");
        return p;
    }

    public Vector3 Ray(float x, float y)
    {
        if (!(x >= 0 && x <= 1)) throw new ArgumentOutOfRangeException(nameof(x));
        if (!(y >= 0 && y <= 1)) throw new ArgumentOutOfRangeException(nameof(y));
        double Row(int i) => _m[i] * (2d * x - 1) + _m[i + 1] * (1 - 2d * y) + _m[i + 3];
        double w = Row(12);
        if (Math.Abs(w) < 1e-10) throw new InvalidDataException("Invalid homogeneous depth.");
        var direction = new Vector3((float)(Row(0) / w - Origin.X),
            (float)(Row(4) / w - Origin.Y), (float)(Row(8) / w - Origin.Z));
        if (!float.IsFinite(direction.LengthSquared()) || direction.LengthSquared() < 1e-12f)
            throw new InvalidDataException("Invalid camera ray.");
        return Vector3.Normalize(direction);
    }
}
