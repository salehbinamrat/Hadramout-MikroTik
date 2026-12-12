namespace Hadramout.Core;

// Pure nominal page distribution. Ordinals are not voucher identities or proof of confirmation.
// No printer, credential, database, or dispatch access.
public sealed class VoucherPagePlan
{
    public const int MaxSampleCount = 10_000;
    private readonly VoucherPaperLayout layout;

    public VoucherPagePlan(VoucherPreviewTemplate template, int count)
    {
        ArgumentNullException.ThrowIfNull(template);
        if (count is < 1 or > MaxSampleCount)
            throw new ArgumentOutOfRangeException(nameof(count));
        layout = template.CalculateLayout();
        Count = count;
    }

    public int Count { get; }
    public int Capacity => layout.Capacity;
    public int PageCount => (Count - 1) / Capacity + 1;

    // All page numbers and ordinals are one-based, row and column are zero-based.
    public VoucherPageRange GetPage(int page)
    {
        if (page < 1 || page > PageCount) throw new ArgumentOutOfRangeException(nameof(page));
        int start = (page - 1) * Capacity + 1;
        return new(page, start, Math.Min(Capacity, Count - start + 1));
    }

    public VoucherPageCell GetCell(int ordinal)
    {
        if (ordinal < 1 || ordinal > Count) throw new ArgumentOutOfRangeException(nameof(ordinal));
        int within = (ordinal - 1) % Capacity;
        int row = within / layout.Columns, column = within % layout.Columns;
        decimal left = layout.PaperWidth - layout.Margin - layout.CardWidth -
            column * (layout.CardWidth + layout.Gap);
        decimal top = layout.Margin + row * (layout.CardHeight + layout.Gap);
        return new((ordinal - 1) / Capacity + 1, ordinal, row, column,
            new VoucherFieldBounds(left, top, layout.CardWidth, layout.CardHeight));
    }
}

public readonly record struct VoucherPageRange(int Page, int FirstOrdinal, int Count);
public readonly record struct VoucherPageCell(int Page, int Ordinal, int Row, int Column, VoucherFieldBounds Bounds);
