using System.Text;
using Hadramout.Core;
using Hadramout.Infrastructure;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed class VoucherCustomPaperTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "hmk-custom-paper-" + Guid.NewGuid().ToString("N"));
    private static readonly VoucherPreviewTemplate Custom = new(PreviewPaperKind.Custom, false, 40m, 30m, 3m, 3m)
    {
        CustomPaperWidth = 110m, CustomPaperHeight = 100m
    };

    [Theory]
    [InlineData(false, 110, 100, 2, 2)]
    [InlineData(true, 100, 110, 2, 3)]
    public void CustomPaperUsesExactDimensionsAndOrientation(bool landscape, int width, int height, int cols, int rows)
    {
        var layout = (Custom with { Landscape = landscape }).CalculateLayout();
        Assert.Equal(width, layout.PaperWidth);
        Assert.Equal(height, layout.PaperHeight);
        Assert.Equal(cols, layout.Columns);
        Assert.Equal(rows, layout.Rows);
        Assert.Equal(cols * rows, layout.Capacity);
    }

    [Theory]
    [InlineData(9, 100)]
    [InlineData(298, 100)]
    [InlineData(100, 0)]
    [InlineData(100, 298)]
    public void InvalidCustomExtentIsRejected(int width, int height)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            (Custom with { CustomPaperWidth = width, CustomPaperHeight = height }).CalculateLayout());
    }

    [Fact]
    public void MissingAndUnexpectedCustomDimensionsFailClosed()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => (Custom with { CustomPaperHeight = null }).CalculateLayout());
        Assert.Throws<ArgumentException>(() => (Custom with { Paper = PreviewPaperKind.A4 }).CalculateLayout());
        Assert.Throws<ArgumentException>(() => (Custom with { CustomPaperWidth = 40 }).CalculateLayout());
    }

    [Fact]
    public void GeometryAndCompleteDesignRoundTripWithLegacyFormatsUnaffected()
    {
        foreach (var template in new[] { Custom, Custom with
        {
            Design = new VoucherPreviewDesign(null, null, null, null, 1, 12, true)
                { NameWidth = 20m, NameHeight = 5m }
        }, Custom with { Design = new VoucherPreviewDesign(null, null, null, null, 0, 10, false) } })
        {
            byte[] bytes = VoucherPreviewTemplateFormat.Serialize(template);
            Assert.Contains("\"version\":4", Encoding.UTF8.GetString(bytes));
            Assert.True(VoucherPreviewTemplateFormat.TryDeserialize(bytes, out var restored));
            Assert.Equal(template, restored);
        }
        var legacy = new VoucherPreviewTemplate(PreviewPaperKind.A4, false, 40, 30, 3, 3);
        Assert.Contains("\"version\":1", Encoding.UTF8.GetString(VoucherPreviewTemplateFormat.Serialize(legacy)));
    }

    [Theory]
    [InlineData("\"customPaperWidth\":110", "\"customPaperWidth\":null")]
    [InlineData("\"customPaperHeight\":100", "\"customPaperHeight\":298")]
    [InlineData("\"version\":4", "\"version\":1")]
    [InlineData("\"paper\":\"Custom\"", "\"paper\":\"A4\"")]
    [InlineData("\"customPaperHeight\":100", "\"customPaperHeight\":100,\"customPaperHeight\":100")]
    public void InvalidCustomSchemaDoesNotLoad(string from, string to)
    {
        string json = Encoding.UTF8.GetString(VoucherPreviewTemplateFormat.Serialize(Custom));
        Assert.Contains(from, json);
        Assert.False(VoucherPreviewTemplateFormat.TryDeserialize(Encoding.UTF8.GetBytes(json.Replace(from, to)), out var restored));
        Assert.Null(restored);
    }

    [Fact]
    public void SavedArtworkAndCustomPaperSurviveRejectedReplacement()
    {
        var store = new LocalVoucherPreviewTemplateStore(directory, 2);
        byte[] pixels = [0, 0, 255, 255];
        store.SaveDesign(Custom, new(1, 1, pixels));
        Assert.Throws<ArgumentOutOfRangeException>(() => store.Save(Custom with { CustomPaperHeight = 298 }));
        var loaded = store.LoadDesign();
        Assert.Equal(VoucherPreviewTemplateLoadState.Loaded, loaded.State);
        Assert.Equal(Custom, loaded.Template);
        Assert.Equal(pixels, loaded.Artwork!.Pixels);
    }

    public void Dispose()
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }
}
