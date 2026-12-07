using Hadramout.Core;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed class ServiceSessionTimeBalanceTests
{
    [Theory]
    [InlineData("remaining", ServiceSessionTimeBalanceState.Remaining, 15, 5, 0)]
    [InlineData("exact", ServiceSessionTimeBalanceState.Exhausted, 15, 0, 0)]
    [InlineData("exceeded", ServiceSessionTimeBalanceState.Exceeded, 15, 0, 5)]
    [InlineData("zero-limit", ServiceSessionTimeBalanceState.Exceeded, 15, 0, 15)]
    [InlineData("zero-used", ServiceSessionTimeBalanceState.Remaining, 0, 20, 0)]
    [InlineData("zero-both", ServiceSessionTimeBalanceState.Exhausted, 0, 0, 0)]
    [InlineData("unlimited", ServiceSessionTimeBalanceState.Unlimited, 15, null, null)]
    [InlineData("unknown", ServiceSessionTimeBalanceState.LimitUnknown, 15, null, null)]
    [InlineData("unknown-with-limit", ServiceSessionTimeBalanceState.InvalidAllowance, null, null, null)]
    [InlineData("unlimited-with-limit", ServiceSessionTimeBalanceState.InvalidAllowance, null, null, null)]
    [InlineData("finite-missing-limit", ServiceSessionTimeBalanceState.InvalidAllowance, null, null, null)]
    [InlineData("invalid-kind", ServiceSessionTimeBalanceState.InvalidAllowance, null, null, null)]
    [InlineData("invalid-scope", ServiceSessionTimeBalanceState.InvalidAllowance, null, null, null)]
    [InlineData("empty-session", ServiceSessionTimeBalanceState.InvalidAllowance, null, null, null)]
    [InlineData("invalid-period", ServiceSessionTimeBalanceState.InvalidAllowance, null, null, null)]
    [InlineData("at-start", ServiceSessionTimeBalanceState.InvalidObservationTime, null, null, null)]
    [InlineData("before-start", ServiceSessionTimeBalanceState.InvalidObservationTime, null, null, null)]
    [InlineData("after-period", ServiceSessionTimeBalanceState.InvalidObservationTime, null, null, null)]
    [InlineData("at-end", ServiceSessionTimeBalanceState.Remaining, 15, 5, 0)]
    [InlineData("offset", ServiceSessionTimeBalanceState.Remaining, 15, 5, 0)]
    public void ExplicitTimeBalanceIsIndependentOfWallClock(string scenario,
        ServiceSessionTimeBalanceState expected, int? used, int? remaining, int? excess)
    {
        var scope = new ServiceUsageScope(Guid.NewGuid(), Guid.NewGuid(), BackendKind.Hotspot, Guid.NewGuid());
        var start = DateTimeOffset.UnixEpoch;
        var end = start.AddHours(2);
        var asOf = start.AddHours(1);
        var first = new ServiceConnectedTimeSample(scope, Guid.NewGuid(), Guid.NewGuid(), start, 7);
        var last = first with { ObservedAt = asOf, ConnectedSeconds = 22 };
        var allowance = new ServiceSessionTimeAllowance(scope, first.SessionId, start, end, ServiceTimeLimitKind.Finite, 20);
        switch (scenario)
        {
            case "exact": allowance = allowance with { LimitSeconds = 15 }; break;
            case "exceeded": allowance = allowance with { LimitSeconds = 10 }; break;
            case "zero-limit": allowance = allowance with { LimitSeconds = 0 }; break;
            case "zero-used": last = last with { ConnectedSeconds = 7 }; break;
            case "zero-both": allowance = allowance with { LimitSeconds = 0 }; last = last with { ConnectedSeconds = 7 }; break;
            case "unlimited": allowance = allowance with { Kind = ServiceTimeLimitKind.Unlimited, LimitSeconds = null }; break;
            case "unknown": allowance = allowance with { Kind = ServiceTimeLimitKind.Unknown, LimitSeconds = null }; break;
            case "unknown-with-limit": allowance = allowance with { Kind = ServiceTimeLimitKind.Unknown }; break;
            case "unlimited-with-limit": allowance = allowance with { Kind = ServiceTimeLimitKind.Unlimited }; break;
            case "finite-missing-limit": allowance = allowance with { LimitSeconds = null }; break;
            case "invalid-kind": allowance = allowance with { Kind = (ServiceTimeLimitKind)99 }; break;
            case "invalid-scope": allowance = allowance with { Scope = scope with { SubjectId = Guid.Empty } }; break;
            case "empty-session": allowance = allowance with { SessionId = Guid.Empty }; break;
            case "invalid-period": allowance = allowance with { PeriodEnd = start }; break;
            case "at-start": asOf = start; break;
            case "before-start": asOf = start.AddSeconds(-1); break;
            case "after-period": asOf = end.AddSeconds(1); break;
            case "at-end": asOf = end; last = last with { ObservedAt = asOf }; break;
            case "offset": asOf = asOf.ToOffset(TimeSpan.FromHours(3)); break;
        }
        var result = ServiceSessionTimeBalance.Assess(allowance, asOf, [first, last]);
        Assert.Equal(expected, result.State);
        Assert.Equal((ulong?)used, result.UsedSeconds);
        Assert.Equal((ulong?)remaining, result.RemainingSeconds);
        Assert.Equal((ulong?)excess, result.ExcessSeconds);
        Assert.Equal(used.HasValue ? ServiceConnectedTimeWindowState.Observed : (ServiceConnectedTimeWindowState?)null, result.WindowState);
        Assert.Null(result.SegmentState);
    }

    [Theory]
    [InlineData("missing-start", ServiceConnectedTimeWindowState.BoundariesUnavailable, null)]
    [InlineData("missing-end", ServiceConnectedTimeWindowState.BoundariesUnavailable, null)]
    [InlineData("empty", ServiceConnectedTimeWindowState.BoundariesUnavailable, null)]
    [InlineData("missing-middle", ServiceConnectedTimeWindowState.SampleUnavailable, null)]
    [InlineData("foreign-scope", ServiceConnectedTimeWindowState.ScopeMismatch, null)]
    [InlineData("foreign-first", ServiceConnectedTimeWindowState.ScopeMismatch, null)]
    [InlineData("other-session", ServiceConnectedTimeWindowState.SessionMismatch, null)]
    [InlineData("other-first-session", ServiceConnectedTimeWindowState.SessionMismatch, null)]
    [InlineData("duplicate", ServiceConnectedTimeWindowState.SegmentRejected, ServiceConnectedTimeState.Unordered)]
    [InlineData("reset", ServiceConnectedTimeWindowState.SegmentRejected, ServiceConnectedTimeState.ContinuityUnverified)]
    [InlineData("decrease", ServiceConnectedTimeWindowState.SegmentRejected, ServiceConnectedTimeState.CounterDecreased)]
    [InlineData("missing-counter", ServiceConnectedTimeWindowState.SegmentRejected, ServiceConnectedTimeState.CounterUnavailable)]
    public void RejectedWindowDoesNotReturnPartialBalance(string scenario,
        ServiceConnectedTimeWindowState state, ServiceConnectedTimeState? segmentState)
    {
        var scope = new ServiceUsageScope(Guid.NewGuid(), Guid.NewGuid(), BackendKind.Pppoe, Guid.NewGuid());
        var start = DateTimeOffset.UnixEpoch;
        var end = start.AddHours(2);
        var first = new ServiceConnectedTimeSample(scope, Guid.NewGuid(), Guid.NewGuid(), start, 7);
        var middle = first with { ObservedAt = start.AddHours(1), ConnectedSeconds = 10 };
        var last = first with { ObservedAt = end, ConnectedSeconds = 22 };
        var allowance = new ServiceSessionTimeAllowance(scope, first.SessionId, start, end, ServiceTimeLimitKind.Finite, 20);
        ServiceConnectedTimeSample?[] samples = scenario switch
        {
            "missing-start" => [middle, last],
            "missing-end" => [first, middle],
            "empty" => [],
            "missing-middle" => [first, null, last],
            "foreign-scope" => [first, middle with { Scope = scope with { SubjectId = Guid.NewGuid() } }, last],
            "foreign-first" => [first with { Scope = scope with { RouterId = Guid.NewGuid() } }, middle, last],
            "other-session" => [first, middle with { SessionId = Guid.NewGuid() }, last],
            "other-first-session" => [first with { SessionId = Guid.NewGuid() }, middle, last],
            "duplicate" => [first, middle with { ObservedAt = start }, last],
            "reset" => [first, middle with { CounterLifetime = Guid.NewGuid() }, last],
            "decrease" => [first, middle with { ConnectedSeconds = 6 }, last],
            "missing-counter" => [first, middle with { ConnectedSeconds = null }, last],
            _ => throw new ArgumentException(nameof(scenario))
        };
        var result = ServiceSessionTimeBalance.Assess(allowance, end, samples);
        Assert.Equal(ServiceSessionTimeBalanceState.UsageUnavailable, result.State);
        Assert.Equal(state, result.WindowState);
        Assert.Equal(segmentState, result.SegmentState);
        Assert.Null(result.UsedSeconds);
        Assert.Null(result.RemainingSeconds);
        Assert.Null(result.ExcessSeconds);
        var unlimited = ServiceSessionTimeBalance.Assess(allowance with { Kind = ServiceTimeLimitKind.Unlimited, LimitSeconds = null }, end, samples);
        Assert.Equal(ServiceSessionTimeBalanceState.UsageUnavailable, unlimited.State);
        Assert.Null(unlimited.UsedSeconds);
    }

    [Fact]
    public void AdjacentSamplesAreCountedOnceEvenAtMaximumUnsignedTotal()
    {
        var scope = new ServiceUsageScope(Guid.NewGuid(), Guid.NewGuid(), BackendKind.Pppoe, Guid.NewGuid());
        var start = DateTimeOffset.UnixEpoch;
        var end = start.AddSeconds(2);
        var first = new ServiceConnectedTimeSample(scope, Guid.NewGuid(), Guid.NewGuid(), start, 0);
        var middle = first with { ObservedAt = start.AddSeconds(1), ConnectedSeconds = 1 };
        var last = first with { ObservedAt = end, ConnectedSeconds = ulong.MaxValue };
        var allowance = new ServiceSessionTimeAllowance(scope, first.SessionId, start, end, ServiceTimeLimitKind.Finite, ulong.MaxValue);
        var result = ServiceSessionTimeBalance.Assess(allowance, end, [first, middle, last]);
        Assert.Equal(ServiceSessionTimeBalanceState.Exhausted, result.State);
        Assert.Equal(ulong.MaxValue, result.UsedSeconds);
        Assert.Equal(0UL, result.RemainingSeconds);
        Assert.Equal(0UL, result.ExcessSeconds);
    }
}
