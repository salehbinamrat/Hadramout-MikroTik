using System.Text;
using Hadramout.Infrastructure;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed class RouterOsResourceObservationTests
{
    private static byte[][] Row(string version = "6.49.23 (stable)", string cpu = "42",
        string total = "1024", string free = "512", string uptime = "1d02:03:04") =>
        new[] { "!re", "=version=" + version, "=cpu-load=" + cpu, "=total-memory=" + total,
            "=free-memory=" + free, "=uptime=" + uptime }.Select(Encoding.ASCII.GetBytes).ToArray();

    [Theory]
    [InlineData("6.49.23 (stable)", "0", "1024", "1024", "0s", RouterOsFamily.V6, 0)]
    [InlineData("7.20.1", "100", "1024", "0", "2w3d4h5m6s", RouterOsFamily.V7, 100)]
    public void ValidSingleObservation(string version, string cpu, string total, string free, string uptime,
        RouterOsFamily family, int expectedCpu)
    {
        var result = RouterOsResourceObservation.Parse(Row(version, cpu, total, free, uptime));
        Assert.Equal(family, result.Family);
        Assert.Equal(expectedCpu, result.CpuPercent);
        Assert.Equal(uptime, result.Uptime);
        Assert.Equal((ulong)(expectedCpu == 0 ? 0 : 1024), result.UsedMemoryBytes);
    }

    [Theory]
    [InlineData("101", "1024", "512", "1d")]
    [InlineData("-1", "1024", "512", "1d")]
    [InlineData("42", "0", "0", "1d")]
    [InlineData("42", "10", "11", "1d")]
    [InlineData("42", "18446744073709551616", "1", "1d")]
    [InlineData("42", "1024", "-1", "1d")]
    [InlineData("42", "1024", "512", "")]
    [InlineData("42", "1024", "512", "unknown")]
    public void InvalidMetricsFailClosed(string cpu, string total, string free, string uptime) =>
        Assert.Throws<InvalidDataException>(() => RouterOsResourceObservation.Parse(Row(cpu: cpu, total: total, free: free, uptime: uptime)));

    [Fact]
    public void MissingAndDuplicateFieldsAreRejected()
    {
        Assert.Throws<InvalidDataException>(() => RouterOsResourceObservation.Parse(Row()[..^1]));
        Assert.Throws<InvalidDataException>(() => RouterOsResourceObservation.Parse(
            Row().Append("=cpu-load=0"u8.ToArray()).ToArray()));
    }

    [Fact]
    public void UnsupportedVersionDoesNotPublishMetrics()
    {
        var result = RouterOsResourceObservation.Parse(Row(version: "5.0"));
        Assert.Equal(RouterOsFamily.Unsupported, result.Family);
        Assert.Null(result.CpuPercent);
        Assert.Null(result.UsedMemoryBytes);
        Assert.Null(result.Uptime);
    }
}
