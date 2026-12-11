using Hadramout.Core;
using Hadramout.Infrastructure;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed class LocalVoucherPreviewTemplateStoreTests : IDisposable
{
    private readonly string workspace = Path.Combine(Path.GetTempPath(), "hadramout-preview-" + Guid.NewGuid().ToString("N"));
    private static readonly VoucherPreviewTemplate A4 = new(PreviewPaperKind.A4, false, 50.25m, 30m, 3m, 2m);
    private static readonly VoucherPreviewTemplate Roll = new(PreviewPaperKind.Thermal80, false, 55m, 22.5m, 2m, 1m);

    [Fact]
    public void MissingDirectoryIsNotCreatedWhenReading()
    {
        var result = new LocalVoucherPreviewTemplateStore(workspace).Load();
        Assert.Equal(VoucherPreviewTemplateLoadState.Missing, result.State);
        Assert.Null(result.Template);
        Assert.False(Directory.Exists(workspace));
    }

    [Fact]
    public void SavedPresetSurvivesReopenAndCanBeReplaced()
    {
        new LocalVoucherPreviewTemplateStore(workspace).Save(A4);
        AssertLoaded(A4);
        new LocalVoucherPreviewTemplateStore(workspace).Save(Roll);
        AssertLoaded(Roll);
        Assert.Equal(LocalVoucherPreviewTemplateStore.FileName,
            Path.GetFileName(Assert.Single(Directory.GetFiles(workspace))));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(8)]
    [InlineData(VoucherPreviewTemplateFormat.MaxEncodedBytes + 1)]
    public void CorruptAndOversizedPresetsAreNotReturnedAsMissingOrRewritten(int length)
    {
        Directory.CreateDirectory(workspace);
        string path = Path.Combine(workspace, LocalVoucherPreviewTemplateStore.FileName);
        var corrupt = new byte[length];
        File.WriteAllBytes(path, corrupt);
        var result = new LocalVoucherPreviewTemplateStore(workspace).Load();
        Assert.Equal(VoucherPreviewTemplateLoadState.Invalid, result.State);
        Assert.Null(result.Template);
        Assert.Equal(corrupt, File.ReadAllBytes(path));
    }

    [Fact]
    public void FailedValidationDoesNotReplacePriorPreset()
    {
        var store = new LocalVoucherPreviewTemplateStore(workspace);
        store.Save(A4);
        Assert.Throws<ArgumentException>(() => store.Save(Roll with { Landscape = true }));
        AssertLoaded(A4);
        Assert.Single(Directory.GetFiles(workspace));
    }

    private void AssertLoaded(VoucherPreviewTemplate expected)
    {
        var result = new LocalVoucherPreviewTemplateStore(workspace).Load();
        Assert.Equal(VoucherPreviewTemplateLoadState.Loaded, result.State);
        Assert.Equal(expected, result.Template);
    }

    public void Dispose()
    {
        if (Directory.Exists(workspace))
            Directory.Delete(workspace, recursive: true);
    }
}
