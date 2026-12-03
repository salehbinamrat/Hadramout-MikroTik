namespace Hadramout.Infrastructure;

internal enum HotspotReviewOutcome
{
    NoVisibleMatch,
    ObservationRecorded,
    ExistingObservationMatched,
    RecoveryRecorded,
    ExistingRecoveryMatched
}

// Qualification only. The caller transfers ownership of an exclusive, already
// authenticated isolated lab stream and must hold the managed-generation gate.
// No connection factory, credential transmission, create, activation or retry.
// Positive observations are historical evidence, not production authorization.
internal sealed class HotspotQualificationReview(string databasePath)
{
    internal async Task<HotspotReviewOutcome> ReviewOnceAsync(HotspotReviewScope expected,
        Stream ownedStream, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ownedStream);
        using (ownedStream)
        {
            ArgumentNullException.ThrowIfNull(expected);
            cancellationToken.ThrowIfCancellationRequested();
            var journal = new HotspotCreateClaimStore(databasePath);
            var intent = expected.Scope.Intent;
            Guid id = intent.ReservationId;
            if (journal.ReadReviewScope(id) != expected) throw Conflict();

            var observation = await new HotspotDisabledReadback(ownedStream)
                .ObserveOnceAsync(id, intent.Username, intent.ProfileName, expected.Scope.ServerName,
                    expected.Acknowledgement?.ReturnedId, cancellationToken).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();
            // Even a negative observation must not be reported for a stale scope.
            if (journal.ReadReviewScope(id) != expected) throw Conflict();
            cancellationToken.ThrowIfCancellationRequested();
            if (observation is null) return HotspotReviewOutcome.NoVisibleMatch;

            // The persistence primitives revalidate the same scope inside their
            // immediate transaction. Never infer a missing acknowledgement.
            // Cancellation before persistence prevents a write; once the local
            // atomic commit begins it is not interrupted or rolled back by token.
            if (expected.Acknowledgement is { } acknowledgement)
                return journal.TryRecordDisabledObservation(new(expected.Scope, acknowledgement), observation)
                    ? HotspotReviewOutcome.ObservationRecorded
                    : HotspotReviewOutcome.ExistingObservationMatched;

            return journal.TryRecordCreationRecovery(expected.Scope, observation)
                ? HotspotReviewOutcome.RecoveryRecorded
                : HotspotReviewOutcome.ExistingRecoveryMatched;
        }
    }

    private static InvalidOperationException Conflict() =>
        new("Hotspot qualification review scope changed; explicit reconciliation is required.");
}
