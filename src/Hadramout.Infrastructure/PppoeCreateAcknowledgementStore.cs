using Microsoft.Data.Sqlite;

namespace Hadramout.Infrastructure;

// Local evidence only. This store never dispatches or releases a consumed claim.
internal sealed class PppoeCreateAcknowledgementStore(string databasePath)
{
    internal PppoeCreateWireReceipt Record(PppoeCreateWireReceipt receipt,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        ArgumentNullException.ThrowIfNull(receipt.Claim);
        cancellationToken.ThrowIfCancellationRequested();
        using var c = DatabaseStore.OpenExisting(databasePath);
        using var tx = c.BeginTransaction(deferred: false);
        var claims = ReadClaims(c, tx);
        var operation = receipt.Claim.Intent.OperationId;
        var claim = claims.SingleOrDefault(x => x.Intent.OperationId == operation) ?? throw Conflict();
        var current = ReadRows(c, tx, claims).SingleOrDefault(x => x.Claim.Intent.OperationId == operation);
        var accepted = PppoeCreateEvidenceContract.RecordAcknowledgement(claim, current, receipt);
        cancellationToken.ThrowIfCancellationRequested();
        if (current is null)
        {
            using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO pppoe_create_acknowledgements(OperationId,ClaimId,ReturnedId)
                VALUES($operation,$claim,$returned);
                """;
            cmd.Parameters.AddWithValue("$operation", operation);
            cmd.Parameters.AddWithValue("$claim", claim.ClaimId);
            cmd.Parameters.AddWithValue("$returned", (object?)receipt.ReturnedId ?? DBNull.Value);
            try { cmd.ExecuteNonQuery(); }
            catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
            { throw new InvalidOperationException("Conflicting PPPoE acknowledgement.", ex); }
        }
        cancellationToken.ThrowIfCancellationRequested();
        tx.Commit();
        return accepted.Acknowledgement!;
    }

    internal PppoeCreateWireReceipt? Read(Guid operationId)
    {
        if (operationId == Guid.Empty) throw new ArgumentException("Operation identity required.");
        using var c = DatabaseBackup.OpenRaw(databasePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(c);
        return ReadSnapshot(c).Rows.SingleOrDefault(x => x.Claim.Intent.OperationId == operationId)?.Acknowledgement;
    }

    internal static void ValidateRetainedRows(SqliteConnection c) => ReadSnapshot(c);

    internal static void RequireEquivalentForRestore(string currentPath, string candidatePath)
    {
        using var current = DatabaseBackup.OpenRaw(currentPath, SqliteOpenMode.ReadOnly);
        using var candidate = DatabaseBackup.OpenRaw(candidatePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(current);
        DatabaseBackup.RequireIdentity(candidate);
        var left = ReadSnapshot(current);
        var right = ReadSnapshot(candidate);
        PppoeCreateDispatchClaim.RequireEquivalent(left.Claims, right.Claims);
        PppoeCreateEvidenceContract.RequireEquivalent(left.Claims, left.Rows, right.Rows);
    }

    private static (List<PppoeCreateDispatchClaim> Claims, List<PppoeCreateEvidence> Rows)
        ReadSnapshot(SqliteConnection c)
    {
        using var tx = c.BeginTransaction(deferred: true);
        var claims = ReadClaims(c, tx);
        return (claims, ReadRows(c, tx, claims));
    }

    private static List<PppoeCreateDispatchClaim> ReadClaims(SqliteConnection c, SqliteTransaction tx) =>
        PppoeCreateClaimStore.ReadAll(c, tx, PppoeCreateIntentStore.ReadValidated(c, tx));

    private static List<PppoeCreateEvidence> ReadRows(SqliteConnection c, SqliteTransaction tx,
        List<PppoeCreateDispatchClaim> claims)
    {
        var byOperation = claims.ToDictionary(x => x.Intent.OperationId);
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT OperationId,ClaimId,ReturnedId FROM pppoe_create_acknowledgements;";
        using var reader = cmd.ExecuteReader();
        var rows = new List<PppoeCreateEvidence>();
        while (reader.Read())
        {
            var operation = reader.GetGuid(0);
            if (!byOperation.TryGetValue(operation, out var claim) ||
                reader.GetString(0) != operation.ToString("D").ToUpperInvariant() ||
                reader.GetString(1) != claim.ClaimId.ToString("D").ToUpperInvariant())
                throw Conflict();
            var returnedId = reader.IsDBNull(2) ? null : reader.GetString(2);
            rows.Add(PppoeCreateEvidenceContract.RecordAcknowledgement(claim, null,
                new(claim, PppoeCreateWireOutcome.Acknowledged, returnedId)));
        }
        PppoeCreateEvidenceContract.RequireEquivalent(claims, rows, rows);
        return rows;
    }

    private static InvalidOperationException Conflict() =>
        new("PPPoE acknowledgement conflicts with the retained claim; explicit review required.");
}
