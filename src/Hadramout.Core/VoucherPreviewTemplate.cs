using System.Text.Json;

namespace Hadramout.Core;

// Reusable preview geometry and optional appearance. No sample text, account, secret, asset or printer.
public sealed record VoucherPreviewTemplate(PreviewPaperKind Paper, bool Landscape,
    decimal CardWidth, decimal CardHeight, decimal Margin, decimal Gap)
{
    public VoucherPreviewDesign? Design { get; init; }
    public decimal? CustomPaperWidth { get; init; }
    public decimal? CustomPaperHeight { get; init; }

    public VoucherPaperLayout CalculateLayout()
    {
        var layout = VoucherPaperLayout.Calculate(Paper, Landscape, CardWidth, CardHeight, Margin, Gap,
            CustomPaperWidth, CustomPaperHeight);
        if (Design is not null) _ = Design.CalculateBounds(layout);
        return layout;
    }
}

// No sample text, account data, asset paths or printer settings are accepted.
public sealed record VoucherPreviewDesign(decimal? NameRight, decimal? NameTop,
    decimal? PasswordRight, decimal? PasswordTop, int Palette, int FontSize, bool Bold)
{
    public decimal? NameWidth { get; init; }
    public decimal? NameHeight { get; init; }
    public decimal? PasswordWidth { get; init; }
    public decimal? PasswordHeight { get; init; }

    public VoucherPreviewQrArea? QrArea { get; init; }
    public VoucherFieldAppearance? NameAppearance { get; init; }
    public VoucherFieldAppearance? PasswordAppearance { get; init; }
    public bool HasFieldAppearance => NameAppearance is not null || PasswordAppearance is not null;

    public (int Size, bool Bold, int? Alignment) ResolveAppearance(bool password)
    {
        var field = password ? PasswordAppearance : NameAppearance;
        field?.Validate();
        return (field?.Size ?? FontSize, field?.Bold ?? Bold, field?.Alignment);
    }

    public bool HasCustomSizes => NameWidth.HasValue || NameHeight.HasValue ||
        PasswordWidth.HasValue || PasswordHeight.HasValue;

    public (VoucherFieldBounds Name, VoucherFieldBounds Password) CalculateBounds(VoucherPaperLayout layout)
    {
        if (Palette is < 0 or > 2 || FontSize is not (8 or 10 or 12))
            throw new ArgumentOutOfRangeException(nameof(Palette), "Unsupported preview appearance.");
        if (QrArea is { } qr) _ = qr.CalculateBounds(layout);
        NameAppearance?.Validate();
        PasswordAppearance?.Validate();
        return (Field(NameRight, NameTop, NameWidth, NameHeight, layout.CardHeight / 8m),
                Field(PasswordRight, PasswordTop, PasswordWidth, PasswordHeight, layout.CardHeight / 2m));

        VoucherFieldBounds Field(decimal? right, decimal? top, decimal? width, decimal? height, decimal autoTop)
        {
            decimal w = width ?? layout.CardWidth * 5m / 8m;
            decimal h = height ?? layout.CardHeight / 4m;
            if (w < 1m || h < 1m || w > layout.CardWidth || h > layout.CardHeight)
                throw new ArgumentOutOfRangeException(nameof(width), "Field size exceeds card bounds.");
            return VoucherFieldPlacement.Calculate(layout.CardWidth, layout.CardHeight,
                right ?? Math.Min(layout.CardWidth / 8m, layout.CardWidth - w),
                top ?? Math.Min(autoTop, layout.CardHeight - h), w, h);
        }
    }
}

// Nullable overrides inherit the shared font/weight/alignment. No external font paths.
public sealed record VoucherFieldAppearance(int? Size, bool? Bold, int? Alignment)
{
    public void Validate()
    {
        if (Size is null && Bold is null && Alignment is null)
            throw new ArgumentException("Empty field appearance is not canonical.");
        if (Size.HasValue && Size is not (8 or 10 or 12 or 14 or 16))
            throw new ArgumentOutOfRangeException(nameof(Size));
        // 0 = left, 1 = center, 2 = right (WPF TextAlignment values mapped explicitly).
        if (Alignment.HasValue && Alignment is not (0 or 1 or 2))
            throw new ArgumentOutOfRangeException(nameof(Alignment));
    }
}

