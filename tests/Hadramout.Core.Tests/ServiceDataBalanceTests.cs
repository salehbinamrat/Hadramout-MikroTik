using Hadramout.Core;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed class ServiceDataBalanceTests
{
    [Theory]
    [InlineData("remaining", ServiceDataBalanceState.Remaining, 15, 5, 0)]
    [InlineData("exact", ServiceDataBalanceState.Exhausted, 15, 0, 0)]
    [InlineData("exceeded", ServiceDataBalanceState.Exceeded, 15, 0, 5)]
    [InlineData("zero-limit", ServiceDataBalanceState.Exceeded, 15, 0, 15)]
    [InlineData("zero-used", ServiceDataBalanceState.Remaining, 0, 20, 0)]
    [InlineData("zero-both", ServiceDataBalanceState.Exhausted, 0, 0, 0)]
    [InlineData("unlimited", ServiceDataBalanceState.Unlimited, 15, null, null)]
    [InlineData("unknown-limit", ServiceDataBalanceState.LimitUnknown, 15, null, null)]
    [InlineData("unknown-with-value", ServiceDataBalanceState.InvalidAllowance, null, null, null)]
    [InlineData("unlimited-with-value", ServiceDataBalanceState.InvalidAllowance, null, null, null)]
    [InlineData("finite-without-value", ServiceDataBalanceState.InvalidAllowance, null, null, null)]
    [InlineData("invalid-kind", ServiceDataBalanceState.InvalidAllowance, null, null, null)]
    [InlineData("invalid-scope", ServiceDataBalanceState.InvalidAllowance, null, null, null)]
    [InlineData("invalid-period", ServiceDataBalanceState.InvalidAllowance, null, null, null)]
    [InlineData("before-start", ServiceDataBalanceState.InvalidObservationTime, null, null, null)]
    [InlineData("at-start", ServiceDataBalanceState.InvalidObservationTime, null, null, null)]
    [InlineData("after-period", ServiceDataBalanceState.InvalidObservationTime, null, null, null)]
    [InlineData("at-end", ServiceDataBalanceState.Remaining, 15, 5, 0)]
    [InlineData("offset-equivalent", ServiceDataBalanceState.Remaining, 15, 5, 0)]
    [InlineData("wrong-subject", ServiceDataBalanceState.UsageUnavailable, null, null, null)]
    [InlineData("wrong-backend", ServiceDataBalanceState.UsageUnavailable, null, null, null)]
    [InlineData("missing-baseline", ServiceDataBalanceState.UsageUnavailable, null, null, null)]
    [InlineData("missing-current", ServiceDataBalanceState.UsageUnavailable, null, null, null)]
    [InlineData("reset", ServiceDataBalanceState.UsageUnavailable, null, null, null)]
    [InlineData("overflow", ServiceDataBalanceState.UsageUnavailable, null, null, null)]
    [InlineData("unknown-usage-unlimited", ServiceDataBalanceState.UsageUnavailable, null, null, null)]
    public void BalancesRequireExplicitLimitAndExactCompleteUsage(string scenario,
        ServiceDataBalanceState expected, int? used, int? remaining, int? excess)
    {
        var scope = new ServiceUsageScope(Guid.NewGuid(), Guid.NewGuid(), BackendKind.Hotspot, Guid.NewGuid());
        var start = DateTimeOffset.UnixEpoch;
        var end = start.AddHours(2);
        var asOf = start.AddHours(1);
        var allowance = new ServiceDataAllowance(scope, start, end, ServiceDataLimitKind.Finite, 20);
        var initial = new ServiceUsageSample(scope, start, Guid.NewGuid(), 0, 0);
        var current = initial with { ObservedAt = asOf, UploadedBytes = 6, DownloadedBytes = 9 };
        switch (scenario)
        {
            case "exact": allowance = allowance with { LimitBytes = 15 }; break;
            case "exceeded": allowance = allowance with { LimitBytes = 10 }; break;
            case "zero-limit": allowance = allowance with { LimitBytes = 0 }; break;
            case "zero-used": current = initial with { ObservedAt = asOf }; break;
            case "zero-both": allowance = allowance with { LimitBytes = 0 }; current = initial with { ObservedAt = asOf }; break;
            case "unlimited": allowance = allowance with { LimitKind = ServiceDataLimitKind.Unlimited, LimitBytes = null }; break;
            case "unknown-limit": allowance = allowance with { LimitKind = ServiceDataLimitKind.Unknown, LimitBytes = null }; break;
            case "unknown-with-value": allowance = allowance with { LimitKind = ServiceDataLimitKind.Unknown }; break;
            case "unlimited-with-value": allowance = allowance with { LimitKind = ServiceDataLimitKind.Unlimited }; break;
            case "finite-without-value": allowance = allowance with { LimitBytes = null }; break;
            case "invalid-kind": allowance = allowance with { LimitKind = (ServiceDataLimitKind)99 }; break;
            case "invalid-scope": allowance = allowance with { Scope = scope with { RouterId = Guid.Empty } }; break;
            case "invalid-period": allowance = allowance with { PeriodEnd = start }; break;
            case "before-start": asOf = start.AddSeconds(-1); break;
            case "at-start": asOf = start; break;
            case "after-period": asOf = end.AddSeconds(1); break;
            case "at-end": asOf = end; current = current with { ObservedAt = asOf }; break;
            case "offset-equivalent": asOf = asOf.ToOffset(TimeSpan.FromHours(3)); break;
            case "wrong-subject": current = current with { Scope = scope with { SubjectId = Guid.NewGuid() } }; break;
            case "wrong-backend": current = current with { Scope = scope with { BackendId = Guid.NewGuid() } }; break;
            case "missing-baseline": initial = initial with { ObservedAt = start.AddSeconds(1) }; break;
            case "missing-current": current = current with { ObservedAt = asOf.AddSeconds(-1) }; break;
            case "reset": current = current with { CounterLifetime = Guid.NewGuid() }; break;
            case "overflow": current = current with { UploadedBytes = ulong.MaxValue, DownloadedBytes = 1 }; break;
            case "unknown-usage-unlimited":
                allowance = allowance with { LimitKind = ServiceDataLimitKind.Unlimited, LimitBytes = null };
                current = current with { DownloadedBytes = null };
                break;
        }
        var result = ServiceDataBalance.Assess(allowance, asOf, [initial, current]);
        Assert.Equal(expected, result.State);
        Assert.Equal((ulong?)used, result.UsedBytes);
        Assert.Equal((ulong?)remaining, result.RemainingBytes);
        Assert.Equal((ulong?)excess, result.ExcessBytes);
        if (expected == ServiceDataBalanceState.UsageUnavailable)
            Assert.NotEqual(ServiceUsageWindowState.Observed, result.UsageState);
        else if (used is not null)
            Assert.Equal(ServiceUsageWindowState.Observed, result.UsageState);
        else
            Assert.Null(result.UsageState);
    }

    [Fact]
    public void MaximumFiniteAllowanceAndMaximumObservedUsageDoNotOverflow()
    {
        var scope = new ServiceUsageScope(Guid.NewGuid(), Guid.NewGuid(), BackendKind.Pppoe, Guid.NewGuid());
        var start = DateTimeOffset.UnixEpoch;
        var end = start.AddSeconds(1);
        var first = new ServiceUsageSample(scope, start, Guid.NewGuid(), 0, 0);
        var allowance = new ServiceDataAllowance(scope, start, end, ServiceDataLimitKind.Finite, ulong.MaxValue);
        var result = ServiceDataBalance.Assess(allowance, end,
            [first, first with { ObservedAt = end, UploadedBytes = ulong.MaxValue }]);
        Assert.Equal(ServiceDataBalanceState.Exhausted, result.State);
        Assert.Equal(ulong.MaxValue, result.UsedBytes);
        Assert.Equal(0UL, result.RemainingBytes);
        Assert.Equal(0UL, result.ExcessBytes);
    }
}
