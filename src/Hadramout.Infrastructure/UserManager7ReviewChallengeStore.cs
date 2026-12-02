using Microsoft.Data.Sqlite;

namespace Hadramout.Infrastructure;

internal sealed record UserManager7ReviewChallenge(Guid ChallengeId, string EvidenceSha256,
    string ReviewerPin, string OperatorPin, string ReviewerId, string OperatorId,
    DateTimeOffset IssuedAtUtc, DateTimeOffset ExpiresAtUtc, string? ApprovalSha256);

// Offline qualification only. Caller supplies independently provisioned trust
// and expected scope; this store never returns a dispatch capability.
internal sealed class UserManager7ReviewChallengeStore(string databasePath)
{
    private const string Query = """
        SELECT ReservationId,ChallengeId,EvidenceSha256,ReviewerPin,OperatorPin,
            ReviewerId,OperatorId,IssuedTicks,ExpiresTicks,ApprovalSha256
        FROM um7_review_challenges
        """;

    internal UserManager7ReviewChallenge Issue(UserManager7IndividualPolicyAudit review,
        UserManager7LabEvidence evidence, UserManager7LabEvidenceScope expected,
        string reviewerId, ReadOnlySpan<byte> reviewerKey, string reviewerPin,
        ReadOnlySpan<byte> trace, ReadOnlySpan<byte> evidenceSignature,
        string operatorId, string operatorPin, DateTimeOffset nowUtc)
    {
        string digest = UserManager7SignedLabEvidence.Verify(evidence, expected, reviewerId,
            reviewerKey, reviewerPin, trace, evidenceSignature, nowUtc);
        UserManager7SignedLabEvidence.ValidateToken(operatorId);
        if (!UserManager7SignedLabEvidence.IsHex(operatorPin, 64, upper: true) ||
            operatorPin == reviewerPin || string.Equals(operatorId, reviewerId, StringComparison.OrdinalIgnoreCase))
            throw Conflict();
        var id = RequireScope(review, expected);
        using var c = DatabaseStore.OpenExisting(databasePath);
        using var tx = c.BeginTransaction(deferred: false);
        RequirePrepared(c, tx, review, id);
        if (Read(c, tx, id) is not null ||
            UserManager7ActivationQualificationClaimStore.Read(c, tx, id) is not null) throw Conflict();
        // No renewal or replacement: expiry or cancellation requires reconciliation.
        var expires = nowUtc.AddMinutes(5);
        var challenge = new UserManager7ReviewChallenge(Guid.NewGuid(), digest, reviewerPin,
            operatorPin, reviewerId, operatorId, nowUtc, expires, null);
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO um7_review_challenges(ReservationId,ChallengeId,EvidenceSha256,ReviewerPin,
                OperatorPin,ReviewerId,OperatorId,IssuedTicks,ExpiresTicks,ApprovalSha256)
            VALUES($id,$challenge,$evidence,$reviewerPin,$operatorPin,$reviewer,$operator,$issued,$expires,NULL);
            """;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$challenge", challenge.ChallengeId.ToString("N"));
        cmd.Parameters.AddWithValue("$evidence", digest);
        cmd.Parameters.AddWithValue("$reviewerPin", reviewerPin);
        cmd.Parameters.AddWithValue("$operatorPin", operatorPin);
        cmd.Parameters.AddWithValue("$reviewer", reviewerId);
        cmd.Parameters.AddWithValue("$operator", operatorId);
        cmd.Parameters.AddWithValue("$issued", nowUtc.UtcDateTime.Ticks);
        cmd.Parameters.AddWithValue("$expires", expires.UtcDateTime.Ticks);
        cmd.ExecuteNonQuery();
        tx.Commit();
        return challenge;
    }

    internal bool Consume(UserManager7IndividualPolicyAudit review, UserManager7LabEvidence evidence,
        UserManager7LabEvidenceScope expected, string reviewerId, ReadOnlySpan<byte> reviewerKey,
        string reviewerPin, ReadOnlySpan<byte> trace, ReadOnlySpan<byte> evidenceSignature,
        UserManager7OperatorReview approval, string operatorId, ReadOnlySpan<byte> operatorKey,
        string operatorPin, ReadOnlySpan<byte> approvalSignature, DateTimeOffset nowUtc) =>
        ConsumeCore(review, evidence, expected, reviewerId, reviewerKey, reviewerPin, trace, evidenceSignature, approval, operatorId, operatorKey, operatorPin, approvalSignature, nowUtc, false);

    internal bool ConsumeAndClaimForQualification(UserManager7IndividualPolicyAudit review, UserManager7LabEvidence evidence,
        UserManager7LabEvidenceScope expected, string reviewerId, ReadOnlySpan<byte> reviewerKey,
        string reviewerPin, ReadOnlySpan<byte> trace, ReadOnlySpan<byte> evidenceSignature,
        UserManager7OperatorReview approval, string operatorId, ReadOnlySpan<byte> operatorKey,
        string operatorPin, ReadOnlySpan<byte> approvalSignature, DateTimeOffset nowUtc) =>
        ConsumeCore(review, evidence, expected, reviewerId, reviewerKey, reviewerPin, trace, evidenceSignature, approval, operatorId, operatorKey, operatorPin, approvalSignature, nowUtc, true);

    private bool ConsumeCore(UserManager7IndividualPolicyAudit review, UserManager7LabEvidence evidence,
        UserManager7LabEvidenceScope expected, string reviewerId, ReadOnlySpan<byte> reviewerKey,
        string reviewerPin, ReadOnlySpan<byte> trace, ReadOnlySpan<byte> evidenceSignature,
        UserManager7OperatorReview approval, string operatorId, ReadOnlySpan<byte> operatorKey,
        string operatorPin, ReadOnlySpan<byte> approvalSignature, DateTimeOffset nowUtc, bool claimAtomically)
    {
        ArgumentNullException.ThrowIfNull(approval);
        var id = RequireScope(review, expected);
        using var c = DatabaseStore.OpenExisting(databasePath);
        using var tx = c.BeginTransaction(deferred: false);
        RequirePrepared(c, tx, review, id);
        var retained = Read(c, tx, id) ?? throw Conflict();
        if (retained.ReviewerPin != reviewerPin || retained.OperatorPin != operatorPin ||
            retained.ReviewerId != reviewerId || retained.OperatorId != operatorId ||
            retained.EvidenceSha256 != approval.EvidenceSha256 ||
            approval.IssuedAtUtc < retained.IssuedAtUtc || approval.ExpiresAtUtc > retained.ExpiresAtUtc ||
            nowUtc < retained.IssuedAtUtc || nowUtc >= retained.ExpiresAtUtc)
            throw Conflict();

        string digest = UserManager7DualSignedReview.Verify(evidence, expected, reviewerId, reviewerKey,
            reviewerPin, trace, evidenceSignature, approval, retained.ChallengeId, operatorId,
            operatorKey, operatorPin, approvalSignature, nowUtc);
        var existingClaim = UserManager7ActivationQualificationClaimStore.Read(c, tx, id);
        var integrated = UserManager7ReviewedActivationClaimStore.Read(c, tx, id);
        if (retained.ApprovalSha256 is not null)
        {
            if (retained.ApprovalSha256 != digest ||
                (claimAtomically && integrated is null)) throw Conflict();
            return false;
        }
        // An older independent claim cannot be retrospectively upgraded. Also
        // prevent consuming a challenge separately after any claim already exists.
        if (existingClaim is not null || integrated is not null) throw Conflict();
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE um7_review_challenges SET ApprovalSha256=$approval
            WHERE ReservationId=$id AND ApprovalSha256 IS NULL;
            """;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$approval", digest);
        if (cmd.ExecuteNonQuery() != 1) throw Conflict();
        if (claimAtomically)
        {
            if (!UserManager7ActivationQualificationClaimStore.TryClaim(c, tx, review, retained.EvidenceSha256))
                throw Conflict();
            UserManager7ReviewedActivationClaimStore.Insert(c, tx, id, retained.ChallengeId, digest);
        }
        tx.Commit();
        return true;
    }

