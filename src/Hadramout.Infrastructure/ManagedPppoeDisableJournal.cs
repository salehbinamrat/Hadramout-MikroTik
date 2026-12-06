using System.Runtime.Versioning;

namespace Hadramout.Infrastructure;

// Generation-bound local journal access only. No connection factory,
// credential handling, router dispatch or claim of physical router identity.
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
