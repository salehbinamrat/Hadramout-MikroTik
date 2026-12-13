using Hadramout.Desktop.ViewModels;
using Xunit;

namespace Hadramout.Desktop.Tests;

public sealed class CatalogPaginationTests
{
    [Fact]
    public void RefreshAndChangedSearchStartAtZeroWithoutMutatingAcceptedState()
    {
        var model = new CatalogPaginationViewModel();
        model.Accept(3, "old", 100, true);
        Assert.True(model.TrySelectPage("old", CatalogNavigation.Refresh, out int refresh));
        Assert.Equal(0, refresh);
        Assert.True(model.TrySelectPage("new", CatalogNavigation.Next, out int changed));
        Assert.Equal(0, changed);
        Assert.Equal(3, model.Page);
        Assert.Equal("old", model.Search);
    }

    [Fact]
    public void PreviousAndNextRespectAcceptedState()
    {
        var model = new CatalogPaginationViewModel();
        Assert.False(model.TrySelectPage("", CatalogNavigation.Next, out _));
        Assert.True(model.TrySelectPage("", CatalogNavigation.Previous, out int first));
        Assert.Equal(0, first);
        model.Accept(2, "", 100, true);
        Assert.True(model.TrySelectPage("", CatalogNavigation.Next, out int next));
        Assert.Equal(3, next);
        Assert.True(model.TrySelectPage("", CatalogNavigation.Previous, out int previous));
        Assert.Equal(1, previous);
        model.Accept(3, "", 4, false);
        Assert.False(model.CanNext);
        Assert.True(model.CanPrevious);
        Assert.False(model.TrySelectPage("", CatalogNavigation.Next, out _));
    }

    [Fact]
    public void MaxPageCannotOverflowAndStatusDoesNotClaimEndOfData()
    {
        var model = new CatalogPaginationViewModel();
        model.Accept(CatalogPaginationViewModel.MaxPage, "", 100, true);
        Assert.False(model.CanNext);
        Assert.False(model.TrySelectPage("", CatalogNavigation.Next, out _));
        Assert.Contains("حد الصفحات", model.Status);
        Assert.Contains("100001", model.Status);
    }

    [Fact]
    public void ResetRemovesStalePageAndNotifies()
    {
        var model = new CatalogPaginationViewModel();
        int notifications = 0;
        model.PropertyChanged += (_, _) => notifications++;
        model.Accept(1, "test", 100, true);
        model.Reset();
        Assert.Equal(2, notifications);
        Assert.Equal(0, model.Page);
        Assert.Equal("", model.Search);
        Assert.False(model.CanNext);
        Assert.False(model.CanPrevious);
        Assert.DoesNotContain("100", model.Status);
    }

    [Fact]
    public void CatalogsAreIndependentAndChangingScopeResetsOnlyBatches()
    {
        var model = new WorkspaceCatalogViewModel();
        model.Plans.Accept(2, "plans", 100, true);
        model.Batches.Accept(3, "batches", 100, true);
        var scope = Guid.NewGuid();
        model.SetBatchPlanScope(scope);
        Assert.Equal(scope, model.BatchPlanScope);
        Assert.Equal(2, model.Plans.Page);
        Assert.Equal(0, model.Batches.Page);
        Assert.Same(model.Batches, model.For(true));
        Assert.Same(model.Plans, model.For(false));
        model.Batches.Accept(1, "", 100, true);
        model.SetBatchPlanScope(scope);
        Assert.Equal(1, model.Batches.Page);
        model.ResetPages();
        Assert.Equal(scope, model.BatchPlanScope);
        Assert.Equal(0, model.Plans.Page);
        Assert.Equal(0, model.Batches.Page);
        model.SetBatchPlanScope(null);
        Assert.Null(model.BatchPlanScope);
        Assert.Throws<ArgumentException>(() => model.SetBatchPlanScope(Guid.Empty));
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(100001, 0)]
    [InlineData(0, -1)]
    [InlineData(0, 101)]
    public void InvalidResultCannotChangeAcceptedState(int page, int count)
    {
        var model = new CatalogPaginationViewModel();
        model.Accept(1, "safe", 100, true);
        Assert.Throws<ArgumentOutOfRangeException>(() => model.Accept(page, "bad", count, false));
        Assert.Equal(1, model.Page);
        Assert.Equal("safe", model.Search);
        Assert.True(model.CanNext);
    }
}
