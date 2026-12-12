using Hadramout.Core;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed class VoucherFieldDirectPositionTests
{
    [Theory]
    [InlineData(10, 5, 10, 5)]
    [InlineData(-1, -1, 0, 0)]
    [InlineData(100, 100, 24, 24)]
    [InlineData(100, 4, 24, 4)]
    public void MoveClampsWithoutResizing(int x, int y, int expectedX, int expectedY)
    {
        Assert.Equal(new VoucherFieldBounds(expectedX, expectedY, 24, 6),
            VoucherFieldPlacement.MoveTo(48, 30, new(12, 3, 24, 6), x, y));
    }

    [Fact]
    public void PrecisionAndFractionalEdgeArePreserved()
    {
        var bounds = new VoucherFieldBounds(1, 1, 24, 6);
        Assert.Equal(new VoucherFieldBounds(1.24m, 2.35m, 24, 6),
            VoucherFieldPlacement.MoveTo(48, 30, bounds, 1.235m, 2.345m));
        Assert.Equal(new VoucherFieldBounds(24.004m, 24.006m, 24, 6),
            VoucherFieldPlacement.MoveTo(48.004m, 30.006m, bounds, decimal.MaxValue, decimal.MaxValue));
    }

    [Fact]
    public void InvalidStartingRectangleIsRejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            VoucherFieldPlacement.MoveTo(48, 30, new(25, 3, 24, 6), 0, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            VoucherFieldPlacement.MoveTo(48, 30, new(12, 25, 24, 6), 0, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            VoucherFieldPlacement.MoveTo(decimal.MinValue, 30, new(1, 1, 24, 6), 0, 0));
    }

    [Theory]
    [InlineData(10, 3, true)]
    [InlineData(24, 0, false)]
    [InlineData(0, 6, false)]
    [InlineData(25, 7, false)]
    [InlineData(0, 0, true)]
    public void DetectsAreaOverlapNotTouchingEdges(int x, int y, bool expected)
    {
        var first = new VoucherFieldBounds(0, 0, 24, 6);
        var second = new VoucherFieldBounds(x, y, 10, 5);
        Assert.Equal(expected, VoucherFieldPlacement.Overlaps(first, second));
        Assert.Equal(expected, VoucherFieldPlacement.Overlaps(second, first));
    }
}
