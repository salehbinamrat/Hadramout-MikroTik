namespace Hadramout.Core;

// A field's left/top position and size, all in nominal millimetres relative to its card.
public readonly record struct VoucherFieldBounds(decimal Left, decimal Top, decimal Width, decimal Height);

public static class VoucherFieldPlacement
{
    // Move one physical millimetre in visual card coordinates without resizing.
    // Revalidate the starting rectangle and clamp the result to the card.
    public static VoucherFieldBounds Nudge(decimal cardWidth, decimal cardHeight,
        VoucherFieldBounds bounds, int horizontal, int vertical)
    {
        if (horizontal is < -1 or > 1 || vertical is < -1 or > 1 ||
            Math.Abs(horizontal) + Math.Abs(vertical) != 1)
            throw new ArgumentOutOfRangeException(nameof(horizontal));
        if (cardWidth is < 10m or > 297m || cardHeight is < 10m or > 297m)
            throw new ArgumentOutOfRangeException(nameof(cardWidth));
        if (bounds.Left < 0m || bounds.Left > cardWidth || bounds.Width <= 0m || bounds.Width > cardWidth - bounds.Left)
            throw new ArgumentOutOfRangeException(nameof(bounds));
        _ = Calculate(cardWidth, cardHeight, cardWidth - bounds.Left - bounds.Width,
            bounds.Top, bounds.Width, bounds.Height);
        return bounds with
        {
            Left = Math.Clamp(bounds.Left + horizontal, 0m, cardWidth - bounds.Width),
            Top = Math.Clamp(bounds.Top + vertical, 0m, cardHeight - bounds.Height)
        };
    }

    // Absolute visual position from the left/top in nominal millimetres.
    // Clamp before rounding, and again after rounding to preserve fractional card edges.
    public static VoucherFieldBounds MoveTo(decimal cardWidth, decimal cardHeight,
        VoucherFieldBounds bounds, decimal left, decimal top)
    {
        if (cardWidth is < 10m or > 297m || cardHeight is < 10m or > 297m ||
            bounds.Left < 0m || bounds.Left > cardWidth ||
            bounds.Width <= 0m || bounds.Width > cardWidth - bounds.Left)
            throw new ArgumentOutOfRangeException(nameof(bounds));
        _ = Calculate(cardWidth, cardHeight, cardWidth - bounds.Left - bounds.Width,
            bounds.Top, bounds.Width, bounds.Height);
        decimal maxLeft = cardWidth - bounds.Width, maxTop = cardHeight - bounds.Height;
        return bounds with
        {
            Left = RoundPosition(left, maxLeft),
            Top = RoundPosition(top, maxTop)
        };

        static decimal RoundPosition(decimal value, decimal max) =>
            value <= 0m ? 0m : value >= max ? max :
                Math.Min(max, Math.Round(value, 2, MidpointRounding.AwayFromZero));
    }

    // Call with validated card rectangles. Touching edges alone are not overlap.
    public static bool Overlaps(VoucherFieldBounds first, VoucherFieldBounds second) =>
        first.Left < second.Left + second.Width && second.Left < first.Left + first.Width &&
        first.Top < second.Top + second.Height && second.Top < first.Top + first.Height;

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