    private static Guid RequireScope(UserManager7IndividualPolicyAudit review, UserManager7LabEvidenceScope expected)
    {
        ArgumentNullException.ThrowIfNull(review);
        ArgumentNullException.ThrowIfNull(expected);
        var scope = review.GroupAudit.LinkAudit.Scope;
        var intent = scope.Creation.Intent;
        if (intent.RouterId != expected.RouterId || intent.ReservationId != expected.ReservationId ||
            intent.LeafSha256 != expected.LeafSha256 || scope.Claim.AccountRemoteId != expected.AccountRemoteId ||
            scope.AssignmentRemoteId != expected.AssignmentRemoteId) throw Conflict();
        return intent.ReservationId;
    }

    private static void RequirePrepared(SqliteConnection c, SqliteTransaction tx,
        UserManager7IndividualPolicyAudit review, Guid id)
    {
        UserManager7ActivationPreparationStore.RequireMatchingReview(c, tx, review);
        if (UserManager7ActivationPreparationStore.Read(c, tx, id) != review.GroupAudit.LinkAudit.Scope.AssignmentRemoteId)
            throw Conflict();
    }

    internal UserManager7ReviewChallenge? Read(Guid id)
    {
        if (id == Guid.Empty || !Path.IsPathFullyQualified(databasePath))
            throw new ArgumentException("Valid reservation and absolute database path required.");
        using var c = DatabaseBackup.OpenRaw(databasePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(c);
        using var tx = c.BeginTransaction(deferred: true);
        return Read(c, tx, id);
    }

    internal static UserManager7ReviewChallenge? Read(SqliteConnection c, SqliteTransaction tx, Guid id)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = Query + " WHERE ReservationId=$id;";
        cmd.Parameters.AddWithValue("$id", id);
        UserManager7ReviewChallenge row;
        using (var reader = cmd.ExecuteReader())
        {
            if (!reader.Read()) return null;
            row = Parse(reader);
        }
        RequireRetained(c, tx, id);
        return row;
    }

