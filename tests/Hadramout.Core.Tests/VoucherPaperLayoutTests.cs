using Hadramout.Core;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed class VoucherPaperLayoutTests
{
    [Theory]
    [InlineData(PreviewPaperKind.A4, false, 4, 8)]
    [InlineData(PreviewPaperKind.A4, true, 5, 6)]
    [InlineData(PreviewPaperKind.A5, false, 2, 6)]
    [InlineData(PreviewPaperKind.A5, true, 4, 4)]
    [InlineData(PreviewPaperKind.Thermal58, false, 1, 3)]
    [InlineData(PreviewPaperKind.Thermal80, false, 1, 3)]
    public void NominalPaperCapacityNeverExceedsMargins(PreviewPaperKind paper, bool landscape, int columns, int rows)
    {
        var layout = VoucherPaperLayout.Calculate(paper, landscape, 48m, 30m, 3m, 3m);
        Assert.Equal(columns, layout.Columns);
        Assert.Equal(rows, layout.Rows);
        Assert.Equal(columns * rows, layout.Capacity);
        Assert.True(layout.Columns * layout.CardWidth + (layout.Columns - 1) * layout.Gap + 2 * layout.Margin <= layout.PaperWidth);
        Assert.True(layout.Rows * layout.CardHeight + (layout.Rows - 1) * layout.Gap + 2 * layout.Margin <= layout.PaperHeight);
    }

    [Fact]
    public void ExactFitAndFractionalDimensionsAreDeterministic()
    {
        var exact = VoucherPaperLayout.Calculate(PreviewPaperKind.A4, false, 100m, 143.5m, 5m, 0m);
        Assert.Equal(4, exact.Capacity);
        var narrower = VoucherPaperLayout.Calculate(PreviewPaperKind.A4, false, 100.01m, 143.5m, 5m, 0m);
        Assert.Equal(2, narrower.Capacity);
    }

    [Fact]
    public void RejectsInvalidPaperOrientationAndGeometry()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => VoucherPaperLayout.Calculate((PreviewPaperKind)99, false, 48, 30, 3, 3));
        Assert.Throws<ArgumentException>(() => VoucherPaperLayout.Calculate(PreviewPaperKind.Thermal58, true, 48, 30, 3, 3));
        Assert.Throws<ArgumentException>(() => VoucherPaperLayout.Calculate(PreviewPaperKind.Thermal58, false, 58, 30, 3, 3));
        Assert.Throws<ArgumentOutOfRangeException>(() => VoucherPaperLayout.Calculate(PreviewPaperKind.A4, false, 0, 30, 3, 3));
        Assert.Throws<ArgumentOutOfRangeException>(() => VoucherPaperLayout.Calculate(PreviewPaperKind.A4, false, 48, 30, -1, 3));
        Assert.Throws<ArgumentOutOfRangeException>(() => VoucherPaperLayout.Calculate(PreviewPaperKind.A4, false, 48, 30, 3, 21));
        Assert.Throws<ArgumentException>(() => VoucherPaperLayout.Calculate(PreviewPaperKind.Thermal58, false, 10, 30, 30, 0));
    }
}
