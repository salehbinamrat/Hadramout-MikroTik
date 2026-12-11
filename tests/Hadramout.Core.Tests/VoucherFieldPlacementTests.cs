using Hadramout.Core;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed class VoucherFieldPlacementTests
{
    [Fact]
    public void RightInsetIsMeasuredFromCardRightEdge()
    {
        var bounds = VoucherFieldPlacement.Calculate(85m, 55m, 5m, 8m, 27m, 7m);
        Assert.Equal(new VoucherFieldBounds(53m, 8m, 27m, 7m), bounds);
    }

    [Fact]
    public void FieldCanExactlyTouchAllCardEdges()
    {
        var bounds = VoucherFieldPlacement.Calculate(85m, 55m, 0m, 0m, 85m, 55m);
        Assert.Equal(new VoucherFieldBounds(0m, 0m, 85m, 55m), bounds);
    }

    [Fact]
    public void FractionalMillimetresAreNotRounded()
    {
        var bounds = VoucherFieldPlacement.Calculate(60m, 40m, 2.375m, 2.5m, 17.5m, 4.75m);
        Assert.Equal(new VoucherFieldBounds(40.125m, 2.5m, 17.5m, 4.75m), bounds);
    }

    public static TheoryData<decimal, decimal, decimal, decimal, decimal, decimal> InvalidPlacements => new()
    {
        { 85m, 55m, 60m, 0m, 26m, 1m }, // crosses the left edge
        { 85m, 55m, 0m, 52m, 1m, 4m }, // crosses the bottom edge
        { 85m, 55m, decimal.MaxValue, 0m, 1m, 1m }, // must reject without overflow
        { 85m, 55m, -1m, 0m, 1m, 1m },
        { 85m, 55m, 0m, 0m, 0m, 1m },
        { 9m, 55m, 0m, 0m, 1m, 1m }
    };

    [Theory]
    [MemberData(nameof(InvalidPlacements))]
    public void RejectsInvalidPlacementBeforeReturningBounds(decimal cardWidth, decimal cardHeight,
        decimal rightInset, decimal topInset, decimal width, decimal height)
    {
        Assert.ThrowsAny<ArgumentException>(
            () => VoucherFieldPlacement.Calculate(cardWidth, cardHeight, rightInset, topInset, width, height));
    }
}
