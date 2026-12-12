using System.Text;
using Hadramout.Core;
using Hadramout.Infrastructure;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed class VoucherPreviewQrAreaTests
{
    private static VoucherPreviewTemplate Sample(bool custom = false) =>
        new(custom ? PreviewPaperKind.Custom : PreviewPaperKind.A4, false, 48, 30, 3, 3)
        {
            CustomPaperWidth = custom ? 120m : null,
            CustomPaperHeight = custom ? 150m : null,
            Design = new VoucherPreviewDesign(null, null, null, null, 0, 10, false)
            {
                QrArea = new(1, 2, 8)
            }
        };

    [Fact]
    public void SquareIsRightAnchoredAndBounded()
    {
        var template = Sample();
        Assert.Equal(new VoucherFieldBounds(39, 2, 8, 8),
            template.Design!.QrArea!.CalculateBounds(template.CalculateLayout()));
    }

    [Theory]
    [InlineData(-1, 2, 8)]
    [InlineData(41, 2, 8)]
    [InlineData(1, -1, 8)]
    [InlineData(1, 23, 8)]
    [InlineData(1, 2, 4)]
    [InlineData(1, 2, 31)]
    public void RejectsInvalidSquare(int right, int top, int size)
    {
        var template = Sample();
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            (template with { Design = template.Design! with { QrArea = new(right, top, size) } }).CalculateLayout());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void VersionFiveRetainsSquareAndAllOtherDesignFields(bool custom)
    {
        var template = Sample(custom);
        template = template with { Design = template.Design! with { NameWidth = 24, PasswordHeight = 6 } };
        byte[] data = VoucherPreviewTemplateFormat.Serialize(template);
        Assert.Contains("\"version\":5", Encoding.UTF8.GetString(data));
        Assert.True(VoucherPreviewTemplateFormat.TryDeserialize(data, out var restored));
        Assert.Equal(template, restored);
    }

    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 4)]
    public void DisabledQrRetainsPreviousFormat(bool custom, int version)
    {
        var template = Sample(custom);
        template = template with { Design = template.Design! with { QrArea = null } };
        byte[] data = VoucherPreviewTemplateFormat.Serialize(template);
        Assert.Contains("\"version\":" + version, Encoding.UTF8.GetString(data));
        Assert.True(VoucherPreviewTemplateFormat.TryDeserialize(data, out var restored));
        Assert.Equal(template, restored);
    }

    [Theory]
    [InlineData("\"qrSize\":8", "\"qrSize\":4")]
    [InlineData("\"qrSize\":8", "\"qrSize\":\"8\"")]
    [InlineData("\"qrRight\":1", "\"qrRight\":1,\"qrRight\":1")]
    [InlineData("\"qrTop\":2", "\"qrTop\":null")]
    public void RejectsMalformedSquare(string from, string to)
    {
        string json = Encoding.UTF8.GetString(VoucherPreviewTemplateFormat.Serialize(Sample()));
        Assert.Contains(from, json);
        Assert.False(VoucherPreviewTemplateFormat.TryDeserialize(
            Encoding.UTF8.GetBytes(json.Replace(from, to, StringComparison.Ordinal)), out var result));
        Assert.Null(result);
    }

    [Fact]
    public void ArtworkRoundTripAndInvalidSavePreservePreviousDesign()
    {
        string directory = Path.Combine(Path.GetTempPath(), "hadramout-qr-area-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new LocalVoucherPreviewTemplateStore(directory, 1);
            var template = Sample(true);
            byte[] pixels = [0, 0, 255, 255];
            store.SaveDesign(template, new(1, 1, pixels));
            var bad = template with { Design = template.Design! with { QrArea = new(0, 0, 31) } };
            Assert.Throws<ArgumentOutOfRangeException>(() => store.SaveDesign(bad, new(1, 1, pixels)));
            var read = store.LoadDesign();
            Assert.Equal(VoucherPreviewTemplateLoadState.Loaded, read.State);
            Assert.Equal(template, read.Template);
            Assert.Equal(pixels, read.Artwork!.Pixels);
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }
}
