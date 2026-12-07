using Microsoft.Data.Sqlite;

namespace Hadramout.Infrastructure;

// Storage only: a committed claim is indeterminate even before network I/O.
// No method here sends a command or clears a claim.
internal sealed class PppoeCreateClaimStore(string databasePath)
{
    internal PppoeCreateDispatchClaim Claim(PppoeCreateIntent fresh, Guid claimId,
        CancellationToken cancellationToken = default,
        Action<SqliteConnection, SqliteTransaction>? requireCurrentBinding = null)
    {
        ArgumentNullException.ThrowIfNull(fresh);
        cancellationToken.ThrowIfCancellationRequested();
        using var c = DatabaseStore.OpenExisting(databasePath);
        using var tx = c.BeginTransaction(deferred: false);
        var intents = PppoeCreateIntentStore.ReadValidated(c, tx);
        var retained = intents.SingleOrDefault(x => x.OperationId == fresh.OperationId)
            ?? throw Conflict();
        var history = ReadAll(c, tx, intents);
        var claim = PppoeCreateDispatchClaim.Claim(retained, fresh, claimId, history);
        requireCurrentBinding?.Invoke(c, tx);
        cancellationToken.ThrowIfCancellationRequested();
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO pppoe_create_claims(OperationId,ClaimId) VALUES($id,$claim);
            """;
        cmd.Parameters.AddWithValue("$id", retained.OperationId);
        cmd.Parameters.AddWithValue("$claim", claimId);
        try { cmd.ExecuteNonQuery(); }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
        { throw new InvalidOperationException("Conflicting PPPoE create dispatch claim.", ex); }
        cancellationToken.ThrowIfCancellationRequested();
        tx.Commit();
        return claim;
    }

    internal PppoeCreateDispatchClaim? Read(Guid operationId)
    {
        if (operationId == Guid.Empty) throw new ArgumentException("Operation identity required.");
        using var c = DatabaseBackup.OpenRaw(databasePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(c);
        return ReadValidated(c).SingleOrDefault(x => x.Intent.OperationId == operationId);
    }

    internal static List<PppoeCreateDispatchClaim> ReadAll(SqliteConnection c, SqliteTransaction tx,
        IReadOnlyList<PppoeCreateIntent> intents)
    {
        var byId = intents.ToDictionary(x => x.OperationId);
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT OperationId,ClaimId FROM pppoe_create_claims ORDER BY OperationId COLLATE BINARY;";
        var rows = new List<PppoeCreateDispatchClaim>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var id = reader.GetGuid(0);
            var claimId = reader.GetGuid(1);
            if (reader.GetString(0) != id.ToString("D").ToUpperInvariant() ||
                reader.GetString(1) != claimId.ToString("D").ToUpperInvariant() ||
                !byId.TryGetValue(id, out var intent)) throw Conflict();
            rows.Add(PppoeCreateDispatchClaim.Claim(intent, intent, claimId, []));
        }
        PppoeCreateDispatchClaim.RequireEquivalent(rows, rows);
        return rows;
    }

    private static List<PppoeCreateDispatchClaim> ReadValidated(SqliteConnection c)
    {
        using var tx = c.BeginTransaction(deferred: true);
        return ReadAll(c, tx, PppoeCreateIntentStore.ReadValidated(c, tx));
    }

    internal static void ValidateRetainedRows(SqliteConnection c) => ReadValidated(c);

    internal static void RequireEquivalentForRestore(string currentPath, string candidatePath)
    {
        using var current = DatabaseBackup.OpenRaw(currentPath, SqliteOpenMode.ReadOnly);
        using var candidate = DatabaseBackup.OpenRaw(candidatePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(current);
        DatabaseBackup.RequireIdentity(candidate);
        PppoeCreateDispatchClaim.RequireEquivalent(ReadValidated(current), ReadValidated(candidate));
    }

    private static InvalidOperationException Conflict() =>
        new("PPPoE create claim history conflicts; explicit review required.");
}
