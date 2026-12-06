using System.Runtime.Versioning;

namespace Hadramout.Infrastructure;

// Explicit local ordinary API enrollment and journal binding only.
// No network contact, credential storage, protocol fallback or dispatch.
// The local target does not establish authenticated physical router identity.
[SupportedOSPlatform("windows")]
internal sealed class ManagedOrdinaryApiTargets(ManagedDatabaseSession session)
{
    internal bool Enroll(Guid expectedGeneration, OrdinaryApiTarget target,
        CancellationToken cancellationToken = default) =>
        Run(expectedGeneration, cancellationToken, path => new OrdinaryApiTargetStore(path).Enroll(target));

    internal OrdinaryApiTarget? Read(Guid expectedGeneration, Guid routerId,
        CancellationToken cancellationToken = default) =>
        Run(expectedGeneration, cancellationToken, path => new OrdinaryApiTargetStore(path).Read(routerId));

    internal PppoeDisableJournalRow PrepareDisable(Guid expectedGeneration, PppoeDisableIntent intent,
        CancellationToken cancellationToken = default) =>
        Run(expectedGeneration, cancellationToken, path =>
        {
            ArgumentNullException.ThrowIfNull(intent);
            RequireBound(path, PppoeDisableJournalRow.FromIntent(intent));
            cancellationToken.ThrowIfCancellationRequested();
            // Immutable enrollment and SQL cross-scope guards protect the write.
            // A local prepared row is not evidence of a fresh remote preflight.
            return new PppoeDisableJournalStore(path).Prepare(intent);
        });

    internal PppoeDisableJournalRow? ReadBoundDisable(Guid expectedGeneration, Guid operationId,
        CancellationToken cancellationToken = default) =>
        Run(expectedGeneration, cancellationToken, path =>
        {
            var row = new PppoeDisableJournalStore(path).Read(operationId);
            if (row is not null) RequireBound(path, row);
            cancellationToken.ThrowIfCancellationRequested();
            return row;
        });

    private static void RequireBound(string path, PppoeDisableJournalRow row)
    {
        var target = new OrdinaryApiTargetStore(path).Read(row.RouterId)
            ?? throw new InvalidOperationException("Explicit ordinary API enrollment required.");
        OrdinaryApiTargetContract.RequireJournalScope(target, row);
    }

    private T Run<T>(Guid expectedGeneration, CancellationToken cancellationToken, Func<string, T> action)
    {
        ArgumentNullException.ThrowIfNull(session);
        cancellationToken.ThrowIfCancellationRequested();
        using var lease = session.AcquireQualificationOperation(expectedGeneration);
        cancellationToken.ThrowIfCancellationRequested();
        // Hold the generation until all local work has completed. Do not throw
        // cancellation after a possible commit and obscure its actual result.
        return action(session.DatabasePath);
    }
}
