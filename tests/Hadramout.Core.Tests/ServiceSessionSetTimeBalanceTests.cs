using Hadramout.Core;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed class ServiceSessionSetTimeBalanceTests
{
    [Theory]
    [InlineData("remaining", SessionSetTimeBalanceState.Remaining, 25, 5, 0)]
    [InlineData("exhausted", SessionSetTimeBalanceState.Exhausted, 25, 0, 0)]
    [InlineData("exceeded", SessionSetTimeBalanceState.Exceeded, 25, 0, 5)]
    [InlineData("zero-limit", SessionSetTimeBalanceState.Exceeded, 25, 0, 25)]
    [InlineData("empty", SessionSetTimeBalanceState.Remaining, 0, 30, 0)]
    [InlineData("empty-zero", SessionSetTimeBalanceState.Exhausted, 0, 0, 0)]
    [InlineData("unlimited", SessionSetTimeBalanceState.Unlimited, 25, null, null)]
    [InlineData("unknown", SessionSetTimeBalanceState.LimitUnknown, 25, null, null)]
    [InlineData("finite-missing", SessionSetTimeBalanceState.InvalidAllowance, null, null, null)]
    [InlineData("unlimited-with-limit", SessionSetTimeBalanceState.InvalidAllowance, null, null, null)]
    [InlineData("unknown-with-limit", SessionSetTimeBalanceState.InvalidAllowance, null, null, null)]
    [InlineData("invalid-kind", SessionSetTimeBalanceState.InvalidAllowance, null, null, null)]
    [InlineData("invalid-scope", SessionSetTimeBalanceState.InvalidAllowance, null, null, null)]
    [InlineData("invalid-period", SessionSetTimeBalanceState.InvalidAllowance, null, null, null)]
    [InlineData("at-start", SessionSetTimeBalanceState.InvalidObservationTime, null, null, null)]
    [InlineData("before-start", SessionSetTimeBalanceState.InvalidObservationTime, null, null, null)]
    [InlineData("after-end", SessionSetTimeBalanceState.InvalidObservationTime, null, null, null)]
    [InlineData("offset", SessionSetTimeBalanceState.Remaining, 25, 5, 0)]
    [InlineData("within-period", SessionSetTimeBalanceState.Remaining, 25, 5, 0)]
    public void BalanceUsesExactDeclaredObservedTime(string scenario,
        SessionSetTimeBalanceState expected, int? used, int? remaining, int? excess)
    {
        var scope = new ServiceUsageScope(Guid.NewGuid(), Guid.NewGuid(), BackendKind.Hotspot, Guid.NewGuid());
        var start = DateTimeOffset.UnixEpoch;
        var end = start.AddHours(2);
        var asOf = end;
        var a = new ServiceSessionIntervalEvidence(scope, Guid.NewGuid(), Guid.NewGuid(), start, start.AddHours(1));
        var b = new ServiceSessionIntervalEvidence(scope, Guid.NewGuid(), Guid.NewGuid(), a.End, end);
        var declaration = new ServiceSessionSetDeclaration(scope, start, end, Guid.NewGuid(), [a.SessionId, b.SessionId]);
        ServiceSessionCounterWindow?[] rows = [Row(b, 6, 21), Row(a, 4, 14)];
        var allowance = new ServiceSessionSetTimeAllowance(scope, start, end, ServiceTimeLimitKind.Finite, 30);
        switch (scenario)
        {
            case "exhausted": allowance = allowance with { LimitSeconds = 25 }; break;
            case "exceeded": allowance = allowance with { LimitSeconds = 20 }; break;
            case "zero-limit": allowance = allowance with { LimitSeconds = 0 }; break;
            case "empty": declaration = declaration with { SessionIds = [] }; rows = []; break;
            case "empty-zero": declaration = declaration with { SessionIds = [] }; rows = []; allowance = allowance with { LimitSeconds = 0 }; break;
            case "unlimited": allowance = allowance with { Kind = ServiceTimeLimitKind.Unlimited, LimitSeconds = null }; break;
            case "unknown": allowance = allowance with { Kind = ServiceTimeLimitKind.Unknown, LimitSeconds = null }; break;
            case "finite-missing": allowance = allowance with { LimitSeconds = null }; break;
            case "unlimited-with-limit": allowance = allowance with { Kind = ServiceTimeLimitKind.Unlimited }; break;
            case "unknown-with-limit": allowance = allowance with { Kind = ServiceTimeLimitKind.Unknown }; break;
            case "invalid-kind": allowance = allowance with { Kind = (ServiceTimeLimitKind)99 }; break;
            case "invalid-scope": allowance = allowance with { Scope = scope with { SubjectId = Guid.Empty } }; break;
            case "invalid-period": allowance = allowance with { PeriodEnd = start }; break;
            case "at-start": asOf = start; break;
            case "before-start": asOf = start.AddSeconds(-1); break;
            case "after-end": asOf = end.AddSeconds(1); break;
            case "offset": asOf = end.ToOffset(TimeSpan.FromHours(3)); break;
            case "within-period": allowance = allowance with { PeriodEnd = end.AddHours(1) }; break;
        }
        var result = ServiceSessionSetTimeBalance.Assess(allowance, asOf, declaration, rows);
        Assert.Equal(expected, result.State);
        Assert.Equal((ulong?)used, result.UsedSeconds);
        Assert.Equal((ulong?)remaining, result.RemainingSeconds);
        Assert.Equal((ulong?)excess, result.ExcessSeconds);
        Assert.Equal(used.HasValue ? SessionSetObservedTimeState.Observed : (SessionSetObservedTimeState?)null, result.UsageState);
    }

    [Theory]
    [InlineData("missing-declaration", SessionSetObservedTimeState.SessionEvidenceUnavailable)]
    [InlineData("missing-rows", SessionSetObservedTimeState.SessionEvidenceUnavailable)]
    [InlineData("missing-session", SessionSetObservedTimeState.SessionEvidenceUnavailable)]
    [InlineData("duplicate-session", SessionSetObservedTimeState.SessionEvidenceUnavailable)]
    [InlineData("wrong-window", SessionSetObservedTimeState.SessionEvidenceUnavailable)]
    [InlineData("foreign-scope", SessionSetObservedTimeState.SessionEvidenceUnavailable)]
    [InlineData("overlap", SessionSetObservedTimeState.Overlap)]
    [InlineData("missing-counters", SessionSetObservedTimeState.CounterEvidenceUnavailable)]
    [InlineData("reset", SessionSetObservedTimeState.CounterEvidenceUnavailable)]
    [InlineData("overflow", SessionSetObservedTimeState.Overflow)]
    public void UnavailableUsageNeverBecomesAUsableBalance(string scenario, SessionSetObservedTimeState expected)
    {
        var scope = new ServiceUsageScope(Guid.NewGuid(), Guid.NewGuid(), BackendKind.Pppoe, Guid.NewGuid());
        var start = DateTimeOffset.UnixEpoch;
        var end = start.AddHours(2);
        var a = new ServiceSessionIntervalEvidence(scope, Guid.NewGuid(), Guid.NewGuid(), start, start.AddHours(1));
        var b = new ServiceSessionIntervalEvidence(scope, Guid.NewGuid(), Guid.NewGuid(), a.End, end);
        ServiceSessionSetDeclaration? declaration = new(scope, start, end, Guid.NewGuid(), [a.SessionId, b.SessionId]);
        var ra = Row(a, 4, 14);
        var rb = Row(b, 6, 21);
        ServiceSessionCounterWindow?[]? rows = [ra, rb];
        switch (scenario)
        {
            case "missing-declaration": declaration = null; break;
            case "missing-rows": rows = null; break;
            case "missing-session": rows = [ra]; break;
            case "duplicate-session": rows = [ra, ra]; break;
            case "wrong-window": declaration = new(scope, start, end.AddSeconds(1), Guid.NewGuid(), [a.SessionId, b.SessionId]); break;
            case "foreign-scope": declaration = new(scope with { BackendId = Guid.NewGuid() }, start, end, Guid.NewGuid(), [a.SessionId, b.SessionId]); break;
            case "overlap": rows = [ra, Row(b with { Start = start.AddMinutes(59) }, 6, 21)]; break;
            case "missing-counters": rows = [ra, rb with { Samples = null }]; break;
            case "reset": rows = [ra, rb with { Samples = [rb.Samples![0], rb.Samples[1]! with { CounterLifetime = Guid.NewGuid() }] }]; break;
            case "overflow": rows = [Row(a, 0, ulong.MaxValue), Row(b, 0, 1)]; break;
        }
        foreach (var kind in new[] { ServiceTimeLimitKind.Finite, ServiceTimeLimitKind.Unlimited, ServiceTimeLimitKind.Unknown })
        {
            var allowance = new ServiceSessionSetTimeAllowance(scope, start, end, kind,
                kind == ServiceTimeLimitKind.Finite ? 30UL : null);
            var result = ServiceSessionSetTimeBalance.Assess(allowance, end, declaration, rows);
            Assert.Equal(SessionSetTimeBalanceState.UsageUnavailable, result.State);
            Assert.Equal(expected, result.UsageState);
            Assert.Null(result.UsedSeconds);
            Assert.Null(result.RemainingSeconds);
            Assert.Null(result.ExcessSeconds);
        }
    }

    [Fact]
    public void MaximumObservedSumAndFiniteAllowanceDoNotUnderflow()
    {
        var scope = new ServiceUsageScope(Guid.NewGuid(), Guid.NewGuid(), BackendKind.Pppoe, Guid.NewGuid());
        var start = DateTimeOffset.UnixEpoch;
        var end = start.AddHours(1);
        var a = new ServiceSessionIntervalEvidence(scope, Guid.NewGuid(), Guid.NewGuid(), start, end);
        var declaration = new ServiceSessionSetDeclaration(scope, start, end, Guid.NewGuid(), [a.SessionId]);
        var allowance = new ServiceSessionSetTimeAllowance(scope, start, end, ServiceTimeLimitKind.Finite, ulong.MaxValue - 1);
        var result = ServiceSessionSetTimeBalance.Assess(allowance, end, declaration, [Row(a, 0, ulong.MaxValue)]);
        Assert.Equal(SessionSetTimeBalanceState.Exceeded, result.State);
        Assert.Equal(ulong.MaxValue, result.UsedSeconds);
        Assert.Equal(0UL, result.RemainingSeconds);
        Assert.Equal(1UL, result.ExcessSeconds);
    }

    private static ServiceSessionCounterWindow Row(ServiceSessionIntervalEvidence interval, ulong first, ulong last)
    {
        var lifetime = Guid.NewGuid();
        return new(interval,
        [
            new(interval.Scope, interval.SessionId, lifetime, interval.Start!.Value, first),
            new(interval.Scope, interval.SessionId, lifetime, interval.End!.Value, last)
        ]);
    }
}
