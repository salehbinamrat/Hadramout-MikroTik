using System.Runtime.Versioning;

namespace Hadramout.Infrastructure;

// Generation-bound journal access and ordinary API diagnostic readback only.
// No remote dispatch, credential persistence or claim of physical router identity.
// A local state transition does not authorize a remote operation.
[SupportedOSPlatform("windows")]
internal sealed class ManagedPppoeDisableJournal(ManagedDatabaseSession session)
{
    internal PppoeDisableJournalRow Prepare(Guid expectedGeneration, PppoeDisableIntent intent,
        CancellationToken cancellationToken = default) =>
        Run(expectedGeneration, cancellationToken, store => store.Prepare(intent));

    internal PppoeDisableJournalRow? Read(Guid expectedGeneration, Guid operationId,
        CancellationToken cancellationToken = default) =>
        Run(expectedGeneration, cancellationToken, store => store.Read(operationId));

    internal bool TryAdvance(Guid expectedGeneration, PppoeDisableJournalRow expected,
        PppoeDisableIntentState next, CancellationToken cancellationToken = default) =>
        Run(expectedGeneration, cancellationToken, store => store.TryAdvance(expected, next));

    internal async Task<PppoeDisableReviewState> ReviewAsync(Guid expectedGeneration,
        Guid operationId, ReadOnlyMemory<byte> username, ReadOnlyMemory<byte> password,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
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

    private T Run<T>(Guid expectedGeneration, CancellationToken cancellationToken,
        Func<PppoeDisableJournalStore, T> operation)
    {
        ArgumentNullException.ThrowIfNull(session);
        cancellationToken.ThrowIfCancellationRequested();
        using var lease = session.AcquireQualificationOperation(expectedGeneration);
        cancellationToken.ThrowIfCancellationRequested();
        // The generation remains held until all synchronous database work and
        // transaction disposal finish. Do not cancel after a possible commit:
        // the caller must receive its actual local result rather than retry it.
        return operation(new PppoeDisableJournalStore(session.DatabasePath));
    }
}
