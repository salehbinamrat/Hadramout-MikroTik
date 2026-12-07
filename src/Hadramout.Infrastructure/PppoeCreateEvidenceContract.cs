namespace Hadramout.Infrastructure;

// Local model for future durable evidence. The consumed claim is unchanged.
// A bare acknowledgement is distinct from no acknowledgement; a positive
// observation without one is recovery evidence, never a synthetic receipt.
internal sealed record PppoeCreateEvidence(PppoeCreateDispatchClaim Claim,
    PppoeCreateWireReceipt? Acknowledgement, PppoeDisabledQualification? Observation);

internal static class PppoeCreateEvidenceContract
{
    internal static PppoeCreateEvidence RecordAcknowledgement(PppoeCreateDispatchClaim retained,
        PppoeCreateEvidence? current, PppoeCreateWireReceipt receipt)
    {
        if (receipt is null || !ValidReceipt(retained, receipt))
            throw Conflict();
        ValidateCurrent(retained, current);
        if (current is null) return new(retained, receipt, null);
        if (current.Acknowledgement != receipt) throw Conflict();
        return current;
    }

    internal static PppoeCreateEvidence RecordObservation(PppoeCreateDispatchClaim retained,
        PppoeCreateEvidence? current, PppoeDisabledQualification observation)
    {
        ValidateCurrent(retained, current);
        if (observation is null || !ValidObservation(retained, current?.Acknowledgement, observation))
            throw Conflict();
        if (current is null) return new(retained, null, observation);
        if (current.Observation is null) return current with { Observation = observation };
        if (current.Observation != observation) throw Conflict();
        return current;
    }

    // Preserve exact evidence and consumed-claim scope, independent of row order.
    // Call with the already validated retained claims in future restore code.
    internal static void RequireEquivalent(IReadOnlyCollection<PppoeCreateDispatchClaim> retained,
        IEnumerable<PppoeCreateEvidence> current, IEnumerable<PppoeCreateEvidence> candidate)
    {
        PppoeCreateDispatchClaim.RequireEquivalent(retained, retained);
        var claims = retained.ToDictionary(x => x.Intent.OperationId);
        var left = Index(current, claims);
        var right = Index(candidate, claims);
        if (left.Count != right.Count ||
            left.Any(x => !right.TryGetValue(x.Key, out var row) || row != x.Value))
            throw Conflict();
    }

    private static Dictionary<Guid, PppoeCreateEvidence> Index(IEnumerable<PppoeCreateEvidence> rows,
        Dictionary<Guid, PppoeCreateDispatchClaim> claims)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var result = new Dictionary<Guid, PppoeCreateEvidence>();
        foreach (var row in rows)
        {
            if (row is null || row.Claim is not { } claim ||
                !claims.TryGetValue(claim.Intent.OperationId, out var retained) ||
                !result.TryAdd(claim.Intent.OperationId, row)) throw Conflict();
            ValidateCurrent(retained, row);
        }
        return result;
    }

    private static void ValidateCurrent(PppoeCreateDispatchClaim retained, PppoeCreateEvidence? row)
    {
        ArgumentNullException.ThrowIfNull(retained);
        if (row is null) return;
        if (row.Claim != retained || (row.Acknowledgement is null && row.Observation is null) ||
            (row.Acknowledgement is { } receipt && !ValidReceipt(retained, receipt)) ||
            (row.Observation is { } observation && !ValidObservation(retained, row.Acknowledgement, observation)))
            throw Conflict();
    }

    private static bool ValidReceipt(PppoeCreateDispatchClaim retained, PppoeCreateWireReceipt receipt) =>
        retained is not null && receipt.Claim == retained && receipt.Outcome == PppoeCreateWireOutcome.Acknowledged &&
        (receipt.ReturnedId is null || UserManager6Records.IsOpaqueRemoteId(receipt.ReturnedId));

    private static bool ValidObservation(PppoeCreateDispatchClaim retained, PppoeCreateWireReceipt? receipt,
        PppoeDisabledQualification observation) =>
        observation.Claim == retained && observation.ObservedProfile == retained.Intent.ExpectedProfile &&
        observation.Account is { } account && UserManager6Records.IsOpaqueRemoteId(account.RemoteId) &&
        (receipt?.ReturnedId is { } id
            ? account.ReturnedIdMatched && account.RemoteId == id
            : !account.ReturnedIdMatched);

    private static InvalidOperationException Conflict() =>
        new("PPPoE creation evidence conflicts with the retained claim; explicit review required.");
}
