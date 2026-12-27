using System.Numerics;
using HammerMcp.Core.Maps;

namespace HammerMcp.Tests;

public class CameraTourPlanTests
{
    [Fact]
    public void StoresFixedPositionsAndChecksTheActualCamera()
    {
        float[] position = [1, 2, 3];
        var plan = CameraTourPlan.Create([new("north", position, [101, 2, 3])]);
        position[0] = 900;
        var view = Assert.Single(plan.Views);
        Assert.Equal(new Vector3(1, 2, 3), view.Position);
        Assert.True(view.Matches(new(1, 2, 3), Vector3.UnitX));
        Assert.False(view.Matches(new(4, 2, 3), Vector3.UnitX));
        Assert.False(view.Matches(new(1, 2, 3), -Vector3.UnitX));
    }

    [Fact]
    public void RejectsEmptyDuplicateOrUnsafeViews()
    {
        Assert.Throws<ArgumentException>(() => CameraTourPlan.Create([]));
        Assert.Throws<ArgumentException>(() => CameraTourPlan.Create([new("a", [0, 0, 0], [0, 0, 0])]));
        Assert.Throws<ArgumentException>(() => CameraTourPlan.Create([new("a", [float.NaN, 0, 0], [4, 0, 0])]));
        Assert.Throws<ArgumentException>(() => CameraTourPlan.Create([new("a", [0, 0], [4, 0, 0])]));
        Assert.Throws<ArgumentException>(() => CameraTourPlan.Create([new("a", [0, 0, 0], [4, 0, 0]), new("a", [0, 0, 0], [4, 0, 0])]));
    }
}
