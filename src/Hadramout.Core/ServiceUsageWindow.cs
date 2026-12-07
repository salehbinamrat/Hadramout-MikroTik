namespace Hadramout.Core;

public enum ServiceUsageWindowState
{
    InvalidWindow,
    BoundariesUnavailable,
    SampleUnavailable,
    ScopeMismatch,
    SegmentRejected,
    TotalOverflow,
    Observed
}

public sealed class ServiceUsageWindow
{
    private ServiceUsageWindow(ServiceUsageWindowState state, ulong? totalBytes = null,
        ServiceUsageDeltaState? segmentState = null)
    {
        State = state;
        TotalBytes = totalBytes;
        SegmentState = segmentState;
    }

    public ServiceUsageWindowState State { get; }
    public ulong? TotalBytes { get; }
    public ServiceUsageDeltaState? SegmentState { get; }

    // The caller supplies the intended scope and exact boundaries. Do not sort,
    // interpolate, drop an ambiguous sample, or return a partial usable total.
    // This is observed usage only, not a billing or entitlement decision.
    public static ServiceUsageWindow Compare(ServiceUsageScope scope, DateTimeOffset start, DateTimeOffset end,
        IReadOnlyList<ServiceUsageSample?> samples)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(samples);
        if (end <= start)
            return new(ServiceUsageWindowState.InvalidWindow);
        int count = samples.Count;
        if (count < 2 || samples[0] is not { } first || first.ObservedAt != start ||
            samples[count - 1] is not { } last || last.ObservedAt != end)
            return new(ServiceUsageWindowState.BoundariesUnavailable);

        ulong total = 0;
        var previous = first;
        if (previous.Scope != scope)
            return new(ServiceUsageWindowState.ScopeMismatch);
        for (int index = 1; index < count; index++)
        {
            if ((index == count - 1 ? last : samples[index]) is not { } current)
                return new(ServiceUsageWindowState.SampleUnavailable);
            if (current.Scope != scope)
                return new(ServiceUsageWindowState.ScopeMismatch);

            var segment = ServiceUsageDelta.Compare(previous, current);
            if (segment.State != ServiceUsageDeltaState.Observed || segment.TotalBytes is not ulong bytes)
                return new(ServiceUsageWindowState.SegmentRejected, segmentState: segment.State);
            if (total > ulong.MaxValue - bytes)
                return new(ServiceUsageWindowState.TotalOverflow);

            total += bytes;
            previous = current;
        }
        return new(ServiceUsageWindowState.Observed, total);
    }
}
