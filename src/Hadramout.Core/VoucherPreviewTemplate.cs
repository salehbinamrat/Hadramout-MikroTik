using System.Text.Json;

namespace Hadramout.Core;

// Reusable preview geometry and optional appearance. No sample text, account, secret, asset or printer.
public sealed record VoucherPreviewTemplate(PreviewPaperKind Paper, bool Landscape,
    decimal CardWidth, decimal CardHeight, decimal Margin, decimal Gap)
{
    public VoucherPreviewDesign? Design { get; init; }

    public VoucherPaperLayout CalculateLayout()
    {
        var layout = VoucherPaperLayout.Calculate(Paper, Landscape, CardWidth, CardHeight, Margin, Gap);
        if (Design is not null) _ = Design.CalculateBounds(layout);
        return layout;
    }
}

// No sample text, account data, asset paths or printer settings are accepted.
public sealed record VoucherPreviewDesign(decimal? NameRight, decimal? NameTop,
    decimal? PasswordRight, decimal? PasswordTop, int Palette, int FontSize, bool Bold)
{
    public (VoucherFieldBounds Name, VoucherFieldBounds Password) CalculateBounds(VoucherPaperLayout layout)
    {
        if (Palette is < 0 or > 2 || FontSize is not (8 or 10 or 12))
            throw new ArgumentOutOfRangeException(nameof(Palette), "Unsupported preview appearance.");
        decimal width = layout.CardWidth * 5m / 8m;
        decimal height = layout.CardHeight / 4m;
        decimal right = layout.CardWidth / 8m;
        return (VoucherFieldPlacement.Calculate(layout.CardWidth, layout.CardHeight,
                    NameRight ?? right, NameTop ?? layout.CardHeight / 8m, width, height),
                VoucherFieldPlacement.Calculate(layout.CardWidth, layout.CardHeight,
                    PasswordRight ?? right, PasswordTop ?? layout.CardHeight / 2m, width, height));
    }
}

public static class VoucherPreviewTemplateFormat
{
    private const int Version = 1;
    public const int MaxEncodedBytes = 1024;

    public static byte[] Serialize(VoucherPreviewTemplate template)
    {
        ArgumentNullException.ThrowIfNull(template);
        _ = template.CalculateLayout();
        if (template.Design is { } design)
            return JsonSerializer.SerializeToUtf8Bytes(new
            {
                version = 2, paper = template.Paper.ToString(), landscape = template.Landscape,
                cardWidth = template.CardWidth, cardHeight = template.CardHeight,
                margin = template.Margin, gap = template.Gap,
                nameRight = design.NameRight, nameTop = design.NameTop,
                passwordRight = design.PasswordRight, passwordTop = design.PasswordTop,
                palette = design.Palette, fontSize = design.FontSize, bold = design.Bold
            });
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = Version, paper = template.Paper.ToString(), landscape = template.Landscape,
            cardWidth = template.CardWidth, cardHeight = template.CardHeight,
            margin = template.Margin, gap = template.Gap
        });
    }

    public static bool TryDeserialize(ReadOnlyMemory<byte> bytes, out VoucherPreviewTemplate? template)
    {
        template = null;
        if (bytes.IsEmpty || bytes.Length > MaxEncodedBytes)
            return false;

        try
        {
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 2 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;
            var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var property in root.EnumerateObject())
                if (!fields.TryAdd(property.Name, property.Value))
                    return false;

            if (!fields.TryGetValue("version", out var version) || version.ValueKind != JsonValueKind.Number ||
                !version.TryGetInt32(out int formatVersion) || formatVersion is not (1 or 2) ||
                fields.Count != (formatVersion == 1 ? 7 : 14) ||
                !fields.TryGetValue("paper", out var paper) || paper.ValueKind != JsonValueKind.String ||
                !fields.TryGetValue("landscape", out var landscape) ||
                landscape.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                !ReadNumber(fields, "cardWidth", out decimal width) ||
                !ReadNumber(fields, "cardHeight", out decimal height) ||
                !ReadNumber(fields, "margin", out decimal margin) ||
                !ReadNumber(fields, "gap", out decimal gap))
                return false;

            var paperName = paper.GetString();
            if (!Enum.TryParse<PreviewPaperKind>(paperName, out var paperKind) ||
                !Enum.IsDefined(paperKind) || !string.Equals(paperName, paperKind.ToString(), StringComparison.Ordinal))
                return false;
            var candidate = new VoucherPreviewTemplate(paperKind, landscape.GetBoolean(), width, height, margin, gap);
            if (formatVersion == 2)
            {
                if (!ReadOptionalNumber(fields, "nameRight", out var nameRight) ||
                    !ReadOptionalNumber(fields, "nameTop", out var nameTop) ||
                    !ReadOptionalNumber(fields, "passwordRight", out var passwordRight) ||
                    !ReadOptionalNumber(fields, "passwordTop", out var passwordTop) ||
                    !fields.TryGetValue("palette", out var palette) || palette.ValueKind != JsonValueKind.Number ||
                    !palette.TryGetInt32(out int paletteIndex) ||
                    !fields.TryGetValue("fontSize", out var font) || font.ValueKind != JsonValueKind.Number ||
                    !font.TryGetInt32(out int fontSize) ||
                    !fields.TryGetValue("bold", out var bold) ||
                    bold.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    return false;
                candidate = candidate with { Design = new(nameRight, nameTop, passwordRight, passwordTop,
                    paletteIndex, fontSize, bold.GetBoolean()) };
            }
            _ = candidate.CalculateLayout();
            template = candidate;
            return true;
        }
        catch (JsonException) { return false; }
        // String token decoding can fail after JsonDocument.Parse, e.g. with invalid Unicode.
        catch (InvalidOperationException) { return false; }
        catch (ArgumentException) { return false; }
    }

    private static bool ReadOptionalNumber(Dictionary<string, JsonElement> fields, string name, out decimal? value)
    {
        value = null;
        if (!fields.TryGetValue(name, out var field)) return false;
        if (field.ValueKind == JsonValueKind.Null) return true;
        if (field.ValueKind != JsonValueKind.Number || !field.TryGetDecimal(out decimal parsed)) return false;
        value = parsed;
        return true;
    }

    private static bool ReadNumber(Dictionary<string, JsonElement> fields, string name, out decimal value)
    {
        value = 0m;
        return fields.TryGetValue(name, out var field) && field.ValueKind == JsonValueKind.Number &&
            field.TryGetDecimal(out value);
    }
}
