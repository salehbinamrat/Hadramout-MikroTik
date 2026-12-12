namespace Hadramout.Core;

// Geometry only. Dimensions are nominal millimetres, not printer capabilities.
// No voucher identities, credentials, issuance or printing in this model.
public enum PreviewPaperKind { A4, A5, Thermal58, Thermal80, Custom }

public sealed record VoucherPaperLayout(decimal PaperWidth, decimal PaperHeight,
    decimal CardWidth, decimal CardHeight, decimal Margin, decimal Gap, int Columns, int Rows)
{
    public int Capacity => checked(Columns * Rows);

    public static VoucherPaperLayout Calculate(PreviewPaperKind paper, bool landscape,
        decimal cardWidth, decimal cardHeight, decimal margin, decimal gap,
        decimal? customWidth = null, decimal? customHeight = null)
    {
        if (paper == PreviewPaperKind.Custom)
        {
            if (customWidth is not decimal cw || customHeight is not decimal ch ||
                cw is < 10m or > 297m || ch is < 10m or > 297m)
                throw new ArgumentOutOfRangeException(nameof(customWidth), "Custom paper dimensions must be 10–297 mm.");
        }
        else if (customWidth.HasValue || customHeight.HasValue)
            throw new ArgumentException("Custom paper dimensions require the custom paper kind.");
        var (width, height) = paper switch
        {
            PreviewPaperKind.A4 => (210m, 297m),
            PreviewPaperKind.A5 => (148m, 210m),
            PreviewPaperKind.Thermal58 => (58m, 120m),
            PreviewPaperKind.Thermal80 => (80m, 120m),
            PreviewPaperKind.Custom => (customWidth!.Value, customHeight!.Value),
            _ => throw new ArgumentOutOfRangeException(nameof(paper))
        };
        // Roll preview uses a fixed 120 mm sample segment, not a cut length.
        if (landscape)
        {
            if (paper is PreviewPaperKind.Thermal58 or PreviewPaperKind.Thermal80)
                throw new ArgumentException("Roll preview does not support landscape.", nameof(landscape));
            (width, height) = (height, width);
        }
        if (cardWidth is < 10m or > 297m || cardHeight is < 10m or > 297m)
            throw new ArgumentOutOfRangeException(nameof(cardWidth), "Card dimensions must be 10–297 mm.");
        if (margin is < 0m or > 30m || gap is < 0m or > 20m)
            throw new ArgumentOutOfRangeException(nameof(margin), "Invalid margin or spacing.");
        decimal availableWidth = width - 2 * margin;
        decimal availableHeight = height - 2 * margin;
        if (cardWidth > availableWidth || cardHeight > availableHeight)
            throw new ArgumentException("The card does not fit within the paper margins.");
        int columns = (int)decimal.Floor((availableWidth + gap) / (cardWidth + gap));
        int rows = (int)decimal.Floor((availableHeight + gap) / (cardHeight + gap));
        return new(width, height, cardWidth, cardHeight, margin, gap, columns, rows);
    }
}
