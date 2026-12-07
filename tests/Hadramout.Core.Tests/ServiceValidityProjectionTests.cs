using Hadramout.Core;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed class ServiceValidityProjectionTests
{
    [Theory]
    [InlineData("before", ServiceValidityState.NotStarted, null, 60)]
    [InlineData("start", ServiceValidityState.WithinPeriod, 120, null)]
    [InlineData("middle", ServiceValidityState.WithinPeriod, 60, null)]
    [InlineData("last-minute", ServiceValidityState.WithinPeriod, 1, null)]
    [InlineData("end", ServiceValidityState.Ended, 0, null)]
    [InlineData("after", ServiceValidityState.Ended, 0, null)]
    [InlineData("offset-equivalent", ServiceValidityState.WithinPeriod, 60, null)]
    [InlineData("offset-boundary", ServiceValidityState.Ended, 0, null)]
    [InlineData("unknown", ServiceValidityState.Unknown, null, null)]
    [InlineData("unlimited", ServiceValidityState.Unlimited, null, null)]
    [InlineData("missing-start", ServiceValidityState.InvalidAllowance, null, null)]
    [InlineData("missing-end", ServiceValidityState.InvalidAllowance, null, null)]
    [InlineData("equal", ServiceValidityState.InvalidAllowance, null, null)]
    [InlineData("reversed", ServiceValidityState.InvalidAllowance, null, null)]
    [InlineData("unknown-with-date", ServiceValidityState.InvalidAllowance, null, null)]
    [InlineData("unlimited-with-date", ServiceValidityState.InvalidAllowance, null, null)]
    [InlineData("invalid-kind", ServiceValidityState.InvalidAllowance, null, null)]
    [InlineData("empty-router", ServiceValidityState.InvalidAllowance, null, null)]
    [InlineData("empty-backend", ServiceValidityState.InvalidAllowance, null, null)]
    [InlineData("empty-subject", ServiceValidityState.InvalidAllowance, null, null)]
    [InlineData("invalid-backend-kind", ServiceValidityState.InvalidAllowance, null, null)]
    [InlineData("other-router", ServiceValidityState.ScopeMismatch, null, null)]
    [InlineData("other-backend", ServiceValidityState.ScopeMismatch, null, null)]
    [InlineData("other-service", ServiceValidityState.ScopeMismatch, null, null)]
    [InlineData("other-subject", ServiceValidityState.ScopeMismatch, null, null)]
    public void OnlyExplicitScopedValidityProducesACalendarProjection(string scenario,
        ServiceValidityState expected, int? remainingMinutes, int? untilStartMinutes)
    {
        var scope = new ServiceUsageScope(Guid.NewGuid(), Guid.NewGuid(), BackendKind.Hotspot, Guid.NewGuid());
        var start = DateTimeOffset.UnixEpoch;
        var end = start.AddHours(2);
        var asOf = start.AddHours(1);
        var allowance = new ServiceValidityAllowance(scope, ServiceValidityKind.FixedPeriod, start, end);
        switch (scenario)
        {
            case "before": asOf = start.AddHours(-1); break;
            case "start": asOf = start; break;
            case "last-minute": asOf = end.AddMinutes(-1); break;
            case "end": asOf = end; break;
            case "after": asOf = end.AddHours(1); break;
            case "offset-equivalent": asOf = asOf.ToOffset(TimeSpan.FromHours(3)); break;
            case "offset-boundary": asOf = end.ToOffset(TimeSpan.FromHours(-5)); break;
            case "unknown": allowance = allowance with { Kind = ServiceValidityKind.Unknown, StartsAt = null, EndsAt = null }; break;
            case "unlimited": allowance = allowance with { Kind = ServiceValidityKind.Unlimited, StartsAt = null, EndsAt = null }; break;
            case "missing-start": allowance = allowance with { StartsAt = null }; break;
            case "missing-end": allowance = allowance with { EndsAt = null }; break;
            case "equal": allowance = allowance with { EndsAt = start }; break;
            case "reversed": allowance = allowance with { EndsAt = start.AddSeconds(-1) }; break;
            case "unknown-with-date": allowance = allowance with { Kind = ServiceValidityKind.Unknown, EndsAt = null }; break;
            case "unlimited-with-date": allowance = allowance with { Kind = ServiceValidityKind.Unlimited, StartsAt = null }; break;
            case "invalid-kind": allowance = allowance with { Kind = (ServiceValidityKind)99 }; break;
            case "empty-router": allowance = allowance with { Scope = scope with { RouterId = Guid.Empty } }; break;
            case "empty-backend": allowance = allowance with { Scope = scope with { BackendId = Guid.Empty } }; break;
            case "empty-subject": allowance = allowance with { Scope = scope with { SubjectId = Guid.Empty } }; break;
            case "invalid-backend-kind": allowance = allowance with { Scope = scope with { Kind = (BackendKind)99 } }; break;
            case "other-router": scope = scope with { RouterId = Guid.NewGuid() }; break;
            case "other-backend": scope = scope with { BackendId = Guid.NewGuid() }; break;
            case "other-service": scope = scope with { Kind = BackendKind.Pppoe }; break;
            case "other-subject": scope = scope with { SubjectId = Guid.NewGuid() }; break;
        }
        var result = ServiceValidityProjection.Assess(allowance, scope, asOf);
        Assert.Equal(expected, result.State);
        Assert.Equal(remainingMinutes is int r ? TimeSpan.FromMinutes(r) : (TimeSpan?)null, result.Remaining);
        Assert.Equal(untilStartMinutes is int u ? TimeSpan.FromMinutes(u) : (TimeSpan?)null, result.UntilStart);
    }

    [Fact]
    public void MaximumRepresentablePeriodDoesNotOverflow()
    {
        var scope = new ServiceUsageScope(Guid.NewGuid(), Guid.NewGuid(), BackendKind.Pppoe, Guid.NewGuid());
        var allowance = new ServiceValidityAllowance(scope, ServiceValidityKind.FixedPeriod,
            DateTimeOffset.MinValue, DateTimeOffset.MaxValue);
        var result = ServiceValidityProjection.Assess(allowance, scope, DateTimeOffset.MinValue);
        Assert.Equal(ServiceValidityState.WithinPeriod, result.State);
        Assert.Equal(DateTimeOffset.MaxValue - DateTimeOffset.MinValue, result.Remaining);
    }
}
