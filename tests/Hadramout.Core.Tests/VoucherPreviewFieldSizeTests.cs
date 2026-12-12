using System.Text;
using Hadramout.Core;
using Hadramout.Infrastructure;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed class VoucherPreviewFieldSizeTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "hadramout-field-size-" + Guid.NewGuid().ToString("N"));
    private static readonly VoucherPreviewTemplate Geometry = new(PreviewPaperKind.A4, false, 48m, 30m, 3m, 3m);
    private static readonly VoucherPreviewDesign Default = new(null, null, null, null, 0, 10, false);
    private static readonly VoucherPreviewDesign Sized = Default with
    {
        NameWidth = 24m, NameHeight = 6m, PasswordWidth = 20m, PasswordHeight = 5m
    };

    [Fact]
    public void IndependentDimensionsRoundTripAndRemainWithinCard()
    {
        var template = Geometry with { Design = Sized };
        byte[] bytes = VoucherPreviewTemplateFormat.Serialize(template);
        Assert.Contains("\"version\":3", Encoding.UTF8.GetString(bytes));
        Assert.True(VoucherPreviewTemplateFormat.TryDeserialize(bytes, out var restored));
        Assert.Equal(template, restored);
        var bounds = Sized.CalculateBounds(template.CalculateLayout());
        Assert.Equal(new VoucherFieldBounds(18m, 3.75m, 24m, 6m), bounds.Name);
        Assert.Equal(new VoucherFieldBounds(22m, 15m, 20m, 5m), bounds.Password);
    }

    [Fact]
    public void LegacyAndAutomaticSizesKeepExistingFormatAndGeometry()
    {
        var template = Geometry with { Design = Default };
        byte[] bytes = VoucherPreviewTemplateFormat.Serialize(template);
        Assert.Contains("\"version\":2", Encoding.UTF8.GetString(bytes));
        Assert.True(VoucherPreviewTemplateFormat.TryDeserialize(bytes, out var restored));
        Assert.Equal(template, restored);
        Assert.Equal(new VoucherFieldBounds(12m, 3.75m, 30m, 7.5m),
            restored!.Design!.CalculateBounds(restored.CalculateLayout()).Name);
    }

    [Fact]
    public void AutomaticOffsetsAdaptToFullCardSizedField()
    {
        var design = Default with { NameWidth = 48m, NameHeight = 30m };
        Assert.Equal(new VoucherFieldBounds(0, 0, 48, 30), design.CalculateBounds(Geometry.CalculateLayout()).Name);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(49)]
    public void InvalidDimensionsAreRejectedWithoutReplacingSavedTemplate(int width)
    {
        var store = new LocalVoucherPreviewTemplateStore(directory);
        var valid = Geometry with { Design = Sized };
        store.Save(valid);
        Assert.Throws<ArgumentOutOfRangeException>(() => store.Save(Geometry with { Design = Sized with { NameWidth = width } }));
        Assert.Equal(valid, store.Load().Template);
    }

    [Theory]
    [InlineData("\"nameWidth\":24", "\"nameWidth\":0")]
    [InlineData("\"nameHeight\":6", "\"nameHeight\":31")]
    [InlineData("\"passwordWidth\":20", "\"passwordWidth\":\"20\"")]
    [InlineData("\"passwordHeight\":5", "\"passwordHeight\":5,\"passwordHeight\":5")]
    public void InvalidV3FieldsDoNotDeserialize(string from, string to)
    {
        string json = Encoding.UTF8.GetString(VoucherPreviewTemplateFormat.Serialize(Geometry with { Design = Sized }));
        Assert.Contains(from, json, StringComparison.Ordinal);
        Assert.False(VoucherPreviewTemplateFormat.TryDeserialize(Encoding.UTF8.GetBytes(json.Replace(from, to, StringComparison.Ordinal)), out var rejected));
        Assert.Null(rejected);
    }

    [Theory]
    [InlineData(1, 0, 13, 4)]
    [InlineData(-1, 0, 11, 4)]
    [InlineData(0, 1, 12, 5)]
    [InlineData(0, -1, 12, 3)]
    public void NudgeMovesExactlyOneMillimetreWithoutResizing(int x, int y, int left, int top)
    {
        Assert.Equal(new VoucherFieldBounds(left, top, 30, 7),
            VoucherFieldPlacement.Nudge(48, 30, new(12, 4, 30, 7), x, y));
    }

    [Fact]
    public void NudgeClampsAtEdgesAndRejectsInvalidDirectionAndRectangle()
    {
        var corner = new VoucherFieldBounds(0, 0, 30, 7);
        Assert.Equal(corner, VoucherFieldPlacement.Nudge(48, 30, corner, -1, 0));
        Assert.Equal(corner, VoucherFieldPlacement.Nudge(48, 30, corner, 0, -1));
        var opposite = new VoucherFieldBounds(18, 23, 30, 7);
        Assert.Equal(opposite, VoucherFieldPlacement.Nudge(48, 30, opposite, 1, 0));
        Assert.Equal(opposite, VoucherFieldPlacement.Nudge(48, 30, opposite, 0, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => VoucherFieldPlacement.Nudge(48, 30, corner, 1, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => VoucherFieldPlacement.Nudge(48, 30, corner with { Left = 19 }, 1, 0));
    }

    [Fact]
    public void ArtworkEnvelopeRetainsCustomSizesAndPixels()
    {
        var store = new LocalVoucherPreviewTemplateStore(directory, 2);
        var template = Geometry with { Design = Sized };
        byte[] pixels = [0, 0, 255, 255];
        store.SaveDesign(template, new(1, 1, pixels));
        var loaded = store.LoadDesign();
        Assert.Equal(VoucherPreviewTemplateLoadState.Loaded, loaded.State);
        Assert.Equal(template, loaded.Template);
        Assert.Equal(pixels, loaded.Artwork!.Pixels);
    }

    public void Dispose()
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }
}
