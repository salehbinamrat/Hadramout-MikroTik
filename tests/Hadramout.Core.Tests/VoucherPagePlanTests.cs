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

    [Theory]
    [InlineData(false, 2, 3)]
    [InlineData(true, 3, 2)]
    public void MaximumBatchKeepsEveryFractionalCardUniqueAndInsideItsPage(
        bool landscape, int columns, int rows)
    {
        // An independent fixture: 66.25 × 98.5 mm, 1.25 mm outer margins,
        // 0.75 mm spacing and square 30.5 mm cards fit 2 × 3 or 3 × 2.
        var template = new VoucherPreviewTemplate(PreviewPaperKind.Custom, landscape, 30.5m, 30.5m, 1.25m, 0.75m)
        { CustomPaperWidth = 66.25m, CustomPaperHeight = 98.5m };
        var plan = new VoucherPagePlan(template, 10_000);
        Assert.Equal(6, plan.Capacity);
        Assert.Equal(1667, plan.PageCount);

        decimal paperWidth = landscape ? 98.5m : 66.25m;
        decimal paperHeight = landscape ? 66.25m : 98.5m;
        decimal[] validLeft = landscape ? [66.75m, 35.5m, 4.25m] : [34.5m, 3.25m];
        decimal[] validTop = landscape ? [1.25m, 32.5m] : [1.25m, 32.5m, 63.75m];
        int ordinal = 1;
        for (int pageNumber = 1; pageNumber <= 1667; pageNumber++)
        {
            int expectedCount = pageNumber == 1667 ? 4 : 6;
            Assert.Equal(new VoucherPageRange(pageNumber, ordinal, expectedCount), plan.GetPage(pageNumber));

            var seen = new HashSet<(decimal Left, decimal Top)>();
            for (int i = 0; i < expectedCount; i++, ordinal++)
            {
                var cell = plan.GetCell(ordinal);
                Assert.Equal(pageNumber, cell.Page);
                Assert.Equal(ordinal, cell.Ordinal);
                Assert.InRange(cell.Row, 0, rows - 1);
                Assert.InRange(cell.Column, 0, columns - 1);
                Assert.Equal(new VoucherFieldBounds(validLeft[i % columns], validTop[i / columns], 30.5m, 30.5m),
                    cell.Bounds);
                Assert.True(seen.Add((cell.Bounds.Left, cell.Bounds.Top)));
                Assert.InRange(cell.Bounds.Left, 1.25m, paperWidth - 1.25m - 30.5m);
                Assert.InRange(cell.Bounds.Top, 1.25m, paperHeight - 1.25m - 30.5m);
            }
        }
        Assert.Equal(10_001, ordinal);
    }
}
