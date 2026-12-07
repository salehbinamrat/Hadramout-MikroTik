namespace Hadramout.Core;

// A single-session allowance projection only. Subscriber-wide budgets
// require a separate verified aggregation and explicit concurrent-session policy.
public enum ServiceTimeLimitKind { Unknown, Finite, Unlimited }
public sealed record ServiceSessionTimeAllowance(ServiceUsageScope Scope, Guid SessionId,
    DateTimeOffset PeriodStart, DateTimeOffset PeriodEnd, ServiceTimeLimitKind Kind, ulong? LimitSeconds);

public enum ServiceSessionTimeBalanceState
{
    InvalidAllowance, InvalidObservationTime, UsageUnavailable,
    LimitUnknown, Unlimited, Remaining, Exhausted, Exceeded
}

public sealed class ServiceSessionTimeBalance
{
    private ServiceSessionTimeBalance(ServiceSessionTimeBalanceState state, ulong? used = null,
        ulong? remaining = null, ulong? excess = null,
        ServiceConnectedTimeWindowState? windowState = null, ServiceConnectedTimeState? segmentState = null)
    {
        State = state;
        UsedSeconds = used;
        RemainingSeconds = remaining;
        ExcessSeconds = excess;
        WindowState = windowState;
        SegmentState = segmentState;
    }

    public ServiceSessionTimeBalanceState State { get; }
    public ulong? UsedSeconds { get; }
    public ulong? RemainingSeconds { get; }
    public ulong? ExcessSeconds { get; }
    public ServiceConnectedTimeWindowState? WindowState { get; }
    public ServiceConnectedTimeState? SegmentState { get; }

    public static ServiceSessionTimeBalance Assess(ServiceSessionTimeAllowance allowance, DateTimeOffset asOf,
        IReadOnlyList<ServiceConnectedTimeSample?> samples)
    {
        ArgumentNullException.ThrowIfNull(allowance);
        ArgumentNullException.ThrowIfNull(samples);
        if (allowance.Scope is not { } scope || scope.RouterId == Guid.Empty ||
            scope.BackendId == Guid.Empty || scope.SubjectId == Guid.Empty ||
            !Enum.IsDefined(scope.Kind) || allowance.SessionId == Guid.Empty ||
            allowance.PeriodEnd <= allowance.PeriodStart || !Enum.IsDefined(allowance.Kind) ||
            (allowance.Kind == ServiceTimeLimitKind.Finite) != allowance.LimitSeconds.HasValue)
            return new(ServiceSessionTimeBalanceState.InvalidAllowance);
        if (asOf <= allowance.PeriodStart || asOf > allowance.PeriodEnd)
            return new(ServiceSessionTimeBalanceState.InvalidObservationTime);

        var window = ServiceConnectedTimeWindow.Compare(scope, allowance.SessionId,
            allowance.PeriodStart, asOf, samples);
        if (window.State != ServiceConnectedTimeWindowState.Observed || window.Seconds is not ulong used)
            return new(ServiceSessionTimeBalanceState.UsageUnavailable,
                windowState: window.State, segmentState: window.SegmentState);
        if (allowance.Kind == ServiceTimeLimitKind.Unknown)
            return new(ServiceSessionTimeBalanceState.LimitUnknown, used, windowState: window.State);
        if (allowance.Kind == ServiceTimeLimitKind.Unlimited)
            return new(ServiceSessionTimeBalanceState.Unlimited, used, windowState: window.State);

        ulong limit = allowance.LimitSeconds!.Value;
        if (used > limit)
            return new(ServiceSessionTimeBalanceState.Exceeded, used, 0, used - limit, window.State);
        if (used == limit)
            return new(ServiceSessionTimeBalanceState.Exhausted, used, 0, 0, window.State);
        return new(ServiceSessionTimeBalanceState.Remaining, used, limit - used, 0, window.State);
    }
}
