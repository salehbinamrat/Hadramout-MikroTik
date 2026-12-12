using System.Text;
using Hadramout.Core;
using Hadramout.Infrastructure;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed class VoucherFieldAppearanceTests
{
    private static VoucherPreviewTemplate Sample(bool custom = false, bool qr = false) =>
        new(custom ? PreviewPaperKind.Custom : PreviewPaperKind.A4, false, 48, 30, 3, 3)
        {
            CustomPaperWidth = custom ? 120m : null,
            CustomPaperHeight = custom ? 150m : null,
            Design = new VoucherPreviewDesign(null, null, null, null, 1, 12, true)
            {
                NameAppearance = new(16, false, 1),
                PasswordAppearance = new(null, null, 2),
                QrArea = qr ? new VoucherPreviewQrArea(1, 1, 8) : null
            }
        };

    [Fact]
    public void FieldsIndependentlyOverrideOrInherit()
    {
        var design = Sample().Design!;
        Assert.Equal((16, false, (int?)1), design.ResolveAppearance(false));
        Assert.Equal((12, true, (int?)2), design.ResolveAppearance(true));
        var changed = design with { FontSize = 8, Bold = false, PasswordAppearance = null };
        Assert.Equal((16, false, (int?)1), changed.ResolveAppearance(false));
        Assert.Equal((8, false, (int?)null), changed.ResolveAppearance(true));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void VersionSixRoundTripsAllCombinations(bool custom, bool qr)
    {
        var template = Sample(custom, qr);
        byte[] bytes = VoucherPreviewTemplateFormat.Serialize(template);
        Assert.Contains("\"version\":6", Encoding.UTF8.GetString(bytes));
        Assert.True(VoucherPreviewTemplateFormat.TryDeserialize(bytes, out var restored));
        Assert.Equal(template, restored);
    }

    [Theory]
    [InlineData(false, false, 2)]
    [InlineData(false, true, 5)]
    [InlineData(true, false, 4)]
    [InlineData(true, true, 5)]
    public void ResetKeepsPreviousVersion(bool custom, bool qr, int version)
    {
        var template = Sample(custom, qr);
        template = template with { Design = template.Design! with { NameAppearance = null, PasswordAppearance = null } };
        byte[] bytes = VoucherPreviewTemplateFormat.Serialize(template);
        Assert.Contains("\"version\":" + version, Encoding.UTF8.GetString(bytes));
        Assert.True(VoucherPreviewTemplateFormat.TryDeserialize(bytes, out var restored));
        Assert.Equal(template, restored);
    }

    [Theory]
    [InlineData(7, 0)]
    [InlineData(18, 0)]
    [InlineData(8, -1)]
    [InlineData(8, 3)]
    public void RejectsInvalidOverrides(int size, int alignment)
    {
        var template = Sample();
        Assert.Throws<ArgumentOutOfRangeException>(() => VoucherPreviewTemplateFormat.Serialize(
            template with { Design = template.Design! with { PasswordAppearance = new(size, null, alignment) } }));
    }

    [Fact]
    public void RejectsNonCanonicalEmptyObject()
    {
        var template = Sample();
        Assert.Throws<ArgumentException>(() => (template with
        { Design = template.Design! with { NameAppearance = new(null, null, null) } }).CalculateLayout());
    }

    [Theory]
    [InlineData("\"nameFontSize\":16", "\"nameFontSize\":17")]
    [InlineData("\"nameBold\":false", "\"nameBold\":0")]
    [InlineData("\"passwordAlignment\":2", "\"passwordAlignment\":\"2\"")]
    [InlineData("\"qrRight\":null", "\"qrRight\":1")]
    [InlineData("\"nameFontSize\":16", "\"nameFontSize\":16,\"nameFontSize\":16")]
    [InlineData("\"passwordFontSize\":null", "\"unexpected\":null")]
    public void RejectsMalformedVersionSix(string from, string to)
    {
        string json = Encoding.UTF8.GetString(VoucherPreviewTemplateFormat.Serialize(Sample()));
        Assert.Contains(from, json);
        Assert.False(VoucherPreviewTemplateFormat.TryDeserialize(
            Encoding.UTF8.GetBytes(json.Replace(from, to, StringComparison.Ordinal)), out var rejected));
        Assert.Null(rejected);
    }

    [Fact]
    public void ArtworkAndOverridesSurviveIndependentReopen()
    {
        string directory = Path.Combine(Path.GetTempPath(), "hadramout-style-" + Guid.NewGuid().ToString("N"));
        try
        {
            var template = Sample(true, true);
            var store = new LocalVoucherPreviewTemplateStore(directory, 2);
            byte[] pixels = [0, 0, 255, 255];
            store.SaveDesign(template, new(1, 1, pixels));
            var loaded = new LocalVoucherPreviewTemplateStore(directory, 2).LoadDesign();
            Assert.Equal(VoucherPreviewTemplateLoadState.Loaded, loaded.State);
            Assert.Equal(template, loaded.Template);
            Assert.Equal(pixels, loaded.Artwork!.Pixels);
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }
}
