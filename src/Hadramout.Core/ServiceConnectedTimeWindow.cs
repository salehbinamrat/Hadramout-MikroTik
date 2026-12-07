namespace Hadramout.Core;

public enum ServiceConnectedTimeWindowState
{
    InvalidRequest, BoundariesUnavailable, SampleUnavailable,
    ScopeMismatch, SessionMismatch, SegmentRejected, TotalOverflow, Observed
}

public sealed class ServiceConnectedTimeWindow
{
    private ServiceConnectedTimeWindow(ServiceConnectedTimeWindowState state,
        ulong? seconds = null, ServiceConnectedTimeState? segmentState = null)
    {
        State = state;
        Seconds = seconds;
        SegmentState = segmentState;
    }

    public ServiceConnectedTimeWindowState State { get; }
    public ulong? Seconds { get; }
    public ServiceConnectedTimeState? SegmentState { get; }

    // An exact observation window for ONE proven session and counter lifetime.
    // Never sort, interpolate, assume wall-clock usage, or sum other sessions.
    public static ServiceConnectedTimeWindow Compare(ServiceUsageScope scope, Guid sessionId,
        DateTimeOffset start, DateTimeOffset end, IReadOnlyList<ServiceConnectedTimeSample?> samples)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(samples);
        if (scope.RouterId == Guid.Empty || scope.BackendId == Guid.Empty ||
            scope.SubjectId == Guid.Empty || !Enum.IsDefined(scope.Kind) ||
            sessionId == Guid.Empty || end <= start)
            return new(ServiceConnectedTimeWindowState.InvalidRequest);

        int count = samples.Count;
        if (count < 2 || samples[0] is not { } first || first.ObservedAt != start ||
            samples[count - 1] is not { } last || last.ObservedAt != end)
            return new(ServiceConnectedTimeWindowState.BoundariesUnavailable);
        if (first.Scope != scope)
            return new(ServiceConnectedTimeWindowState.ScopeMismatch);
        if (first.SessionId != sessionId)
            return new(ServiceConnectedTimeWindowState.SessionMismatch);

        ulong total = 0;
        var previous = first;
        for (int index = 1; index < count; index++)
        {
            if ((index == count - 1 ? last : samples[index]) is not { } current)
                return new(ServiceConnectedTimeWindowState.SampleUnavailable);
            if (current.Scope != scope)
                return new(ServiceConnectedTimeWindowState.ScopeMismatch);
            if (current.SessionId != sessionId)
                return new(ServiceConnectedTimeWindowState.SessionMismatch);
            var delta = ServiceConnectedTimeDelta.Compare(scope, previous, current);
            if (delta.State != ServiceConnectedTimeState.Observed || delta.Seconds is not ulong seconds)
                return new(ServiceConnectedTimeWindowState.SegmentRejected, segmentState: delta.State);
            if (total > ulong.MaxValue - seconds)
                return new(ServiceConnectedTimeWindowState.TotalOverflow);
            total += seconds;
            previous = current;
        }
        return new(ServiceConnectedTimeWindowState.Observed, total);
    }
}
