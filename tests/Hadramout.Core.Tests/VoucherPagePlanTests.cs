using Hadramout.Core;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed class VoucherPagePlanTests
{
    private static VoucherPreviewTemplate Template(PreviewPaperKind kind = PreviewPaperKind.A4, bool landscape = false) =>
        new(kind, landscape, 48m, 30m, 3m, 3m);

    [Theory]
    [InlineData(1, 1, 1)]
    [InlineData(32, 1, 32)]
    [InlineData(33, 2, 1)]
    [InlineData(64, 2, 32)]
    [InlineData(10000, 313, 16)]
    public void ExactPageRangesIncludePartialFinalPage(int count, int pages, int last)
    {
        var plan = new VoucherPagePlan(Template(), count);
        Assert.Equal(32, plan.Capacity);
        Assert.Equal(pages, plan.PageCount);
        Assert.Equal(new VoucherPageRange(pages, (pages - 1) * 32 + 1, last), plan.GetPage(pages));
        Assert.Equal(count, Enumerable.Range(1, pages).Sum(page => plan.GetPage(page).Count));
    }

    [Fact]
    public void PositionsRunRightToLeftThenNextRowAndResetEachPage()
    {
        var plan = new VoucherPagePlan(Template(), 33);
        Assert.Equal(new VoucherPageCell(1, 1, 0, 0, new(159, 3, 48, 30)), plan.GetCell(1));
        Assert.Equal(new VoucherPageCell(1, 4, 0, 3, new(6, 3, 48, 30)), plan.GetCell(4));
        Assert.Equal(new VoucherPageCell(1, 5, 1, 0, new(159, 36, 48, 30)), plan.GetCell(5));
        Assert.Equal(new VoucherPageCell(2, 33, 0, 0, new(159, 3, 48, 30)), plan.GetCell(33));
    }

    [Theory]
    [InlineData(PreviewPaperKind.A4, true)]
    [InlineData(PreviewPaperKind.A5, false)]
    [InlineData(PreviewPaperKind.A5, true)]
    [InlineData(PreviewPaperKind.Thermal58, false)]
    [InlineData(PreviewPaperKind.Thermal80, false)]
    public void EveryCellStaysInsideMarginsAndPagesAreContiguous(PreviewPaperKind paper, bool landscape)
    {
        var template = Template(paper, landscape);
        var layout = template.CalculateLayout();
        var plan = new VoucherPagePlan(template, 101);
        for (int ordinal = 1; ordinal <= plan.Count; ordinal++)
        {
            var cell = plan.GetCell(ordinal);
            var page = plan.GetPage(cell.Page);
            Assert.InRange(ordinal, page.FirstOrdinal, page.FirstOrdinal + page.Count - 1);
            Assert.True(cell.Bounds.Left >= layout.Margin && cell.Bounds.Top >= layout.Margin);
            Assert.True(cell.Bounds.Left + cell.Bounds.Width <= layout.PaperWidth - layout.Margin);
            Assert.True(cell.Bounds.Top + cell.Bounds.Height <= layout.PaperHeight - layout.Margin);
        }
    }

    [Theory]
    [InlineData(false, 4, 3)]
    [InlineData(true, 4, 3)]
    public void CustomPaperSupportsPartialFinalPage(bool landscape, int capacity, int pages)
    {
        var template = new VoucherPreviewTemplate(PreviewPaperKind.Custom, landscape, 40, 30, 3, 3)
        { CustomPaperWidth = 100, CustomPaperHeight = 100 };
        var plan = new VoucherPagePlan(template, 9);
        Assert.Equal(capacity, plan.Capacity);
        Assert.Equal(pages, plan.PageCount);
        Assert.Equal(new VoucherPageRange(3, 9, 1), plan.GetPage(3));
        Assert.Equal(plan.GetCell(1).Bounds, plan.GetCell(9).Bounds);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(10001)]
    public void RejectsInvalidCount(int count) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new VoucherPagePlan(Template(), count));

    [Fact]
    public void InvalidPageOrdinalOrGeometryCannotBeUsed()
    {
        var plan = new VoucherPagePlan(Template(), 33);
        Assert.Throws<ArgumentOutOfRangeException>(() => plan.GetPage(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => plan.GetPage(3));
        Assert.Throws<ArgumentOutOfRangeException>(() => plan.GetCell(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => plan.GetCell(34));
        Assert.Throws<ArgumentException>(() => new VoucherPagePlan(Template() with { CardWidth = 297 }, 1));
    }
}
