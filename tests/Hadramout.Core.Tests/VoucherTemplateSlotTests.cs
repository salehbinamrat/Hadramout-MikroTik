using Hadramout.Core;
using Hadramout.Infrastructure;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed class VoucherTemplateSlotTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "hadramout-template-slots-" + Guid.NewGuid().ToString("N"));
    private static readonly VoucherPreviewTemplate Default = new(PreviewPaperKind.A4, false, 48, 30, 3, 3);
    private static readonly VoucherPreviewTemplate Other = new(PreviewPaperKind.A5, true, 40, 20, 2, 1);
    private static VoucherPreviewArtworkPixels Image() => new(1, 1, [0, 0, 255, 255]);

    [Fact]
    public void LegacyDefaultAndExplicitDefaultShareSameFile()
    {
        new LocalVoucherPreviewTemplateStore(directory).Save(Default);
        Assert.Equal(Default, new LocalVoucherPreviewTemplateStore(directory, 0).LoadDesign().Template);
        new LocalVoucherPreviewTemplateStore(directory, 0).SaveDesign(Other, Image());
        var loaded = new LocalVoucherPreviewTemplateStore(directory).LoadDesign();
        Assert.Equal(Other, loaded.Template);
        Assert.Equal(Image().Pixels, loaded.Artwork!.Pixels);
        Assert.Single(Directory.GetFiles(directory));
    }

    [Fact]
    public void SavingAndReplacingOneSlotNeverChangesAnother()
    {
        var original = new LocalVoucherPreviewTemplateStore(directory);
        var first = new LocalVoucherPreviewTemplateStore(directory, 1);
        var last = new LocalVoucherPreviewTemplateStore(directory, 8);
        original.Save(Default);
        first.SaveDesign(Other, Image());
        last.Save(Default);
        Assert.Equal(Default, original.LoadDesign().Template);
        Assert.Equal(Other, first.LoadDesign().Template);
        Assert.Equal(Image().Pixels, first.LoadDesign().Artwork!.Pixels);
        Assert.Null(last.LoadDesign().Artwork);
        first.SaveDesign(Default, null);
        Assert.Equal(Default, first.LoadDesign().Template);
        Assert.Null(first.LoadDesign().Artwork);
        Assert.Equal(Default, original.LoadDesign().Template);
        Assert.Equal(Default, last.LoadDesign().Template);
        Assert.Equal(3, Directory.GetFiles(directory).Length);
    }

    [Fact]
    public void EmptySlotDoesNotCopyDefaultOrCreateAFile()
    {
        new LocalVoucherPreviewTemplateStore(directory).Save(Default);
        Assert.Equal(VoucherPreviewTemplateLoadState.Missing,
            new LocalVoucherPreviewTemplateStore(directory, 2).LoadDesign().State);
        Assert.Single(Directory.GetFiles(directory));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(9)]
    [InlineData(int.MaxValue)]
    public void RejectsOutOfRangeSlotWithoutCreatingDirectory(int slot)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new LocalVoucherPreviewTemplateStore(directory, slot));
        Assert.False(Directory.Exists(directory));
    }

    public void Dispose()
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }
}
