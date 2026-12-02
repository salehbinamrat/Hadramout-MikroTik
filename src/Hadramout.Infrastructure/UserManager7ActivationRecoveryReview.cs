using Microsoft.Data.Sqlite;

namespace Hadramout.Infrastructure;

internal enum UserManager7ActivationRecoveryState
{
    NoLocalPreparation,
    PreparedOnly,
    ChallengeIssued,
    ChallengeNotYetValid,
    ChallengeExpired,
    StandaloneConsumed,
    LegacyClaim,
    LegacyClaimIndeterminate,
    IndependentRecordsRequireReconciliation,
    ReviewedClaimed,
    ReviewedIndeterminate
}

internal sealed record UserManager7ActivationRecoverySnapshot(Guid ReservationId,
    UserManager7ActivationRecoveryState State, string? AssignmentRemoteId,
    Guid? ChallengeId, UserManager7ActivationQualificationState? ClaimState);

// Local diagnostic only. No state here proves the remote account state,
// authorizes dispatch, or permits a retry. Invalid retained rows throw;
// they are never downgraded to an absent preparation or claim.
internal sealed class UserManager7ActivationRecoveryReview(string databasePath)
{
    internal UserManager7ActivationRecoverySnapshot Read(Guid reservationId, DateTimeOffset nowUtc)
    {
        if (reservationId == Guid.Empty || !Path.IsPathFullyQualified(databasePath))
            throw new ArgumentException("Valid reservation and absolute database path required.");
        if (nowUtc.Offset != TimeSpan.Zero)
            throw new ArgumentException("Explicit UTC observation clock required.", nameof(nowUtc));

        using var c = DatabaseBackup.OpenRaw(databasePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(c);
        using var tx = c.BeginTransaction(deferred: true);
        return Read(c, tx, reservationId, nowUtc);
    }

    private static UserManager7ActivationRecoverySnapshot Read(SqliteConnection c,
        SqliteTransaction tx, Guid id, DateTimeOffset nowUtc)
    {
        string? prepared = UserManager7ActivationPreparationStore.Read(c, tx, id);
        var challenge = UserManager7ReviewChallengeStore.Read(c, tx, id);
        var claim = UserManager7ActivationQualificationClaimStore.Read(c, tx, id);
        var provenance = UserManager7ReviewedActivationClaimStore.Read(c, tx, id);

        UserManager7ActivationRecoveryState state;
        if (prepared is null)
        {
            if (challenge is not null || claim is not null || provenance is not null)
                throw new InvalidDataException("UM7 recovery records lack their retained preparation.");
            state = UserManager7ActivationRecoveryState.NoLocalPreparation;
        }
        else if (provenance is not null)
        {
            // The provenance reader already verifies exact challenge, approval,
            // evidence digest, claim and current preparation identity.
            if (claim is null || challenge is null)
                throw new InvalidDataException("UM7 reviewed claim has missing retained records.");
            state = claim.State == UserManager7ActivationQualificationState.Indeterminate
                ? UserManager7ActivationRecoveryState.ReviewedIndeterminate
                : UserManager7ActivationRecoveryState.ReviewedClaimed;
        }
        else if (claim is not null)
        {
            // A matching independent pair is still not atomic provenance.
            state = challenge is not null
                ? UserManager7ActivationRecoveryState.IndependentRecordsRequireReconciliation
                : claim.State == UserManager7ActivationQualificationState.Indeterminate
                    ? UserManager7ActivationRecoveryState.LegacyClaimIndeterminate
                    : UserManager7ActivationRecoveryState.LegacyClaim;
        }
        else if (challenge is null)
            state = UserManager7ActivationRecoveryState.PreparedOnly;
        else if (challenge.ApprovalSha256 is not null)
            state = UserManager7ActivationRecoveryState.StandaloneConsumed;
        else if (nowUtc < challenge.IssuedAtUtc)
            state = UserManager7ActivationRecoveryState.ChallengeNotYetValid;
        else if (nowUtc >= challenge.ExpiresAtUtc)
            state = UserManager7ActivationRecoveryState.ChallengeExpired;
        else
            state = UserManager7ActivationRecoveryState.ChallengeIssued;

        return new(id, state, prepared, challenge?.ChallengeId, claim?.State);
    }
}
