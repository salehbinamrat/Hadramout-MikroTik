namespace Hadramout.Core;

// Local identities for the exact source of a counter. None of these
// identifies an account by display name or allows cross-service aggregation.
public sealed record ServiceUsageScope(Guid RouterId, Guid BackendId, BackendKind Kind, Guid SubjectId);

public sealed record ServiceUsageSample(ServiceUsageScope Scope, DateTimeOffset ObservedAt,
    Guid? CounterLifetime, ulong? UploadedBytes, ulong? DownloadedBytes);

public enum ServiceUsageDeltaState
{
    ScopeMismatch,
    Unordered,
    ContinuityUnverified,
    CounterUnavailable,
    CounterDecreased,
    TotalOverflow,
    Observed
}

public sealed record ServiceUsageDelta(ServiceUsageDeltaState State, ulong? TotalBytes = null)
{
    // CounterLifetime must be established by the source adapter. A generated
    // placeholder, equal username or monotone reading cannot establish it.
    // Result is a local observation, not billing, entitlement, or quota.
    public static ServiceUsageDelta Compare(ServiceUsageSample previous, ServiceUsageSample current)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(current);
        if (previous.Scope is not { } scope || scope != current.Scope ||
            scope.RouterId == Guid.Empty || scope.BackendId == Guid.Empty || scope.SubjectId == Guid.Empty ||
            !Enum.IsDefined(scope.Kind))
            return new(ServiceUsageDeltaState.ScopeMismatch);
        if (current.ObservedAt <= previous.ObservedAt)
            return new(ServiceUsageDeltaState.Unordered);
        if (previous.CounterLifetime is not Guid lifetime || lifetime == Guid.Empty || lifetime != current.CounterLifetime)
            return new(ServiceUsageDeltaState.ContinuityUnverified);
        if (previous.UploadedBytes is not ulong oldUp || previous.DownloadedBytes is not ulong oldDown ||
            current.UploadedBytes is not ulong newUp || current.DownloadedBytes is not ulong newDown)
            return new(ServiceUsageDeltaState.CounterUnavailable);
        if (newUp < oldUp || newDown < oldDown)
            return new(ServiceUsageDeltaState.CounterDecreased);
        ulong up = newUp - oldUp;
        ulong down = newDown - oldDown;
        return up > ulong.MaxValue - down
            ? new(ServiceUsageDeltaState.TotalOverflow)
            : new(ServiceUsageDeltaState.Observed, up + down);
    }
}
