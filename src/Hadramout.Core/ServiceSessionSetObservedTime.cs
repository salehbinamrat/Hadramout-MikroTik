namespace Hadramout.Core;

public sealed record ServiceSessionCounterWindow(ServiceSessionIntervalEvidence? Interval,
    IReadOnlyList<ServiceConnectedTimeSample?>? Samples);

public enum SessionSetObservedTimeState
{
    SessionEvidenceUnavailable, Overlap, CounterEvidenceUnavailable, Overflow, Observed
}

public sealed class ServiceSessionSetObservedTime
{
    private ServiceSessionSetObservedTime(SessionSetObservedTimeState state, ulong? seconds = null)
    {
        State = state;
        Seconds = seconds;
    }

    public SessionSetObservedTimeState State { get; }
    public ulong? Seconds { get; }

    // Descriptive sum of supplied counter deltas, not elapsed time or a chargeable entitlement.
    // No result when intervals overlap, since no concurrent-session policy is assumed.
    public static ServiceSessionSetObservedTime Assess(ServiceUsageScope scope, DateTimeOffset windowStart,
        DateTimeOffset windowEnd, ServiceSessionSetDeclaration? declaration,
        IReadOnlyList<ServiceSessionCounterWindow?>? windows)
    {
        var snapshot = windows?.ToArray();
        var relation = ServiceSessionSetOverlap.Assess(scope, windowStart, windowEnd, declaration,
            snapshot?.Select(w => w?.Interval).ToArray());
        if (relation == SessionSetOverlap.EvidenceUnavailable || snapshot is null)
            return new(SessionSetObservedTimeState.SessionEvidenceUnavailable);
        if (relation == SessionSetOverlap.Overlap)
            return new(SessionSetObservedTimeState.Overlap);

        ulong total = 0;
        foreach (var row in snapshot)
        {
            if (row?.Interval is not { Start: DateTimeOffset start, End: DateTimeOffset end } interval ||
                row.Samples is not { } samples)
                return new(SessionSetObservedTimeState.CounterEvidenceUnavailable);
            var observed = ServiceConnectedTimeWindow.Compare(scope, interval.SessionId, start, end, samples.ToArray());
            if (observed.State != ServiceConnectedTimeWindowState.Observed || observed.Seconds is not ulong seconds)
                return new(SessionSetObservedTimeState.CounterEvidenceUnavailable);
            if (seconds > ulong.MaxValue - total)
                return new(SessionSetObservedTimeState.Overflow);
            total += seconds;
        }

        return new(SessionSetObservedTimeState.Observed, total);
    }
}
