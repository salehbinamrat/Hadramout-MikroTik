using System.Text.Json;

namespace Hadramout.Core;

// Reusable geometry only. A preview sample, account, secret, asset or printer never belongs here.
public sealed record VoucherPreviewTemplate(PreviewPaperKind Paper, bool Landscape,
    decimal CardWidth, decimal CardHeight, decimal Margin, decimal Gap)
{
    public VoucherPaperLayout CalculateLayout() =>
        VoucherPaperLayout.Calculate(Paper, Landscape, CardWidth, CardHeight, Margin, Gap);
}

public static class VoucherPreviewTemplateFormat
{
    private const int Version = 1;
    public const int MaxEncodedBytes = 1024;

    public static byte[] Serialize(VoucherPreviewTemplate template)
    {
        ArgumentNullException.ThrowIfNull(template);
        _ = template.CalculateLayout();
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

            if (fields.Count != 7 ||
                !fields.TryGetValue("version", out var version) || version.ValueKind != JsonValueKind.Number ||
                !version.TryGetInt32(out int formatVersion) || formatVersion != Version ||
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
            _ = candidate.CalculateLayout();
            template = candidate;
            return true;
        }
        catch (JsonException) { return false; }
        // String token decoding can fail after JsonDocument.Parse, e.g. with invalid Unicode.
        catch (InvalidOperationException) { return false; }
        catch (ArgumentException) { return false; }
    }

    private static bool ReadNumber(Dictionary<string, JsonElement> fields, string name, out decimal value)
    {
        value = 0m;
        return fields.TryGetValue(name, out var field) && field.ValueKind == JsonValueKind.Number &&
            field.TryGetDecimal(out value);
    }
}
