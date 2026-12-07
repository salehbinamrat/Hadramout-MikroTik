namespace Hadramout.Core;

// An independently supplied declaration of the sessions observed for this exact scope/window.
// The model checks consistency with the declaration, not the authenticity of its source.
public sealed record ServiceSessionSetDeclaration(ServiceUsageScope Scope, DateTimeOffset Start,
    DateTimeOffset End, Guid EvidenceId, IReadOnlyList<Guid>? SessionIds);

public enum SessionEvidenceCompleteness
{
    InvalidRequest, DeclarationUnavailable, ObservationMismatch, MatchesDeclaration
}

public static class ServiceSessionEvidenceCompleteness
{
    public static SessionEvidenceCompleteness Assess(ServiceUsageScope scope, DateTimeOffset windowStart,
        DateTimeOffset windowEnd, ServiceSessionSetDeclaration? declaration,
        IReadOnlyList<ServiceSessionIntervalEvidence?>? observations)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (!ServiceSessionInterval.ValidRequest(scope, windowStart, windowEnd))
            return SessionEvidenceCompleteness.InvalidRequest;

        if (declaration is null || declaration.Scope != scope || declaration.Start != windowStart ||
            declaration.End != windowEnd || declaration.EvidenceId == Guid.Empty || declaration.SessionIds is null)
            return SessionEvidenceCompleteness.DeclarationUnavailable;

        var remaining = new HashSet<Guid>();
        foreach (var id in declaration.SessionIds)
            if (id == Guid.Empty || !remaining.Add(id))
                return SessionEvidenceCompleteness.DeclarationUnavailable;

        if (observations is null || observations.Count != remaining.Count)
            return SessionEvidenceCompleteness.ObservationMismatch;
        foreach (var observation in observations)
        {
            if (observation is null || observation.Scope != scope || !ServiceSessionInterval.HasMembership(observation) ||
                observation.Start is not DateTimeOffset start || observation.End is not DateTimeOffset end ||
                !ServiceSessionInterval.Within(start, end, windowStart, windowEnd) ||
                !remaining.Remove(observation.SessionId))
                return SessionEvidenceCompleteness.ObservationMismatch;
        }

        return remaining.Count == 0
            ? SessionEvidenceCompleteness.MatchesDeclaration
            : SessionEvidenceCompleteness.ObservationMismatch;
    }
}
