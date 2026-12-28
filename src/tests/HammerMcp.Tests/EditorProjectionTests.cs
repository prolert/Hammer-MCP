using System.Numerics;
using HammerMcp.Core.Maps;

namespace HammerMcp.Tests;

public sealed class EditorProjectionTests
{
    private static readonly float[] Sample = [10, 20, 30, 2,0,0,10, 0,1,0,20, 0,0,1,31, 0,0,0,1];

    [Fact]
    public void NormalizedPixelUsesSnapshotTransformAndTopLeftOrigin()
    {
        var p = EditorProjection.Parse(Sample);
        Assert.Equal(new Vector3(10,20,30), p.Origin);
        Assert.Equal(Vector3.UnitZ, p.Ray(.5f,.5f));
        Assert.Equal(Vector3.Normalize(new Vector3(-2,1,1)), p.Ray(0,0));
        Assert.Equal(Vector3.Normalize(new Vector3(2,-1,1)), p.Ray(1,1));
        Assert.Throws<ArgumentOutOfRangeException>(() => p.Ray(float.NaN,.5f));
        Assert.Throws<ArgumentOutOfRangeException>(() => p.Ray(.9f,1.1f));
    }

    [Fact]
    public void InvalidProjectionsCannotProducePicks()
    {
        Assert.Throws<InvalidDataException>(() => EditorProjection.Parse([]));
        Assert.Throws<InvalidDataException>(() => EditorProjection.Parse(new float[19]));
        float[] invalid = [.. Sample];
        invalid[0] = float.PositiveInfinity;
        Assert.Throws<InvalidDataException>(() => EditorProjection.Parse(invalid));
        invalid = [.. Sample];
        invalid[18] = 0;
        Assert.Throws<InvalidDataException>(() => EditorProjection.Parse(invalid));
    }
}
