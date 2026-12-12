using System.Text;
using Hadramout.Infrastructure;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed class VoucherTemplateLabelTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "hadramout-labels-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData("  باقة 100  ", "باقة 100")]
    [InlineData("كَرْت-يومي", "كَرْت-يومي")]
    [InlineData("Cafe\u0301", "Café")]
    public void NormalizesSupportedNames(string input, string expected)
    {
        Assert.True(LocalVoucherTemplateLabelStore.TryNormalize(input, out var actual));
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("../قالب")]
    [InlineData("قالب/آخر")]
    [InlineData("قالب\nآخر")]
    [InlineData("قالب\u202eآخر")]
    [InlineData("___")]
    public void RejectsInvalidNames(string input)
    {
        Assert.False(LocalVoucherTemplateLabelStore.TryNormalize(input, out var actual));
        Assert.Null(actual);
    }

    [Fact]
    public void LabelsAreIndependentAndDoNotCreateTemplateFiles()
    {
        var store = new LocalVoucherTemplateLabelStore(directory);
        Assert.Equal(VoucherTemplateLabelState.Missing, store.Load(0).State);
        Assert.False(Directory.Exists(directory));
        store.Save(0, "افتراضي");
        store.Save(8, "باقة أسبوعية");
        store.Save(0, "يومي");
        var reopened = new LocalVoucherTemplateLabelStore(directory);
        Assert.Equal("يومي", reopened.Load(0).Name);
        Assert.Equal("باقة أسبوعية", reopened.Load(8).Name);
        Assert.Equal(VoucherTemplateLabelState.Missing, reopened.Load(1).State);
        Assert.Equal(2, Directory.GetFiles(directory).Length);
        Assert.All(Directory.GetFiles(directory), path => Assert.EndsWith(".txt", path));
    }

    [Fact]
    public void InvalidReplacementPreservesExistingLabel()
    {
        var store = new LocalVoucherTemplateLabelStore(directory);
        store.Save(1, "الأصل");
        Assert.Throws<ArgumentException>(() => store.Save(1, new string('x', 65)));
        Assert.Equal("الأصل", store.Load(1).Name);
        Assert.Single(Directory.GetFiles(directory));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(9)]
    [InlineData(int.MaxValue)]
    public void RejectsUnknownSlot(int slot)
    {
        var store = new LocalVoucherTemplateLabelStore(directory);
        Assert.Throws<ArgumentOutOfRangeException>(() => store.Save(slot, "قالب"));
        Assert.Throws<ArgumentOutOfRangeException>(() => store.Load(slot));
        Assert.False(Directory.Exists(directory));
    }

    [Fact]
    public void CorruptOrOversizeLabelIsNotSilentlyRewritten()
    {
        var store = new LocalVoucherTemplateLabelStore(directory);
        store.Save(1, "قالب");
        string path = Assert.Single(Directory.GetFiles(directory));
        foreach (byte[] bytes in new[] { new byte[] { 255 }, Encoding.UTF8.GetBytes("  قالب  "), new byte[257] })
        {
            File.WriteAllBytes(path, bytes);
            var loaded = store.Load(1);
            Assert.Equal(VoucherTemplateLabelState.Invalid, loaded.State);
            Assert.Null(loaded.Name);
            Assert.Equal(bytes, File.ReadAllBytes(path));
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }
}
