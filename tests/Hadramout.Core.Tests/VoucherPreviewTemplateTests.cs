using System.Text;
using System.Text.Json;
using Hadramout.Core;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed class VoucherPreviewTemplateTests
{
    [Theory]
    [InlineData(PreviewPaperKind.A4, true)]
    [InlineData(PreviewPaperKind.A5, false)]
    [InlineData(PreviewPaperKind.Thermal58, false)]
    [InlineData(PreviewPaperKind.Thermal80, false)]
    public void GeometryOnlyRoundTripsWithExactFractionalValues(PreviewPaperKind paper, bool landscape)
    {
        var original = new VoucherPreviewTemplate(paper, landscape, 47.125m, 29.75m, 2.25m, 1.125m);
        var bytes = VoucherPreviewTemplateFormat.Serialize(original);
        using var json = JsonDocument.Parse(bytes);
        Assert.Equal(new[] { "cardHeight", "cardWidth", "gap", "landscape", "margin", "paper", "version" },
            json.RootElement.EnumerateObject().Select(field => field.Name).OrderBy(name => name, StringComparer.Ordinal).ToArray());
        Assert.True(VoucherPreviewTemplateFormat.TryDeserialize(bytes, out var restored));
        Assert.NotNull(restored);
        Assert.Equal(original, restored);
        Assert.Equal(original.CalculateLayout(), restored!.CalculateLayout());
    }

    private const string Valid = """{"version":1,"paper":"Thermal58","landscape":false,"cardWidth":48,"cardHeight":30,"margin":3,"gap":3}""";

    [Theory]
    [InlineData("\"version\":1", "\"version\":2")]
    [InlineData("\"version\":1", "\"version\":1,\"version\":1")]
    [InlineData("\"version\":1", "\"sample\":\"synthetic\"")]
    [InlineData(",\"gap\":3", "")]
    [InlineData("\"paper\":\"Thermal58\"", "\"paper\":\"2\"")]
    [InlineData("\"paper\":\"Thermal58\"", "\"paper\":\"thermal58\"")]
    [InlineData("\"landscape\":false", "\"landscape\":true")]
    [InlineData("\"landscape\":false", "\"landscape\":0")]
    [InlineData("\"cardWidth\":48", "\"cardWidth\":58")]
    [InlineData("\"cardWidth\":48", "\"cardWidth\":\"48\"")]
    [InlineData("\"cardWidth\":48", "\"cardWidth\":1e1000")]
    public void RejectsInvalidOrUnexpectedState(string from, string to)
    {
        var bytes = Encoding.UTF8.GetBytes(Valid.Replace(from, to, StringComparison.Ordinal));
        Assert.False(VoucherPreviewTemplateFormat.TryDeserialize(bytes, out var restored));
        Assert.Null(restored);
    }

    [Fact]
    public void MalformedTruncatedAndOversizedInputsDoNotRestore()
    {
        Assert.False(VoucherPreviewTemplateFormat.TryDeserialize(Array.Empty<byte>(), out _));
        Assert.False(VoucherPreviewTemplateFormat.TryDeserialize(Encoding.UTF8.GetBytes(Valid[..^1]), out _));
        Assert.False(VoucherPreviewTemplateFormat.TryDeserialize(Encoding.UTF8.GetBytes(Valid + new string(' ', 1024)), out _));
    }

    [Theory]
    [InlineData("\"paper\"")]
    [InlineData("\"Thermal58\"")]
    public void RejectsUndecodableUtf8NamesAndValues(string token)
    {
        var bytes = Encoding.UTF8.GetBytes(Valid);
        int firstContentByte = Valid.IndexOf(token, StringComparison.Ordinal) + 1;
        bytes[firstContentByte] = 0xff;
        Assert.False(VoucherPreviewTemplateFormat.TryDeserialize(bytes, out var restored));
        Assert.Null(restored);
    }

    [Fact]
    public void RejectsUnpairedEscapedSurrogate()
    {
        var bytes = Encoding.UTF8.GetBytes(Valid.Replace("Thermal58", @"\uD800", StringComparison.Ordinal));
        Assert.False(VoucherPreviewTemplateFormat.TryDeserialize(bytes, out var restored));
        Assert.Null(restored);
    }

    [Fact]
    public void InvalidGeometryCannotBeSerialized()
    {
        var invalid = new VoucherPreviewTemplate(PreviewPaperKind.Thermal58, true, 48, 30, 3, 3);
        Assert.Throws<ArgumentException>(() => VoucherPreviewTemplateFormat.Serialize(invalid));
    }
}
