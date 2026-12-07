namespace Hadramout.Core;

// Supplied evidence for an explicitly observed interval, not a session's full lifetime.
// An upstream source must independently establish both membership and the boundaries.
public sealed record ServiceSessionIntervalEvidence(ServiceUsageScope Scope, Guid SessionId,
    Guid? MembershipEvidenceId, DateTimeOffset? Start, DateTimeOffset? End);

public enum ServiceSessionIntervalRelation
{
    InvalidRequest, ScopeMismatch, MembershipUnverified, SameSession,
    IntervalUnavailable, Disjoint, Overlap
}

public static class ServiceSessionInterval
{
    // Compares a pair only: no assertion that these are all the subject's sessions,
    // and no projection of session seconds, a billable interval, or allowance.
    public static ServiceSessionIntervalRelation Compare(ServiceUsageScope scope,
        DateTimeOffset windowStart, DateTimeOffset windowEnd,
        ServiceSessionIntervalEvidence? first, ServiceSessionIntervalEvidence? second)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (!ValidRequest(scope, windowStart, windowEnd))
            return ServiceSessionIntervalRelation.InvalidRequest;
        if (first is null || second is null)
            return ServiceSessionIntervalRelation.MembershipUnverified;
        if (first.Scope != scope || second.Scope != scope)
            return ServiceSessionIntervalRelation.ScopeMismatch;
        if (!HasMembership(first) || !HasMembership(second))
            return ServiceSessionIntervalRelation.MembershipUnverified;
        if (first.SessionId == second.SessionId)
            return ServiceSessionIntervalRelation.SameSession;

        if (first.Start is not DateTimeOffset aStart || first.End is not DateTimeOffset aEnd ||
            second.Start is not DateTimeOffset bStart || second.End is not DateTimeOffset bEnd ||
            !Within(aStart, aEnd, windowStart, windowEnd) || !Within(bStart, bEnd, windowStart, windowEnd))
            return ServiceSessionIntervalRelation.IntervalUnavailable;

        return aStart < bEnd && bStart < aEnd
            ? ServiceSessionIntervalRelation.Overlap
            : ServiceSessionIntervalRelation.Disjoint;
    }

    internal static bool ValidRequest(ServiceUsageScope scope, DateTimeOffset start, DateTimeOffset end) =>
        scope.RouterId != Guid.Empty && scope.BackendId != Guid.Empty &&
        scope.SubjectId != Guid.Empty && Enum.IsDefined(scope.Kind) && start < end;

    internal static bool HasMembership(ServiceSessionIntervalEvidence evidence) =>
        evidence.SessionId != Guid.Empty && evidence.MembershipEvidenceId is Guid id && id != Guid.Empty;

    internal static bool Within(DateTimeOffset start, DateTimeOffset end,
        DateTimeOffset windowStart, DateTimeOffset windowEnd) =>
        windowStart <= start && start < end && end <= windowEnd;
}
