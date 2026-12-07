namespace Hadramout.Core;

// These are explicit local allowance inputs, not interpretations of a RouterOS
// limit (a raw zero, empty value or missing property must not be normalized here).
public enum ServiceDataLimitKind { Unknown, Finite, Unlimited }

public sealed record ServiceDataAllowance(ServiceUsageScope Scope,
    DateTimeOffset PeriodStart, DateTimeOffset PeriodEnd,
    ServiceDataLimitKind LimitKind, ulong? LimitBytes);

public enum ServiceDataBalanceState
{
    InvalidAllowance,
    InvalidObservationTime,
    UsageUnavailable,
    LimitUnknown,
    Unlimited,
    Remaining,
    Exhausted,
    Exceeded
}

// A read-only projection for an explicitly supplied local allowance, not a
// decision to activate/disable a subscriber, charge money or infer effective policy.
public sealed class ServiceDataBalance
{
    private ServiceDataBalance(ServiceDataBalanceState state, ulong? used = null,
        ulong? remaining = null, ulong? excess = null,
        ServiceUsageWindowState? usageState = null, ServiceUsageDeltaState? segmentState = null)
    {
        State = state;
        UsedBytes = used;
        RemainingBytes = remaining;
        ExcessBytes = excess;
        UsageState = usageState;
        SegmentState = segmentState;
    }

    public ServiceDataBalanceState State { get; }
    public ulong? UsedBytes { get; }
    public ulong? RemainingBytes { get; }
    public ulong? ExcessBytes { get; }
    public ServiceUsageWindowState? UsageState { get; }
    public ServiceUsageDeltaState? SegmentState { get; }

    // Derive the observation using the allowance's own exact scope and start
    // instant; never accept a free-floating total or infer an absent baseline.
    public static ServiceDataBalance Assess(ServiceDataAllowance allowance, DateTimeOffset asOf,
        IReadOnlyList<ServiceUsageSample?> samples)
    {
        ArgumentNullException.ThrowIfNull(allowance);
        ArgumentNullException.ThrowIfNull(samples);
        if (allowance.Scope is not { } scope ||
            scope.RouterId == Guid.Empty || scope.BackendId == Guid.Empty || scope.SubjectId == Guid.Empty ||
            !Enum.IsDefined(scope.Kind) || allowance.PeriodEnd <= allowance.PeriodStart ||
            !Enum.IsDefined(allowance.LimitKind) ||
            (allowance.LimitKind == ServiceDataLimitKind.Finite) != allowance.LimitBytes.HasValue)
            return new(ServiceDataBalanceState.InvalidAllowance);

        if (asOf <= allowance.PeriodStart || asOf > allowance.PeriodEnd)
            return new(ServiceDataBalanceState.InvalidObservationTime);

        var usage = ServiceUsageWindow.Compare(scope, allowance.PeriodStart, asOf, samples);
        if (usage.State != ServiceUsageWindowState.Observed || usage.TotalBytes is not ulong used)
            return new(ServiceDataBalanceState.UsageUnavailable, usageState: usage.State,
                segmentState: usage.SegmentState);

        if (allowance.LimitKind == ServiceDataLimitKind.Unknown)
            return new(ServiceDataBalanceState.LimitUnknown, used, usageState: usage.State);
        if (allowance.LimitKind == ServiceDataLimitKind.Unlimited)
            return new(ServiceDataBalanceState.Unlimited, used, usageState: usage.State);

        ulong limit = allowance.LimitBytes!.Value;
        if (used > limit)
            return new(ServiceDataBalanceState.Exceeded, used, 0, used - limit, usage.State);
        if (used == limit)
            return new(ServiceDataBalanceState.Exhausted, used, 0, 0, usage.State);
        return new(ServiceDataBalanceState.Remaining, used, limit - used, 0, usage.State);
    }
}
