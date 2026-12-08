namespace Hadramout.Core;

// Explicit local allowance for the exact supplied observation window. This
// projection intentionally rejects overlap rather than inventing a concurrent
// session charging policy. It does not authorize service or prove completeness
// of the source outside the supplied independent declaration.
public sealed record ServiceSessionSetTimeAllowance(ServiceUsageScope Scope,
    DateTimeOffset PeriodStart, DateTimeOffset PeriodEnd, ServiceTimeLimitKind Kind, ulong? LimitSeconds);

public enum SessionSetTimeBalanceState
{
    InvalidAllowance, InvalidObservationTime, UsageUnavailable,
    LimitUnknown, Unlimited, Remaining, Exhausted, Exceeded
}

public sealed class ServiceSessionSetTimeBalance
{
    private ServiceSessionSetTimeBalance(SessionSetTimeBalanceState state, ulong? used = null,
        ulong? remaining = null, ulong? excess = null, SessionSetObservedTimeState? usageState = null)
    {
        State = state;
        UsedSeconds = used;
        RemainingSeconds = remaining;
        ExcessSeconds = excess;
        UsageState = usageState;
    }

    public SessionSetTimeBalanceState State { get; }
    public ulong? UsedSeconds { get; }
    public ulong? RemainingSeconds { get; }
    public ulong? ExcessSeconds { get; }
    public SessionSetObservedTimeState? UsageState { get; }

    public static ServiceSessionSetTimeBalance Assess(ServiceSessionSetTimeAllowance allowance,
        DateTimeOffset asOf, ServiceSessionSetDeclaration? declaration,
        IReadOnlyList<ServiceSessionCounterWindow?>? windows)
    {
        ArgumentNullException.ThrowIfNull(allowance);
        if (allowance.Scope is not { } scope || scope.RouterId == Guid.Empty ||
            scope.BackendId == Guid.Empty || scope.SubjectId == Guid.Empty ||
            !Enum.IsDefined(scope.Kind) || !Enum.IsDefined(allowance.Kind) ||
            allowance.PeriodEnd <= allowance.PeriodStart ||
            (allowance.Kind == ServiceTimeLimitKind.Finite) != allowance.LimitSeconds.HasValue)
            return new(SessionSetTimeBalanceState.InvalidAllowance);
        if (asOf <= allowance.PeriodStart || asOf > allowance.PeriodEnd)
            return new(SessionSetTimeBalanceState.InvalidObservationTime);

        var observed = ServiceSessionSetObservedTime.Assess(scope, allowance.PeriodStart,
            asOf, declaration, windows);
        if (observed.State != SessionSetObservedTimeState.Observed || observed.Seconds is not ulong used)
            return new(SessionSetTimeBalanceState.UsageUnavailable, usageState: observed.State);

        if (allowance.Kind == ServiceTimeLimitKind.Unknown)
            return new(SessionSetTimeBalanceState.LimitUnknown, used, usageState: observed.State);
        if (allowance.Kind == ServiceTimeLimitKind.Unlimited)
            return new(SessionSetTimeBalanceState.Unlimited, used, usageState: observed.State);

        ulong limit = allowance.LimitSeconds!.Value;
        if (used > limit)
            return new(SessionSetTimeBalanceState.Exceeded, used, 0, used - limit, observed.State);
        if (used == limit)
            return new(SessionSetTimeBalanceState.Exhausted, used, 0, 0, observed.State);
        return new(SessionSetTimeBalanceState.Remaining, used, limit - used, 0, observed.State);
    }
}
