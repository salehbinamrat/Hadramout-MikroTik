namespace Hadramout.Core;

// A field's left/top position and size, all in nominal millimetres relative to its card.
public readonly record struct VoucherFieldBounds(decimal Left, decimal Top, decimal Width, decimal Height);

public static class VoucherFieldPlacement
{
    // Right-relative coordinates suit RTL placement. Convert only after validating
    // the entire rectangle, without adding untrusted decimal values together.
    public static VoucherFieldBounds Calculate(decimal cardWidth, decimal cardHeight,
        decimal rightInset, decimal topInset, decimal width, decimal height)
    {
        if (cardWidth is < 10m or > 297m)
            throw new ArgumentOutOfRangeException(nameof(cardWidth));
        if (cardHeight is < 10m or > 297m)
            throw new ArgumentOutOfRangeException(nameof(cardHeight));
        if (width <= 0m || width > cardWidth)
            throw new ArgumentOutOfRangeException(nameof(width));
        if (height <= 0m || height > cardHeight)
            throw new ArgumentOutOfRangeException(nameof(height));

        var maxRightInset = cardWidth - width;
        if (rightInset < 0m || rightInset > maxRightInset)
            throw new ArgumentOutOfRangeException(nameof(rightInset));
        if (topInset < 0m || topInset > cardHeight - height)
            throw new ArgumentOutOfRangeException(nameof(topInset));

        return new VoucherFieldBounds(maxRightInset - rightInset, topInset, width, height);
    }
}
