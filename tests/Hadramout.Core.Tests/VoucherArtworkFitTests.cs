using Hadramout.Core;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed class VoucherArtworkFitTests
{
    [Fact]
    public void WideArtworkFitsWithoutCroppingAndIsCentredVertically()
    {
        var bounds = VoucherArtworkFit.Contain(85m, 55m, 1700, 850);
        Assert.Equal(new VoucherArtworkBounds(0m, 6.25m, 85m, 42.5m), bounds);
    }

    [Fact]
    public void TallArtworkFitsWithoutCroppingAndIsCentredHorizontally()
    {
        var bounds = VoucherArtworkFit.Contain(85m, 55m, 600, 1200);
        Assert.Equal(new VoucherArtworkBounds(28.75m, 0m, 27.5m, 55m), bounds);
    }

    [Fact]
    public void MatchingRatiosFillTheCardExactly()
    {
        var bounds = VoucherArtworkFit.Contain(84m, 56m, 1200, 800);
        Assert.Equal(new VoucherArtworkBounds(0m, 0m, 84m, 56m), bounds);
    }

    [Fact]
    public void ExtremePositiveDimensionsStillFitWithoutOverflow()
    {
        var bounds = VoucherArtworkFit.Contain(297m, 10m, 1, int.MaxValue);
        Assert.True(bounds.Width > 0m && bounds.Width < 0.001m);
        Assert.Equal(10m, bounds.Height);
        Assert.Equal(0m, bounds.Top);
        Assert.Equal(297m, bounds.Left * 2m + bounds.Width);
    }

    public static TheoryData<decimal, decimal, int, int, string> InvalidSizes => new()
    {
        { 9m, 55m, 1, 1, "cardWidth" },
        { 85m, 298m, 1, 1, "cardHeight" },
        { 85m, 55m, 0, 1, "pixelWidth" },
        { 85m, 55m, 1, -1, "pixelHeight" }
    };

    [Theory]
    [MemberData(nameof(InvalidSizes))]
    public void RejectsInvalidDimensions(decimal cardWidth, decimal cardHeight,
        int pixelWidth, int pixelHeight, string parameter)
    {
        var error = Assert.Throws<ArgumentOutOfRangeException>(
            () => VoucherArtworkFit.Contain(cardWidth, cardHeight, pixelWidth, pixelHeight));
        Assert.Equal(parameter, error.ParamName);
    }
}