// Geometry only; no encoder, payload, URL or credentials.
public sealed record VoucherPreviewQrArea(decimal Right, decimal Top, decimal Size)
{
    public VoucherFieldBounds CalculateBounds(VoucherPaperLayout layout)
    {
        if (Size < 5m) throw new ArgumentOutOfRangeException(nameof(Size), "QR area must be at least 5 mm.");
        return VoucherFieldPlacement.Calculate(layout.CardWidth, layout.CardHeight, Right, Top, Size, Size);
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
        if (template.Design is { } qrDesign && (qrDesign.QrArea is not null || qrDesign.HasFieldAppearance))
        {
            var qr = qrDesign.QrArea;
            bool appearance = qrDesign.HasFieldAppearance;
            var fields = new Dictionary<string, object?>
            {
                ["version"] = appearance ? 6 : 5, ["paper"] = template.Paper.ToString(), ["landscape"] = template.Landscape,
                ["cardWidth"] = template.CardWidth, ["cardHeight"] = template.CardHeight,
                ["margin"] = template.Margin, ["gap"] = template.Gap,
                ["nameRight"] = qrDesign.NameRight, ["nameTop"] = qrDesign.NameTop,
                ["passwordRight"] = qrDesign.PasswordRight, ["passwordTop"] = qrDesign.PasswordTop,
                ["palette"] = qrDesign.Palette, ["fontSize"] = qrDesign.FontSize, ["bold"] = qrDesign.Bold,
                ["nameWidth"] = qrDesign.NameWidth, ["nameHeight"] = qrDesign.NameHeight,
                ["passwordWidth"] = qrDesign.PasswordWidth, ["passwordHeight"] = qrDesign.PasswordHeight,
                ["qrRight"] = qr?.Right, ["qrTop"] = qr?.Top, ["qrSize"] = qr?.Size
            };
            if (appearance)
            {
                fields["nameFontSize"] = qrDesign.NameAppearance?.Size;
                fields["nameBold"] = qrDesign.NameAppearance?.Bold;
                fields["nameAlignment"] = qrDesign.NameAppearance?.Alignment;
                fields["passwordFontSize"] = qrDesign.PasswordAppearance?.Size;
                fields["passwordBold"] = qrDesign.PasswordAppearance?.Bold;
                fields["passwordAlignment"] = qrDesign.PasswordAppearance?.Alignment;
            }
            if (template.Paper == PreviewPaperKind.Custom)
            {
                fields["customPaperWidth"] = template.CustomPaperWidth;
                fields["customPaperHeight"] = template.CustomPaperHeight;
            }
            byte[] encoded = JsonSerializer.SerializeToUtf8Bytes(fields);
            if (encoded.Length > MaxEncodedBytes) throw new ArgumentException("Template exceeds size limit.", nameof(template));
            return encoded;
        }
        if (template.Paper == PreviewPaperKind.Custom)
        {
            // v4 is reserved for custom paper, retaining all existing design fields if present.
            var fields = new Dictionary<string, object?>
            {
                ["version"] = 4, ["paper"] = template.Paper.ToString(), ["landscape"] = template.Landscape,
                ["cardWidth"] = template.CardWidth, ["cardHeight"] = template.CardHeight,
                ["margin"] = template.Margin, ["gap"] = template.Gap,
                ["customPaperWidth"] = template.CustomPaperWidth, ["customPaperHeight"] = template.CustomPaperHeight
            };
            if (template.Design is { } custom)
            {
                fields["nameRight"] = custom.NameRight; fields["nameTop"] = custom.NameTop;
                fields["passwordRight"] = custom.PasswordRight; fields["passwordTop"] = custom.PasswordTop;
                fields["palette"] = custom.Palette; fields["fontSize"] = custom.FontSize; fields["bold"] = custom.Bold;
                fields["nameWidth"] = custom.NameWidth; fields["nameHeight"] = custom.NameHeight;
                fields["passwordWidth"] = custom.PasswordWidth; fields["passwordHeight"] = custom.PasswordHeight;
            }
            byte[] encoded = JsonSerializer.SerializeToUtf8Bytes(fields);
            if (encoded.Length > MaxEncodedBytes) throw new ArgumentException("Template exceeds size limit.", nameof(template));
            return encoded;
        }
        if (template.Design is { HasCustomSizes: true } sized)
        {
            byte[] encoded = JsonSerializer.SerializeToUtf8Bytes(new
            {
                version = 3, paper = template.Paper.ToString(), landscape = template.Landscape,
                cardWidth = template.CardWidth, cardHeight = template.CardHeight,
                margin = template.Margin, gap = template.Gap,
                nameRight = sized.NameRight, nameTop = sized.NameTop,
                passwordRight = sized.PasswordRight, passwordTop = sized.PasswordTop,
                palette = sized.Palette, fontSize = sized.FontSize, bold = sized.Bold,
                nameWidth = sized.NameWidth, nameHeight = sized.NameHeight,
                passwordWidth = sized.PasswordWidth, passwordHeight = sized.PasswordHeight
            });
            if (encoded.Length > MaxEncodedBytes) throw new ArgumentException("Template exceeds size limit.", nameof(template));
            return encoded;
        }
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
                !version.TryGetInt32(out int formatVersion) || formatVersion is not (1 or 2 or 3 or 4 or 5 or 6) ||
                (formatVersion == 6 ? fields.Count is not (27 or 29) : formatVersion == 5 ? fields.Count is not (21 or 23) : formatVersion == 4 ? fields.Count is not (9 or 20) :
                    fields.Count != (formatVersion == 1 ? 7 : formatVersion == 2 ? 14 : 18)) ||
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
            bool customPaper = paperKind == PreviewPaperKind.Custom;
            if (formatVersion is 5 or 6)
            {
                int expected = (customPaper ? 23 : 21) + (formatVersion == 6 ? 6 : 0);
                if (fields.Count != expected) return false;
            }
            else if ((formatVersion == 4) != customPaper) return false;
            if (customPaper)
            {
                if (!ReadNumber(fields, "customPaperWidth", out var cw) ||
                    !ReadNumber(fields, "customPaperHeight", out var ch)) return false;
                candidate = candidate with { CustomPaperWidth = cw, CustomPaperHeight = ch };
            }
            if (formatVersion is 2 or 3 or 5 or 6 || (formatVersion == 4 && fields.Count == 20))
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
                var design = new VoucherPreviewDesign(nameRight, nameTop, passwordRight, passwordTop,
                    paletteIndex, fontSize, bold.GetBoolean());
                if (formatVersion is 3 or 4 or 5 or 6)
                {
                    if (!ReadOptionalNumber(fields, "nameWidth", out var nw) ||
                        !ReadOptionalNumber(fields, "nameHeight", out var nh) ||
                        !ReadOptionalNumber(fields, "passwordWidth", out var pw) ||
                        !ReadOptionalNumber(fields, "passwordHeight", out var ph)) return false;
                    design = design with { NameWidth = nw, NameHeight = nh, PasswordWidth = pw, PasswordHeight = ph };
                    if (formatVersion == 3 && !design.HasCustomSizes) return false;
                }
                if (formatVersion == 5)
                {
                    if (!ReadNumber(fields, "qrRight", out var qrRight) ||
                        !ReadNumber(fields, "qrTop", out var qrTop) ||
                        !ReadNumber(fields, "qrSize", out var qrSize)) return false;
                    design = design with { QrArea = new(qrRight, qrTop, qrSize) };
                }
                if (formatVersion == 6)
                {
                    if (!ReadOptionalNumber(fields, "qrRight", out var right) ||
                        !ReadOptionalNumber(fields, "qrTop", out var top) ||
                        !ReadOptionalNumber(fields, "qrSize", out var size)) return false;
                    if (right.HasValue || top.HasValue || size.HasValue)
                    {
                        if (right is not decimal r || top is not decimal t || size is not decimal s) return false;
                        design = design with { QrArea = new(r, t, s) };
                    }
                    if (!ReadAppearance(fields, "name", out var nameAppearance) ||
                        !ReadAppearance(fields, "password", out var passwordAppearance) ||
                        (nameAppearance is null && passwordAppearance is null)) return false;
                    design = design with { NameAppearance = nameAppearance, PasswordAppearance = passwordAppearance };
                }
                candidate = candidate with { Design = design };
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

    private static bool ReadAppearance(Dictionary<string, JsonElement> fields, string prefix, out VoucherFieldAppearance? appearance)
    {
        appearance = null;
        if (!ReadNullableInt(fields, prefix + "FontSize", out int? size) ||
            !ReadNullableInt(fields, prefix + "Alignment", out int? alignment) ||
            !fields.TryGetValue(prefix + "Bold", out var bold) ||
            bold.ValueKind is not (JsonValueKind.Null or JsonValueKind.True or JsonValueKind.False)) return false;
        bool? weight = bold.ValueKind == JsonValueKind.Null ? null : bold.GetBoolean();
        if (size.HasValue || weight.HasValue || alignment.HasValue)
            appearance = new(size, weight, alignment);
        return true;
    }

    private static bool ReadNullableInt(Dictionary<string, JsonElement> fields, string name, out int? value)
    {
        value = null;
        if (!fields.TryGetValue(name, out var field)) return false;
        if (field.ValueKind == JsonValueKind.Null) return true;
        if (field.ValueKind != JsonValueKind.Number || !field.TryGetInt32(out int parsed)) return false;
        value = parsed;
        return true;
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
