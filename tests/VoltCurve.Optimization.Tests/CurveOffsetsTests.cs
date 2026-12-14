using VoltCurve.Core;

namespace VoltCurve.Optimization.Tests;

public class CurveOffsetsTests
{
    [Fact]
    public void Zero_ReturnsRequestedCountOfZeros()
    {
        var offsets = CurveOffsets.Zero(5);

        Assert.Equal(5, offsets.OffsetsKhz.Count);
        Assert.All(offsets.OffsetsKhz, o => Assert.Equal(0, o));
        Assert.True(offsets.IsStock());
    }

    [Fact]
    public void IsStock_AllowsSmallDriverRoundingAndRejectsRealOffsets()
    {
        Assert.True(new CurveOffsets([0, 500, -1000]).IsStock());
        Assert.False(new CurveOffsets([0, 15_000, 0]).IsStock());
        Assert.False(new CurveOffsets([]).IsStock());
    }

    [Fact]
    public void Matches_RespectsToleranceAndLength()
    {
        var saved = new CurveOffsets([120_000, 90_000, -45_000]);
        Assert.True(saved.Matches([120_500, 89_200, -45_000]));
        Assert.False(saved.Matches([120_000, 75_000, -45_000]));
        Assert.False(saved.Matches([120_000, 90_000]));
    }
}
