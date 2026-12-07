using Hadramout.Core;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed class ServiceUsageWindowTests
{
    [Theory]
    [InlineData("complete", ServiceUsageWindowState.Observed, null, 9)]
    [InlineData("zero", ServiceUsageWindowState.Observed, null, 0)]
    [InlineData("offset-equivalent", ServiceUsageWindowState.Observed, null, 9)]
    [InlineData("invalid-window", ServiceUsageWindowState.InvalidWindow, null, null)]
    [InlineData("empty", ServiceUsageWindowState.BoundariesUnavailable, null, null)]
    [InlineData("missing-start", ServiceUsageWindowState.BoundariesUnavailable, null, null)]
    [InlineData("missing-end", ServiceUsageWindowState.BoundariesUnavailable, null, null)]
    [InlineData("missing-interior", ServiceUsageWindowState.SampleUnavailable, null, null)]
    [InlineData("foreign-interior", ServiceUsageWindowState.ScopeMismatch, null, null)]
    [InlineData("foreign-request", ServiceUsageWindowState.ScopeMismatch, null, null)]
    [InlineData("duplicate-time", ServiceUsageWindowState.SegmentRejected, ServiceUsageDeltaState.Unordered, null)]
    [InlineData("reset-interior", ServiceUsageWindowState.SegmentRejected, ServiceUsageDeltaState.ContinuityUnverified, null)]
    [InlineData("missing-counter", ServiceUsageWindowState.SegmentRejected, ServiceUsageDeltaState.CounterUnavailable, null)]
    [InlineData("decrease-interior", ServiceUsageWindowState.SegmentRejected, ServiceUsageDeltaState.CounterDecreased, null)]
    [InlineData("sum-overflow", ServiceUsageWindowState.TotalOverflow, null, null)]
    public void OnlyAnExactObservedWindowReturnsAUsableTotal(string scenario, ServiceUsageWindowState state,
        ServiceUsageDeltaState? segmentState, int? expectedTotal)
    {
        var scope = new ServiceUsageScope(Guid.NewGuid(), Guid.NewGuid(), BackendKind.Hotspot, Guid.NewGuid());
        var start = DateTimeOffset.UnixEpoch;
        var end = start.AddSeconds(2);
        var first = new ServiceUsageSample(scope, start, Guid.NewGuid(), 2, 3);
        var middle = first with { ObservedAt = start.AddSeconds(1), UploadedBytes = 4, DownloadedBytes = 5 };
        var last = middle with { ObservedAt = end, UploadedBytes = 6, DownloadedBytes = 8 };
        ServiceUsageSample?[] samples = scenario switch
        {
            "zero" => [first, first with { ObservedAt = end }],
            "offset-equivalent" => [first with { ObservedAt = start.ToOffset(TimeSpan.FromHours(3)) }, middle, last],
            "empty" => [],
            "missing-start" => [middle, last],
            "missing-end" => [first, middle],
            "missing-interior" => [first, null, last],
            "foreign-interior" => [first, middle with { Scope = scope with { SubjectId = Guid.NewGuid() } }, last],
            "duplicate-time" => [first, middle with { ObservedAt = start }, last],
            "reset-interior" => [first, middle with { CounterLifetime = Guid.NewGuid() }, last],
            "missing-counter" => [first, middle with { DownloadedBytes = null }, last],
            "decrease-interior" => [first, middle with { DownloadedBytes = 2 }, last],
            "sum-overflow" => [first with { UploadedBytes = 0, DownloadedBytes = 0 },
                middle with { UploadedBytes = ulong.MaxValue, DownloadedBytes = 0 },
                last with { UploadedBytes = ulong.MaxValue, DownloadedBytes = 1 }],
            _ => [first, middle, last]
        };
        if (scenario == "invalid-window") end = start;
        if (scenario == "foreign-request") scope = scope with { BackendId = Guid.NewGuid() };

        var result = ServiceUsageWindow.Compare(scope, start, end, samples);

        Assert.Equal(state, result.State);
        Assert.Equal(segmentState, result.SegmentState);
        Assert.Equal((ulong?)expectedTotal, result.TotalBytes);
    }
}
