using System.ComponentModel;

namespace Hadramout.Desktop.ViewModels;

public enum CatalogNavigation { Refresh, Previous, Next }

// UI-thread owned state; no WPF controls, SQL, credentials, or network access.
public sealed class CatalogPaginationViewModel : INotifyPropertyChanged
{
    // Match LocalWorkspaceCatalog.ReadPage's bounds.
    public const int MaxPage = 100_000;
    public int Page { get; private set; }
    public string Search { get; private set; } = "";
    public bool CanPrevious => Page > 0;
    public bool CanNext { get; private set; }
    public string Status { get; private set; } = "لم تُقرأ البيانات بعد.";
    public event PropertyChangedEventHandler? PropertyChanged;

    public bool TrySelectPage(string search, CatalogNavigation navigation, out int page)
    {
        ArgumentNullException.ThrowIfNull(search);
        if (!Enum.IsDefined(navigation)) throw new ArgumentOutOfRangeException(nameof(navigation));
        page = 0;
        if (!string.Equals(search, Search, StringComparison.Ordinal) || navigation == CatalogNavigation.Refresh)
            return true;
        if (navigation == CatalogNavigation.Previous)
        {
            page = Math.Max(0, Page - 1);
            return true;
        }
        if (!CanNext) return false;
        page = Page + 1;
        return true;
    }

    public void Accept(int page, string search, int count, bool hasNext)
    {
        ArgumentNullException.ThrowIfNull(search);
        if (page is < 0 or > MaxPage) throw new ArgumentOutOfRangeException(nameof(page));
        if (count is < 0 or > 100) throw new ArgumentOutOfRangeException(nameof(count));
        Page = page;
        Search = search;
        CanNext = hasNext && page < MaxPage;
        Status = FormattableString.Invariant($"الصفحة {page + 1} — السجلات المعروضة: {count}") +
            (CanNext ? " — توجد صفحة أخرى." : hasNext ? " — بلغ العرض حد الصفحات؛ ضيّق البحث." : " — نهاية النتائج.");
        Notify();
    }

    public void Reset()
    {
        Page = 0;
        Search = "";
        CanNext = false;
        Status = "لم تُقرأ البيانات بعد.";
        Notify();
    }

    private void Notify() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
}

public sealed class WorkspaceCatalogViewModel
{
    public CatalogPaginationViewModel Plans { get; } = new();
    public CatalogPaginationViewModel Batches { get; } = new();
    public Guid? BatchPlanScope { get; private set; }

    public CatalogPaginationViewModel For(bool batches) => batches ? Batches : Plans;

    public void ResetPages()
    {
        Plans.Reset();
        Batches.Reset();
    }

    public void SetBatchPlanScope(Guid? plan)
    {
        if (plan == Guid.Empty) throw new ArgumentException("Exact plan required.", nameof(plan));
        if (BatchPlanScope == plan) return;
        BatchPlanScope = plan;
        Batches.Reset();
    }
}
