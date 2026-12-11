using Hadramout.Core;
using Hadramout.Infrastructure;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed class VoucherArtworkPresetTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "hadramout-artwork-preset-" + Guid.NewGuid().ToString("N"));
    private static readonly VoucherPreviewTemplate Template = new(PreviewPaperKind.A4, false, 48, 30, 3, 3)
    {
        Design = new VoucherPreviewDesign(null, 6m, 9m, 17m, 1, 12, true)
    };
    private static VoucherPreviewArtworkPixels Sample() => new(2, 1, [0, 0, 255, 255, 255, 0, 0, 255]);

    [Fact]
    public void ReopenPreservesGeometryAndIndependentPixels()
    {
        var store = new LocalVoucherPreviewTemplateStore(directory);
        var sample = Sample();
        store.SaveDesign(Template, sample);
        var loaded = new LocalVoucherPreviewTemplateStore(directory).LoadDesign();
        Assert.Equal(VoucherPreviewTemplateLoadState.Loaded, loaded.State);
        Assert.Equal(Template, loaded.Template);
        Assert.NotNull(loaded.Artwork);
        Assert.Equal(2, loaded.Artwork!.Width);
        Assert.Equal(1, loaded.Artwork.Height);
        Assert.Equal(sample.Pixels, loaded.Artwork.Pixels);
        Assert.Single(Directory.GetFiles(directory));
    }

    [Fact]
    public void ReadsLegacyFormatsAndExplicitRemovalRestoresGeometryOnly()
    {
        var store = new LocalVoucherPreviewTemplateStore(directory);
        foreach (var template in new[] { Template with { Design = null }, Template })
        {
            store.Save(template);
            var loaded = store.LoadDesign();
            Assert.Equal(VoucherPreviewTemplateLoadState.Loaded, loaded.State);
            Assert.Equal(template, loaded.Template);
            Assert.Null(loaded.Artwork);
        }
        store.SaveDesign(Template, Sample());
        store.SaveDesign(Template, null);
        Assert.Equal(Template, store.Load().Template);
        Assert.Null(store.LoadDesign().Artwork);
    }

    [Theory]
    [InlineData(0, 1, 0)]
    [InlineData(2049, 1, 8196)]
    [InlineData(2, 1, 7)]
    public void InvalidArtworkDoesNotReplacePriorDesign(int width, int height, int byteCount)
    {
        var store = new LocalVoucherPreviewTemplateStore(directory);
        store.SaveDesign(Template, Sample());
        Assert.Throws<ArgumentException>(() => store.SaveDesign(Template, new(width, height, new byte[byteCount])));
        Assert.Equal(Sample().Pixels, store.LoadDesign().Artwork!.Pixels);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(8)]
    [InlineData(16)]
    [InlineData(-1)]
    public void CorruptedEnvelopeIsRejectedWithoutPartialGeometry(int index)
    {
        var store = new LocalVoucherPreviewTemplateStore(directory);
        store.SaveDesign(Template, Sample());
        string path = Assert.Single(Directory.GetFiles(directory));
        var bytes = File.ReadAllBytes(path);
        bytes[index < 0 ? bytes.Length - 1 : index] ^= 1;
        File.WriteAllBytes(path, bytes);
        var loaded = store.LoadDesign();
        Assert.Equal(VoucherPreviewTemplateLoadState.Invalid, loaded.State);
        Assert.Null(loaded.Template);
        Assert.Null(loaded.Artwork);
        Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    [Fact]
    public void OversizedFileIsRejectedAndMissingDirectoryIsNotCreated()
    {
        var store = new LocalVoucherPreviewTemplateStore(directory);
        Assert.Equal(VoucherPreviewTemplateLoadState.Missing, store.LoadDesign().State);
        Assert.False(Directory.Exists(directory));
        store.SaveDesign(Template, Sample());
        string path = Assert.Single(Directory.GetFiles(directory));
        using (var output = File.OpenWrite(path))
            output.SetLength(LocalVoucherPreviewTemplateStore.MaxDesignBytes + 1L);
        Assert.Equal(VoucherPreviewTemplateLoadState.Invalid, store.LoadDesign().State);
    }

    public void Dispose()
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }
}