    private static UserManager7ReviewChallenge Parse(SqliteDataReader r)
    {
        string raw = r.GetString(1);
        if (!Guid.TryParseExact(raw, "N", out Guid challenge) || challenge == Guid.Empty ||
            raw != challenge.ToString("N")) throw Conflict();
        string evidence = r.GetString(2), reviewerPin = r.GetString(3), operatorPin = r.GetString(4);
        string reviewer = r.GetString(5), op = r.GetString(6);
        string? approval = r.IsDBNull(9) ? null : r.GetString(9);
        long issued = r.GetInt64(7), expires = r.GetInt64(8);
        if (!UserManager7SignedLabEvidence.IsHex(evidence, 64, upper: true) ||
            !UserManager7SignedLabEvidence.IsHex(reviewerPin, 64, upper: true) ||
            !UserManager7SignedLabEvidence.IsHex(operatorPin, 64, upper: true) ||
            (approval is not null && !UserManager7SignedLabEvidence.IsHex(approval, 64, upper: true)) ||
            reviewerPin == operatorPin || string.Equals(reviewer, op, StringComparison.OrdinalIgnoreCase) ||
            issued < 0 || expires > DateTime.MaxValue.Ticks || expires <= issued ||
            expires - issued > TimeSpan.FromMinutes(5).Ticks) throw Conflict();
        UserManager7SignedLabEvidence.ValidateToken(reviewer);
        UserManager7SignedLabEvidence.ValidateToken(op);
        return new(challenge, evidence, reviewerPin, operatorPin, reviewer, op,
            new DateTimeOffset(issued, TimeSpan.Zero), new DateTimeOffset(expires, TimeSpan.Zero), approval);
    }

    private static void RequireRetained(SqliteConnection c, SqliteTransaction tx, Guid id)
    {
        if (UserManager7ActivationPreparationStore.Read(c, tx, id) is null) throw Conflict();
    }

    internal static void RequireEquivalentForRestore(string currentPath, string candidatePath)
    {
        using var current = DatabaseBackup.OpenRaw(currentPath, SqliteOpenMode.ReadOnly);
        using var candidate = DatabaseBackup.OpenRaw(candidatePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(current);
        DatabaseBackup.RequireIdentity(candidate);
        if (!ReadAll(current).SequenceEqual(ReadAll(candidate))) throw Conflict();
    }

    private static List<(Guid Id, UserManager7ReviewChallenge Challenge)> ReadAll(SqliteConnection c)
    {
        using var tx = c.BeginTransaction(deferred: true);
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = Query + " ORDER BY ReservationId COLLATE BINARY;";
        var rows = new List<(Guid Id, UserManager7ReviewChallenge Challenge)>();
        using (var reader = cmd.ExecuteReader())
            while (reader.Read()) rows.Add((reader.GetGuid(0), Parse(reader)));
        foreach (var row in rows) RequireRetained(c, tx, row.Id);
        return rows;
    }

    private static InvalidOperationException Conflict() =>
        new("UM7 review challenge differs, expired or cannot be reissued; reconciliation required.");
}
