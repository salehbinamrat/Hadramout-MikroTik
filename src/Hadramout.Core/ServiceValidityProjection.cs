namespace Hadramout.Core;

// Explicit calendar validity only. This does not measure connected time,
// interpret device fields, select a first-login instant or authorize access.
public enum ServiceValidityKind { Unknown, FixedPeriod, Unlimited }

public sealed record ServiceValidityAllowance(ServiceUsageScope Scope,
    ServiceValidityKind Kind, DateTimeOffset? StartsAt, DateTimeOffset? EndsAt);

public enum ServiceValidityState
{
    InvalidAllowance,
    ScopeMismatch,
    Unknown,
    Unlimited,
    NotStarted,
    WithinPeriod,
    Ended
}

public sealed class ServiceValidityProjection
{
    private ServiceValidityProjection(ServiceValidityState state,
        TimeSpan? remaining = null, TimeSpan? untilStart = null)
    {
        State = state;
        Remaining = remaining;
        UntilStart = untilStart;
    }

    public ServiceValidityState State { get; }
    // Remaining is the wall-clock interval within a fixed validity period,
    // not an uptime quota. Unknown or not-started validity has no balance.
    public TimeSpan? Remaining { get; }
    public TimeSpan? UntilStart { get; }

    public static ServiceValidityProjection Assess(ServiceValidityAllowance allowance,
        ServiceUsageScope requestedScope, DateTimeOffset asOf)
    {
        ArgumentNullException.ThrowIfNull(allowance);
        ArgumentNullException.ThrowIfNull(requestedScope);
        if (allowance.Scope is not { } scope || scope.RouterId == Guid.Empty ||
            scope.BackendId == Guid.Empty || scope.SubjectId == Guid.Empty ||
            !Enum.IsDefined(scope.Kind) || !Enum.IsDefined(allowance.Kind))
            return new(ServiceValidityState.InvalidAllowance);

        if (allowance.Kind == ServiceValidityKind.FixedPeriod)
        {
            if (allowance.StartsAt is not DateTimeOffset start ||
                allowance.EndsAt is not DateTimeOffset end || end <= start)
                return new(ServiceValidityState.InvalidAllowance);
        }
        else if (allowance.StartsAt.HasValue || allowance.EndsAt.HasValue)
            return new(ServiceValidityState.InvalidAllowance);

        if (scope != requestedScope)
            return new(ServiceValidityState.ScopeMismatch);
        if (allowance.Kind == ServiceValidityKind.Unknown)
            return new(ServiceValidityState.Unknown);
        if (allowance.Kind == ServiceValidityKind.Unlimited)
            return new(ServiceValidityState.Unlimited);

        // DateTimeOffset comparisons and subtraction use absolute instants.
        // A fixed period is half-open: [start, end).
        DateTimeOffset starts = allowance.StartsAt!.Value;
        DateTimeOffset ends = allowance.EndsAt!.Value;
        if (asOf < starts)
            return new(ServiceValidityState.NotStarted, untilStart: starts - asOf);
        if (asOf >= ends)
            return new(ServiceValidityState.Ended, TimeSpan.Zero);
        return new(ServiceValidityState.WithinPeriod, ends - asOf);
    }
}
