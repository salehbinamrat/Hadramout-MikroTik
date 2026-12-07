namespace Hadramout.Core;

// SessionId and CounterLifetime require source evidence, not a generated guess.
public sealed record ServiceConnectedTimeSample(ServiceUsageScope Scope, Guid SessionId,
    Guid? CounterLifetime, DateTimeOffset ObservedAt, ulong? ConnectedSeconds);

public enum ServiceConnectedTimeState
{
    InvalidScope, ScopeMismatch, SessionUnverified, SessionMismatch, Unordered,
    ContinuityUnverified, CounterUnavailable, CounterDecreased, Observed
}

public sealed class ServiceConnectedTimeDelta
{
    private ServiceConnectedTimeDelta(ServiceConnectedTimeState state, ulong? seconds = null)
    {
        State = state;
        Seconds = seconds;
    }

    public ServiceConnectedTimeState State { get; }
    public ulong? Seconds { get; }

    // This is an observed counter difference, not elapsed wall-clock time,
    // subscriber-wide usage, a remaining allowance or a disconnect decision.
    public static ServiceConnectedTimeDelta Compare(ServiceUsageScope scope,
        ServiceConnectedTimeSample previous, ServiceConnectedTimeSample current)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(current);
        if (scope.RouterId == Guid.Empty || scope.BackendId == Guid.Empty ||
            scope.SubjectId == Guid.Empty || !Enum.IsDefined(scope.Kind))
            return new(ServiceConnectedTimeState.InvalidScope);
        if (previous.Scope != scope || current.Scope != scope)
            return new(ServiceConnectedTimeState.ScopeMismatch);
        if (previous.SessionId == Guid.Empty || current.SessionId == Guid.Empty)
            return new(ServiceConnectedTimeState.SessionUnverified);
        if (previous.SessionId != current.SessionId)
            return new(ServiceConnectedTimeState.SessionMismatch);
        if (current.ObservedAt <= previous.ObservedAt)
            return new(ServiceConnectedTimeState.Unordered);
        if (previous.CounterLifetime is not Guid lifetime || lifetime == Guid.Empty || current.CounterLifetime != lifetime)
            return new(ServiceConnectedTimeState.ContinuityUnverified);
        if (previous.ConnectedSeconds is not ulong before || current.ConnectedSeconds is not ulong after)
            return new(ServiceConnectedTimeState.CounterUnavailable);
        if (after < before)
            return new(ServiceConnectedTimeState.CounterDecreased);
        return new(ServiceConnectedTimeState.Observed, after - before);
    }
}
