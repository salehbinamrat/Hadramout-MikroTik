using Hadramout.Core;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed class ServiceUsageEvidenceTests
{
    [Theory]
    [InlineData("observed", ServiceUsageDeltaState.Observed, 15)]
    [InlineData("zero", ServiceUsageDeltaState.Observed, 0)]
    [InlineData("other-router", ServiceUsageDeltaState.ScopeMismatch, null)]
    [InlineData("other-backend", ServiceUsageDeltaState.ScopeMismatch, null)]
    [InlineData("other-service", ServiceUsageDeltaState.ScopeMismatch, null)]
    [InlineData("other-subject", ServiceUsageDeltaState.ScopeMismatch, null)]
    [InlineData("missing-scope", ServiceUsageDeltaState.ScopeMismatch, null)]
    [InlineData("same-time", ServiceUsageDeltaState.Unordered, null)]
    [InlineData("reversed", ServiceUsageDeltaState.Unordered, null)]
    [InlineData("missing-lifetime", ServiceUsageDeltaState.ContinuityUnverified, null)]
    [InlineData("new-lifetime", ServiceUsageDeltaState.ContinuityUnverified, null)]
    [InlineData("missing-direction", ServiceUsageDeltaState.CounterUnavailable, null)]
    [InlineData("decrease", ServiceUsageDeltaState.CounterDecreased, null)]
    [InlineData("overflow", ServiceUsageDeltaState.TotalOverflow, null)]
    public void OnlyCompleteComparableSamplesProduceAnObservedTotal(string scenario,
        ServiceUsageDeltaState state, int? expectedTotal)
    {
        var scope = new ServiceUsageScope(Guid.NewGuid(), Guid.NewGuid(), BackendKind.Hotspot, Guid.NewGuid());
        var previous = new ServiceUsageSample(scope, DateTimeOffset.UnixEpoch, Guid.NewGuid(), 0, 0);
        var current = previous with { ObservedAt = previous.ObservedAt.AddSeconds(1), UploadedBytes = 6, DownloadedBytes = 9 };
        current = scenario switch
        {
            "zero" => current with { UploadedBytes = 0, DownloadedBytes = 0 },
            "other-router" => current with { Scope = scope with { RouterId = Guid.NewGuid() } },
            "other-backend" => current with { Scope = scope with { BackendId = Guid.NewGuid() } },
            "other-service" => current with { Scope = scope with { Kind = BackendKind.Pppoe } },
            "other-subject" => current with { Scope = scope with { SubjectId = Guid.NewGuid() } },
            "missing-scope" => current with { Scope = scope with { BackendId = Guid.Empty } },
            "same-time" => current with { ObservedAt = previous.ObservedAt.ToOffset(TimeSpan.FromHours(3)) },
            "reversed" => current with { ObservedAt = previous.ObservedAt.AddSeconds(-1) },
            "missing-lifetime" => current with { CounterLifetime = null },
            "new-lifetime" => current with { CounterLifetime = Guid.NewGuid() },
            "missing-direction" => current with { UploadedBytes = null },
            "overflow" => current with { UploadedBytes = ulong.MaxValue, DownloadedBytes = 1 },
            _ => current
        };
        if (scenario == "decrease") previous = previous with { DownloadedBytes = 10 };
        var delta = ServiceUsageDelta.Compare(previous, current);
        Assert.Equal(state, delta.State);
        Assert.Equal((ulong?)expectedTotal, delta.TotalBytes);
    }
}
