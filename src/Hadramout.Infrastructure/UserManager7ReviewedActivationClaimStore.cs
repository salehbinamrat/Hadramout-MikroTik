using Microsoft.Data.Sqlite;

namespace Hadramout.Infrastructure;

internal sealed record UserManager7ReviewedActivationClaim(Guid ChallengeId, string ApprovalSha256);

// Historical local qualification provenance only. Not dispatch permission.
internal sealed class UserManager7ReviewedActivationClaimStore(string databasePath)
{
    private const string Query = "SELECT ReservationId,ChallengeId,ApprovalSha256 FROM um7_reviewed_activation_claims";

    internal static void Insert(SqliteConnection c, SqliteTransaction tx, Guid id, Guid challengeId, string digest)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO um7_reviewed_activation_claims(ReservationId,ChallengeId,ApprovalSha256)
            VALUES($id,$challenge,$digest);
            """;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$challenge", challengeId.ToString("N"));
        cmd.Parameters.AddWithValue("$digest", digest);
        cmd.ExecuteNonQuery();
    }

    internal UserManager7ReviewedActivationClaim? Read(Guid id)
    {
        if (id == Guid.Empty || !Path.IsPathFullyQualified(databasePath))
            throw new ArgumentException("Valid reservation and absolute database path required.");
        using var c = DatabaseBackup.OpenRaw(databasePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(c);
        using var tx = c.BeginTransaction(deferred: true);
        return Read(c, tx, id);
    }

    internal static UserManager7ReviewedActivationClaim? Read(SqliteConnection c, SqliteTransaction tx, Guid id)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = Query + " WHERE ReservationId=$id;";
        cmd.Parameters.AddWithValue("$id", id);
        UserManager7ReviewedActivationClaim row;
        using (var reader = cmd.ExecuteReader())
        {
            if (!reader.Read()) return null;
            row = Parse(reader);
        }
        RequireRetained(c, tx, id, row);
        return row;
    }

    private static UserManager7ReviewedActivationClaim Parse(SqliteDataReader r)
    {
        string raw = r.GetString(1), digest = r.GetString(2);
        if (!Guid.TryParseExact(raw, "N", out Guid challenge) || challenge == Guid.Empty ||
            raw != challenge.ToString("N") || !UserManager7SignedLabEvidence.IsHex(digest, 64, upper: true))
            throw Conflict();
        return new(challenge, digest);
    }

    private static void RequireRetained(SqliteConnection c, SqliteTransaction tx, Guid id,
        UserManager7ReviewedActivationClaim row)
    {
        var challenge = UserManager7ReviewChallengeStore.Read(c, tx, id);
        var claim = UserManager7ActivationQualificationClaimStore.Read(c, tx, id);
        if (challenge is null || claim is null || challenge.ChallengeId != row.ChallengeId ||
            challenge.ApprovalSha256 != row.ApprovalSha256 || challenge.EvidenceSha256 != claim.EvidenceSha256)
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

    private static List<(Guid Id, UserManager7ReviewedActivationClaim Claim)> ReadAll(SqliteConnection c)
    {
        using var tx = c.BeginTransaction(deferred: true);
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = Query + " ORDER BY ReservationId COLLATE BINARY;";
        var rows = new List<(Guid Id, UserManager7ReviewedActivationClaim Claim)>();
        using (var reader = cmd.ExecuteReader())
            while (reader.Read()) rows.Add((reader.GetGuid(0), Parse(reader)));
        foreach (var row in rows) RequireRetained(c, tx, row.Id, row.Claim);
        return rows;
    }

    private static InvalidOperationException Conflict() =>
        new("UM7 reviewed qualification provenance is missing or inconsistent.");
}
