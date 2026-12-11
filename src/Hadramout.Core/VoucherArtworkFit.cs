namespace Hadramout.Core;

// A preview-only artwork rectangle in nominal card millimetres. No files are read.
public readonly record struct VoucherArtworkBounds(decimal Left, decimal Top, decimal Width, decimal Height);

public static class VoucherArtworkFit
{
    public static VoucherArtworkBounds Contain(decimal cardWidth, decimal cardHeight,
        int pixelWidth, int pixelHeight)
    {
        if (cardWidth is < 10m or > 297m)
            throw new ArgumentOutOfRangeException(nameof(cardWidth));
        if (cardHeight is < 10m or > 297m)
            throw new ArgumentOutOfRangeException(nameof(cardHeight));
        if (pixelWidth <= 0)
            throw new ArgumentOutOfRangeException(nameof(pixelWidth));
        if (pixelHeight <= 0)
            throw new ArgumentOutOfRangeException(nameof(pixelHeight));

        // Compare cross products before dividing so the limiting dimension is exact.
        if (cardWidth * pixelHeight <= cardHeight * pixelWidth)
        {
            decimal height = cardWidth * pixelHeight / pixelWidth;
            return new VoucherArtworkBounds(0m, (cardHeight - height) / 2m, cardWidth, height);
        }
        decimal width = cardHeight * pixelWidth / pixelHeight;
        return new VoucherArtworkBounds((cardWidth - width) / 2m, 0m, width, cardHeight);
    }
}
