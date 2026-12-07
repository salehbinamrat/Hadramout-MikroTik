namespace Hadramout.Core;

public enum SessionSetOverlap
{
    EvidenceUnavailable, Empty, SingleSession, PairwiseDisjoint, Overlap
}

public static class ServiceSessionSetOverlap
{
    // An explicit relationship within the supplied set, not a usage total or a billing policy.
    public static SessionSetOverlap Assess(ServiceUsageScope scope, DateTimeOffset windowStart,
        DateTimeOffset windowEnd, ServiceSessionSetDeclaration? declaration,
        IReadOnlyList<ServiceSessionIntervalEvidence?>? observations)
    {
        // Validate and classify the same snapshot without mutating the caller's collection.
        var snapshot = observations?.ToArray();
        if (ServiceSessionEvidenceCompleteness.Assess(scope, windowStart, windowEnd, declaration, snapshot) !=
            SessionEvidenceCompleteness.MatchesDeclaration || snapshot is null)
            return SessionSetOverlap.EvidenceUnavailable;

        if (snapshot.Length == 0)
            return SessionSetOverlap.Empty;
        if (snapshot.Length == 1)
            return SessionSetOverlap.SingleSession;

        // Completeness already verified each immutable row and its two half-open endpoints.
        Array.Sort(snapshot, (a, b) => Nullable.Compare(a!.Start, b!.Start));
        var previousEnd = snapshot[0]!.End!.Value;
        for (var i = 1; i < snapshot.Length; i++)
        {
            var current = snapshot[i]!;
            if (current.Start!.Value < previousEnd)
                return SessionSetOverlap.Overlap;
            previousEnd = current.End!.Value;
        }

        return SessionSetOverlap.PairwiseDisjoint;
    }
}
