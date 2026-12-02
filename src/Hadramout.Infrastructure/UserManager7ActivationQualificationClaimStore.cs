using Microsoft.Data.Sqlite;

namespace Hadramout.Infrastructure;

internal enum UserManager7ActivationQualificationState { Claimed = 2, Indeterminate = 3 }
internal sealed record UserManager7ActivationQualificationClaim(string AssignmentRemoteId,
    string EvidenceSha256, UserManager7ActivationQualificationState State);

// For isolated simulation only. The caller-supplied digest identifies
// external evidence; it does not authenticate it or certify a lab result.
// No method returns a live dispatch capability or sends a router command.
internal sealed class UserManager7ActivationQualificationClaimStore(string databasePath)
{
    private const string Query = """
        SELECT ReservationId,AssignmentRemoteId,EvidenceSha256,State
        FROM um7_activation_qualification_claims
        """;

    internal bool TryClaimForQualification(UserManager7IndividualPolicyAudit review, string evidenceSha256)
    {
        ArgumentNullException.ThrowIfNull(review);
        ValidateDigest(evidenceSha256);
        using var c = DatabaseStore.OpenExisting(databasePath);
        using var tx = c.BeginTransaction(deferred: false);
        bool claimed = TryClaim(c, tx, review, evidenceSha256);
        if (claimed) tx.Commit();
        return claimed;
    }

    internal static bool TryClaim(SqliteConnection c, SqliteTransaction tx,
        UserManager7IndividualPolicyAudit review, string evidenceSha256)
    {
        ArgumentNullException.ThrowIfNull(review);
        ValidateDigest(evidenceSha256);
        var scope = review.GroupAudit.LinkAudit.Scope;
        Guid id = scope.Creation.Intent.ReservationId;
        UserManager7ActivationPreparationStore.RequireMatchingReview(c, tx, review);
        if (UserManager7ActivationPreparationStore.Read(c, tx, id) != scope.AssignmentRemoteId)
            throw Conflict();
        var existing = Read(c, tx, id);
        if (existing is not null)
        {
            if (existing.AssignmentRemoteId != scope.AssignmentRemoteId ||
                existing.EvidenceSha256 != evidenceSha256) throw Conflict();
            return false;
        }
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO um7_activation_qualification_claims(ReservationId,AssignmentRemoteId,EvidenceSha256,State)
            VALUES($id,$remote,$digest,2);
            """;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$remote", scope.AssignmentRemoteId);
        cmd.Parameters.AddWithValue("$digest", evidenceSha256);
        cmd.ExecuteNonQuery();
        return true;
    }

    internal bool TryMarkIndeterminate(Guid id)
    {
        ValidateId(id);
        using var c = DatabaseStore.OpenExisting(databasePath);
        using var tx = c.BeginTransaction(deferred: false);
        var existing = Read(c, tx, id);
        if (existing is null || existing.State == UserManager7ActivationQualificationState.Indeterminate)
            return false;
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE um7_activation_qualification_claims SET State=3 WHERE ReservationId=$id AND State=2;";
        cmd.Parameters.AddWithValue("$id", id);
        if (cmd.ExecuteNonQuery() != 1) throw Conflict();
        tx.Commit();
        return true;
    }

    internal UserManager7ActivationQualificationClaim? Read(Guid id)
    {
        ValidateId(id);
        if (!Path.IsPathFullyQualified(databasePath))
            throw new ArgumentException("Absolute database path required.", nameof(databasePath));
        using var c = DatabaseBackup.OpenRaw(databasePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(c);
        using var tx = c.BeginTransaction(deferred: true);
        return Read(c, tx, id);
    }

    internal static UserManager7ActivationQualificationClaim? Read(SqliteConnection c, SqliteTransaction tx, Guid id)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = Query + " WHERE ReservationId=$id;";
        cmd.Parameters.AddWithValue("$id", id);
        UserManager7ActivationQualificationClaim claim;
        using (var reader = cmd.ExecuteReader())
        {
            if (!reader.Read()) return null;
            claim = Parse(reader);
        }
        RequireRetained(c, tx, id, claim);
        return claim;
    }

    private static UserManager7ActivationQualificationClaim Parse(SqliteDataReader reader)
    {
        string remote = reader.GetString(1), digest = reader.GetString(2);
        int state = reader.GetInt32(3);
        if (!UserManager6Records.IsOpaqueRemoteId(remote) || !ValidDigest(digest) || state is not (2 or 3))
            throw Conflict();
        return new(remote, digest, (UserManager7ActivationQualificationState)state);
    }

    private static void RequireRetained(SqliteConnection c, SqliteTransaction tx, Guid id,
        UserManager7ActivationQualificationClaim claim)
    {
        if (UserManager7ActivationPreparationStore.Read(c, tx, id) != claim.AssignmentRemoteId)
            throw Conflict();
    }

    internal static void RequireEquivalentForRestore(string currentPath, string candidatePath)
    {
        using var current = DatabaseBackup.OpenRaw(currentPath, SqliteOpenMode.ReadOnly);
        using var candidate = DatabaseBackup.OpenRaw(candidatePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(current);
        DatabaseBackup.RequireIdentity(candidate);
        if (!ReadAll(current).SequenceEqual(ReadAll(candidate))) throw Conflict();
    }

    private static List<(Guid Id, UserManager7ActivationQualificationClaim Claim)> ReadAll(SqliteConnection c)
    {
        using var tx = c.BeginTransaction(deferred: true);
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = Query + " ORDER BY ReservationId COLLATE BINARY;";
        var rows = new List<(Guid Id, UserManager7ActivationQualificationClaim Claim)>();
        using (var reader = cmd.ExecuteReader())
            while (reader.Read()) rows.Add((reader.GetGuid(0), Parse(reader)));
        foreach (var row in rows) RequireRetained(c, tx, row.Id, row.Claim);
        return rows;
    }

    private static bool ValidDigest(string? value) =>
        value is { Length: 64 } && value.All(c => c is (>= '0' and <= '9') or (>= 'A' and <= 'F')) &&
        value.Any(c => c != '0');

    private static void ValidateDigest(string? value)
    {
        if (!ValidDigest(value))
            throw new ArgumentException("Explicit canonical nonzero SHA-256 evidence digest required.", nameof(value));
    }

    private static void ValidateId(Guid id)
    {
        if (id == Guid.Empty) throw new ArgumentException("Reservation required.", nameof(id));
    }

    private static InvalidOperationException Conflict() =>
        new("UM7 activation qualification claim differs or has stale scope; reconciliation required.");
}
