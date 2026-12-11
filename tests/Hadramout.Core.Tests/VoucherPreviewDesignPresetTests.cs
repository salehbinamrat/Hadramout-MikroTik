using System.Text;
using Hadramout.Core;
using Hadramout.Infrastructure;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed class VoucherPreviewDesignPresetTests : IDisposable
{
    private readonly string workspace = Path.Combine(Path.GetTempPath(), "hadramout-design-" + Guid.NewGuid().ToString("N"));
    private static readonly VoucherPreviewTemplate Legacy = new(PreviewPaperKind.A4, false, 48m, 30m, 3m, 3m);
    private static readonly VoucherPreviewDesign Design = new(9m, null, 10m, 17m, 1, 12, true);
    private static readonly VoucherPreviewTemplate Complete = Legacy with { Design = Design };

    [Fact]
    public void FullDesignPreservesExactOffsetsAutomaticValuesAndAppearance()
    {
        Assert.True(VoucherPreviewTemplateFormat.TryDeserialize(VoucherPreviewTemplateFormat.Serialize(Complete), out var restored));
        Assert.Equal(Complete, restored);
        var bounds = restored!.Design!.CalculateBounds(restored.CalculateLayout());
        Assert.Equal(9m, bounds.Name.Left);
        Assert.Equal(3.75m, bounds.Name.Top);
        Assert.Equal(8m, bounds.Password.Left);
        Assert.Equal(17m, bounds.Password.Top);
    }

    [Fact]
    public void LegacyGeometryStillLoadsWithoutAppearance()
    {
        var encoded = VoucherPreviewTemplateFormat.Serialize(Legacy);
        Assert.True(VoucherPreviewTemplateFormat.TryDeserialize(encoded, out var restored));
        Assert.Equal(Legacy, restored);
        Assert.Null(restored!.Design);
    }

    [Theory]
    [InlineData("\"palette\":1", "\"palette\":3")]
    [InlineData("\"fontSize\":12", "\"fontSize\":16")]
    [InlineData("\"nameRight\":9", "\"nameRight\":19")]
    [InlineData("\"nameRight\":9", "\"nameRight\":-1")]
    [InlineData("\"nameTop\":null", "\"nameTop\":\"auto\"")]
    [InlineData("\"bold\":true", "\"bold\":1")]
    [InlineData("\"palette\":1", "\"palette\":1,\"palette\":1")]
    [InlineData("\"palette\":1", "\"image\":\"sample.png\"")]
    public void InvalidDesignDoesNotLoad(string from, string to)
    {
        string json = Encoding.UTF8.GetString(VoucherPreviewTemplateFormat.Serialize(Complete));
        Assert.Contains(from, json, StringComparison.Ordinal);
        Assert.False(VoucherPreviewTemplateFormat.TryDeserialize(Encoding.UTF8.GetBytes(json.Replace(from, to, StringComparison.Ordinal)), out var restored));
        Assert.Null(restored);
    }

    [Fact]
    public void ExplicitSaveReplacesLegacyAndFailedSavePreservesDesign()
    {
        var store = new LocalVoucherPreviewTemplateStore(workspace);
        store.Save(Legacy);
        Assert.Equal(Legacy, store.Load().Template);
        store.Save(Complete);
        Assert.Equal(Complete, new LocalVoucherPreviewTemplateStore(workspace).Load().Template);
        Assert.Throws<ArgumentOutOfRangeException>(() => store.Save(Complete with { Design = Design with { Palette = 8 } }));
        Assert.Equal(Complete, new LocalVoucherPreviewTemplateStore(workspace).Load().Template);
        Assert.Single(Directory.GetFiles(workspace));
    }

    public void Dispose()
    {
        if (Directory.Exists(workspace)) Directory.Delete(workspace, recursive: true);
    }
}
