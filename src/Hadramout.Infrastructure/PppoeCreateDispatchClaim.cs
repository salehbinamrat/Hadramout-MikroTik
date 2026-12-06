namespace Hadramout.Infrastructure;

// Pure one-shot claim contract. A claim is not a remote write permit until a
// future durable transaction commits it and the managed dispatcher owns it.
// Every retained claim is indeterminate; it can never be reset or replayed.
internal sealed record PppoeCreateDispatchClaim
{
    internal PppoeCreateIntent Intent { get; }
    internal Guid ClaimId { get; }

    private PppoeCreateDispatchClaim(PppoeCreateIntent intent, Guid claimId)
    {
        Intent = intent;
        ClaimId = claimId;
    }

    internal static PppoeCreateDispatchClaim Claim(PppoeCreateIntent retained,
        PppoeCreateIntent fresh, Guid claimId, IEnumerable<PppoeCreateDispatchClaim> history)
    {
        ArgumentNullException.ThrowIfNull(retained);
        ArgumentNullException.ThrowIfNull(fresh);
        if (claimId == Guid.Empty || retained != fresh) throw Conflict();
        var rows = ValidateHistory(history);
        if (rows.Any(x => x.Intent.OperationId == retained.OperationId ||
            x.ClaimId == claimId || ScopeConflicts(x.Intent, retained))) throw Conflict();
        return new(retained, claimId);
    }

    // A restored snapshot must preserve every exact claim; an earlier snapshot
    // must never remove a claim and make another dispatch possible.
    internal static void RequireEquivalent(IEnumerable<PppoeCreateDispatchClaim> current,
        IEnumerable<PppoeCreateDispatchClaim> candidate)
    {
        var left = ValidateHistory(current);
        var right = ValidateHistory(candidate);
        if (!left.OrderBy(x => x.Intent.OperationId).SequenceEqual(
            right.OrderBy(x => x.Intent.OperationId))) throw Conflict();
    }

    private static PppoeCreateDispatchClaim[] ValidateHistory(
        IEnumerable<PppoeCreateDispatchClaim> history)
    {
        ArgumentNullException.ThrowIfNull(history);
        var rows = history.ToArray();
        var ids = new HashSet<Guid>();
        var operations = new HashSet<Guid>();
        var accepted = new List<PppoeCreateDispatchClaim>();
        foreach (var row in rows)
        {
            if (row is null || row.Intent is null || row.ClaimId == Guid.Empty ||
                !ids.Add(row.ClaimId) || !operations.Add(row.Intent.OperationId) ||
                accepted.Any(x => ScopeConflicts(x.Intent, row.Intent))) throw Conflict();
            accepted.Add(row);
        }
        return rows;
    }

    private static bool ScopeConflicts(PppoeCreateIntent a, PppoeCreateIntent b)
    {
        bool sameRouter = a.Target.RouterId == b.Target.RouterId;
        bool sameEndpoint = a.Target.Host == b.Target.Host && a.Target.Port == b.Target.Port;
        return sameRouter != sameEndpoint || (sameRouter &&
            string.Equals(a.Username, b.Username, StringComparison.OrdinalIgnoreCase));
    }

    // Observations are diagnostic only: even a matching disabled PPPoE record
    // cannot prove that this particular operation created it. Missing records,
    // incomplete reads and conflicts likewise never authorize a retry.
    internal PppoeCreateRecoveryFinding Assess(OrdinaryApiTarget? observedTarget,
        string? observedName, bool complete, PppoeLocalAccount? account,
        PppoeLocalProfile? profile)
    {
        if (!Intent.Target.Equals(observedTarget) || observedName != Intent.Username)
            return PppoeCreateRecoveryFinding.ScopeMismatch;
        if (!complete) return PppoeCreateRecoveryFinding.Incomplete;
        if (account is null) return profile is null || profile == Intent.ExpectedProfile
            ? PppoeCreateRecoveryFinding.NoVisibleAccount
            : PppoeCreateRecoveryFinding.ConflictingObservation;
        if (account.Username != Intent.Username || account.Profile != Intent.ExpectedProfile.Name ||
            account.Service != "pppoe" || !account.Disabled ||
            !UserManager6Records.IsOpaqueRemoteId(account.RemoteId) ||
            profile != Intent.ExpectedProfile)
            return PppoeCreateRecoveryFinding.ConflictingObservation;
        return PppoeCreateRecoveryFinding.MatchingButUnattributed;
    }

    private static InvalidOperationException Conflict() =>
        new("PPPoE create dispatch claim conflicts; never replay, explicit review required.");
}

internal enum PppoeCreateRecoveryFinding
{
    Incomplete,
    ScopeMismatch,
    NoVisibleAccount,
    ConflictingObservation,
    MatchingButUnattributed
}
