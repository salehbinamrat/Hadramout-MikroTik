namespace Hadramout.Infrastructure;

// Generation-bound local preparation and diagnostic readback only.
// No dispatch, state advancement, credential persistence or UI activation.
// The recorded ordinary API endpoint is not authenticated physical identity.
internal sealed class ManagedPppoeDisableReview
{
    private readonly ManagedDatabaseSession session;

    internal ManagedPppoeDisableReview(ManagedDatabaseSession session) =>
        this.session = session ?? throw new ArgumentNullException(nameof(session));

    internal PppoeDisableJournalRow Prepare(Guid expectedGeneration, PppoeDisableIntent intent)
    {
        using var lease = session.AcquireQualificationOperation(expectedGeneration);
        return new PppoeDisableJournalStore(session.DatabasePath).Prepare(intent);
    }

    internal PppoeDisableJournalRow? Read(Guid expectedGeneration, Guid operationId)
    {
        using var lease = session.AcquireQualificationOperation(expectedGeneration);
        return new PppoeDisableJournalStore(session.DatabasePath).Read(operationId);
    }

    internal async Task<PppoeDisableReviewState> ReviewAsync(Guid expectedGeneration,
        Guid operationId, ReadOnlyMemory<byte> username, ReadOnlyMemory<byte> password,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var lease = session.AcquireQualificationOperation(expectedGeneration);
        var store = new PppoeDisableJournalStore(session.DatabasePath);
        var before = store.Read(operationId) ?? throw Conflict();
        cancellationToken.ThrowIfCancellationRequested();
        if (before.State == PppoeDisableIntentState.Prepared)
            return PppoeDisableReviewState.NoDispatchRecorded;

        // Reconstruct the exact expected identity from retained local data.
        // This is not a new preflight, proof of dispatch or new authorization.
        var intent = PppoeDisableIntent.Prepare(before.OperationId, before.RouterId,
            before.Host, before.Port, new(PppoeDisablePreflightState.NoVisibleSessionConflict,
                new(before.RemoteId, before.Username, before.ProfileName, "pppoe", false)));
        var observation = await RouterLocalApiCheck.ReadPppoeDisableObservationAsync(
            intent, username, password, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (store.Read(operationId) != before) throw Conflict();
        cancellationToken.ThrowIfCancellationRequested();
        return PppoeDisableReconciliation.Classify(intent, before.State, observation);
    }

    private static InvalidOperationException Conflict() =>
        new("PPPoE retained operation is missing or changed; explicit review required.");
}
