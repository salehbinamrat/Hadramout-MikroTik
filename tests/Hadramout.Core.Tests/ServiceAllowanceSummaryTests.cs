using Hadramout.Core;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed class ServiceAllowanceSummaryTests
{
    private static readonly ServiceUsageScope Scope = new(Guid.NewGuid(), Guid.NewGuid(), BackendKind.Hotspot, Guid.NewGuid());
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch;
    private static readonly DateTimeOffset Now = Start.AddMinutes(5);
    private static readonly DateTimeOffset End = Now.AddMinutes(5);
    private static readonly ServiceDataAllowance Data = new(Scope, Start, End, ServiceDataLimitKind.Finite, 20);
    private static readonly ServiceSessionSetTimeAllowance Time = new(Scope, Start, End, ServiceTimeLimitKind.Finite, 80);
    private static readonly ServiceValidityAllowance Validity = new(Scope, ServiceValidityKind.FixedPeriod, Start, End);
    private static readonly ServiceUsageSample Baseline = new(Scope, Start, Guid.NewGuid(), 0, 0);

    [Fact]
    public void SummarizesBytesSecondsAndCalendarSeparately()
    {
        var result = Assess(Data, Time with { LimitSeconds = 25 }, Validity);
        Assert.Equal(Scope, result.Scope);
        Assert.Equal(Now, result.AsOf);
        Assert.Equal(Data, result.DataAllowanceInput);
        Assert.Equal(Time with { LimitSeconds = 25 }, result.TimeAllowanceInput);
        Assert.Equal(Validity, result.ValidityAllowanceInput);
        Assert.Equal(ServiceAllowanceComponentState.Evaluated, result.Data.State);
        Assert.Equal(ServiceDataBalanceState.Remaining, result.Data.Value!.State);
        Assert.Equal(5UL, result.Data.Value.RemainingBytes);
        Assert.Equal(ServiceAllowanceComponentState.Evaluated, result.Time.State);
        Assert.Equal(SessionSetTimeBalanceState.Exceeded, result.Time.Value!.State);
        Assert.Equal(5UL, result.Time.Value.ExcessSeconds);
        Assert.Equal(ServiceAllowanceComponentState.Evaluated, result.Validity.State);
        Assert.Equal(ServiceValidityState.WithinPeriod, result.Validity.Value!.State);
        Assert.Equal(TimeSpan.FromMinutes(5), result.Validity.Value.Remaining);
    }

    [Fact]
    public void MissingAllowancesAreNotInferred()
    {
        var result = Assess(null, null, null);
        Assert.Equal(ServiceAllowanceComponentState.MissingAllowance, result.Data.State);
        Assert.Equal(ServiceAllowanceComponentState.MissingAllowance, result.Time.State);
        Assert.Equal(ServiceAllowanceComponentState.MissingAllowance, result.Validity.State);
        Assert.Null(result.Data.Value);
        Assert.Null(result.Time.Value);
        Assert.Null(result.Validity.Value);
        Assert.Null(result.DataAllowanceInput);
        Assert.Null(result.TimeAllowanceInput);
        Assert.Null(result.ValidityAllowanceInput);
    }

    [Theory]
    [InlineData("router")]
    [InlineData("backend")]
    [InlineData("service")]
    [InlineData("subject")]
    public void EveryScopeCoordinateMustMatch(string mismatch)
    {
        var foreign = mismatch switch
        {
            "router" => Scope with { RouterId = Guid.NewGuid() },
            "backend" => Scope with { BackendId = Guid.NewGuid() },
            "service" => Scope with { Kind = BackendKind.Pppoe },
            _ => Scope with { SubjectId = Guid.NewGuid() }
        };
        var result = Assess(Data with { Scope = foreign }, Time with { Scope = foreign }, Validity with { Scope = foreign });
        Assert.Equal(ServiceAllowanceComponentState.ScopeMismatch, result.Data.State);
        Assert.Equal(ServiceAllowanceComponentState.ScopeMismatch, result.Time.State);
        Assert.Equal(ServiceAllowanceComponentState.ScopeMismatch, result.Validity.State);
        Assert.Null(result.Data.Value);
        Assert.Null(result.Time.Value);
        Assert.Null(result.Validity.Value);
        Assert.Null(result.DataAllowanceInput);
        Assert.Null(result.TimeAllowanceInput);
        Assert.Null(result.ValidityAllowanceInput);

        var mixed = Assess(Data, Time with { Scope = foreign }, Validity);
        Assert.Equal(5UL, mixed.Data.Value!.RemainingBytes);
        Assert.Equal(ServiceAllowanceComponentState.ScopeMismatch, mixed.Time.State);
        Assert.Equal(ServiceValidityState.WithinPeriod, mixed.Validity.Value!.State);
        Assert.Equal(Data, mixed.DataAllowanceInput);
        Assert.Null(mixed.TimeAllowanceInput);
        Assert.Equal(Validity, mixed.ValidityAllowanceInput);
    }

    [Fact]
    public void MissingSamplesAreIndependentOfKnownTimeAndUnknownCalendar()
    {
        var (_, declaration, rows) = Evidence();
        var result = ServiceAllowanceSummary.Assess(Scope, Now, Data, null, Time, declaration, rows,
            Validity with { Kind = ServiceValidityKind.Unknown, StartsAt = null, EndsAt = null });
        Assert.Equal(ServiceAllowanceComponentState.MissingEvidence, result.Data.State);
        Assert.Null(result.Data.Value);
        Assert.Equal(30UL, result.Time.Value!.UsedSeconds);
        Assert.Equal(ServiceValidityState.Unknown, result.Validity.Value!.State);
    }

    [Fact]
    public void OverlapDoesNotBecomeZeroTimeOrHideOtherObservations()
    {
        var result = Assess(Data, Time with { Kind = ServiceTimeLimitKind.Unlimited, LimitSeconds = null }, Validity, overlap: true);
        Assert.Equal(5UL, result.Data.Value!.RemainingBytes);
        Assert.Equal(SessionSetTimeBalanceState.UsageUnavailable, result.Time.Value!.State);
        Assert.Equal(SessionSetObservedTimeState.Overlap, result.Time.Value.UsageState);
        Assert.Null(result.Time.Value.UsedSeconds);
        Assert.Null(result.Time.Value.RemainingSeconds);
        Assert.Equal(ServiceValidityState.WithinPeriod, result.Validity.Value!.State);
    }

    [Fact]
    public void BadEvidenceAndInvalidAllowanceKeepTheirUnderlyingReasons()
    {
        var (_, declaration, rows) = Evidence();
        var result = ServiceAllowanceSummary.Assess(Scope, Now, Data, [Baseline],
            Time, declaration, rows, Validity with { EndsAt = Start });
        Assert.Equal(ServiceDataBalanceState.UsageUnavailable, result.Data.Value!.State);
        Assert.Null(result.Data.Value.UsedBytes);
        Assert.Equal(50UL, result.Time.Value!.RemainingSeconds);
        Assert.Equal(ServiceValidityState.InvalidAllowance, result.Validity.Value!.State);
    }

    [Fact]
    public void CommonInstantDoesNotRequireEqualAllowancePeriods()
    {
        var result = Assess(Data with { PeriodEnd = Now }, Time with { PeriodEnd = Now.AddDays(1) },
            Validity with { StartsAt = Now.AddSeconds(1) }, instant: Now.ToOffset(TimeSpan.FromHours(3)));
        Assert.Equal(Now, result.AsOf);
        Assert.Equal(5UL, result.Data.Value!.RemainingBytes);
        Assert.Equal(50UL, result.Time.Value!.RemainingSeconds);
        Assert.Equal(ServiceValidityState.NotStarted, result.Validity.Value!.State);
        Assert.Equal(TimeSpan.FromSeconds(1), result.Validity.Value.UntilStart);
    }

    [Fact]
    public void EmptyRequestedIdentityCannotProduceAPartialSummary()
    {
        Assert.Throws<ArgumentException>(() => ServiceAllowanceSummary.Assess(Scope with { SubjectId = Guid.Empty },
            Now, null, null, null, null, null, null));
    }

    [Fact]
    public void RetainsIndependentConfiguredPeriodsWithoutCallingThemEffectivePolicy()
    {
        var data = Data with { PeriodEnd = Now };
        var time = Time with { PeriodEnd = Now.AddDays(1) };
        var validity = Validity with { StartsAt = Now.AddSeconds(1) };
        var result = Assess(data, time, validity);
        Assert.Equal(data, result.DataAllowanceInput);
        Assert.Equal(time, result.TimeAllowanceInput);
        Assert.Equal(validity, result.ValidityAllowanceInput);
        Assert.Equal(ServiceValidityState.NotStarted, result.Validity.Value!.State);
    }

    [Fact]
    public void RetainsConfiguredLimitButDoesNotInventBalanceWhenEvidenceIsMissing()
    {
        var result = ServiceAllowanceSummary.Assess(Scope, Now, Data, null, Time, null, null, Validity);
        Assert.Equal(Data, result.DataAllowanceInput);
        Assert.Equal(Time, result.TimeAllowanceInput);
        Assert.Equal(ServiceAllowanceComponentState.MissingEvidence, result.Data.State);
        Assert.Null(result.Data.Value);
        Assert.Equal(SessionSetTimeBalanceState.UsageUnavailable, result.Time.Value!.State);
        Assert.Null(result.Time.Value.RemainingSeconds);
    }

    [Fact]
    public void InvalidSameScopeInputRemainsExplicitlyInvalid()
    {
        var badData = Data with { LimitBytes = null };
        var badTime = Time with { PeriodEnd = Start };
        var badValidity = Validity with { EndsAt = Start };
        var result = Assess(badData, badTime, badValidity);
        Assert.Equal(badData, result.DataAllowanceInput);
        Assert.Equal(badTime, result.TimeAllowanceInput);
        Assert.Equal(badValidity, result.ValidityAllowanceInput);
        Assert.Equal(ServiceDataBalanceState.InvalidAllowance, result.Data.Value!.State);
        Assert.Equal(SessionSetTimeBalanceState.InvalidAllowance, result.Time.Value!.State);
        Assert.Equal(ServiceValidityState.InvalidAllowance, result.Validity.Value!.State);
        Assert.Null(result.Data.Value.RemainingBytes);
        Assert.Null(result.Time.Value.RemainingSeconds);
        Assert.Null(result.Validity.Value.Remaining);
    }

    private static ServiceAllowanceSummary Assess(ServiceDataAllowance? data, ServiceSessionSetTimeAllowance? time,
        ServiceValidityAllowance? validity, bool overlap = false, DateTimeOffset? instant = null)
    {
        var (samples, declaration, rows) = Evidence(overlap);
        return ServiceAllowanceSummary.Assess(Scope, instant ?? Now, data, samples, time, declaration, rows, validity);
    }

    private static (ServiceUsageSample?[], ServiceSessionSetDeclaration, ServiceSessionCounterWindow?[]) Evidence(bool overlap = false)
    {
        var middle = Start.AddMinutes(2);
        var a = new ServiceSessionIntervalEvidence(Scope, Guid.NewGuid(), Guid.NewGuid(), Start, middle);
        var b = new ServiceSessionIntervalEvidence(Scope, Guid.NewGuid(), Guid.NewGuid(), overlap ? middle.AddSeconds(-1) : middle, Now);
        return ([Baseline, Baseline with { ObservedAt = Now, UploadedBytes = 5, DownloadedBytes = 10 }],
            new(Scope, Start, Now, Guid.NewGuid(), [a.SessionId, b.SessionId]), [Row(a, 8, 18), Row(b, 20, 40)]);
    }

    private static ServiceSessionCounterWindow Row(ServiceSessionIntervalEvidence interval, ulong first, ulong last)
    {
        var lifetime = Guid.NewGuid();
        return new(interval, [
            new(interval.Scope, interval.SessionId, lifetime, interval.Start!.Value, first),
            new(interval.Scope, interval.SessionId, lifetime, interval.End!.Value, last)
        ]);
    }
}
