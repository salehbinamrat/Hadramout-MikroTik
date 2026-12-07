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
        var current = ReadRows(c, tx, claims, includeObservations: true).SingleOrDefault(x => x.Claim.Intent.OperationId == operation);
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
        return ReadEvidence(operationId)?.Acknowledgement;
    }

    internal PppoeDisabledQualification RecordObservation(PppoeDisabledQualification observation,
        CancellationToken cancellationToken = default) =>
        RecordObservationCore(observation, false, null, cancellationToken);

    internal PppoeDisabledQualification RecordObservationIfUnchanged(PppoeDisabledQualification observation,
        PppoeCreateEvidence? expectedEvidence, CancellationToken cancellationToken = default) =>
        RecordObservationCore(observation, true, expectedEvidence, cancellationToken);

    private PppoeDisabledQualification RecordObservationCore(PppoeDisabledQualification observation,
        bool requireUnchanged, PppoeCreateEvidence? expectedEvidence, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(observation);
        ArgumentNullException.ThrowIfNull(observation.Claim);
        cancellationToken.ThrowIfCancellationRequested();
        using var c = DatabaseStore.OpenExisting(databasePath);
        using var tx = c.BeginTransaction(deferred: false);
        var claims = ReadClaims(c, tx);
        var operation = observation.Claim.Intent.OperationId;
        var claim = claims.SingleOrDefault(x => x.Intent.OperationId == operation) ?? throw Conflict();
        var current = ReadRows(c, tx, claims, includeObservations: true)
            .SingleOrDefault(x => x.Claim.Intent.OperationId == operation);
        if (requireUnchanged && current != expectedEvidence) throw Conflict();
        var accepted = PppoeCreateEvidenceContract.RecordObservation(claim, current, observation);
        cancellationToken.ThrowIfCancellationRequested();
        if (current?.Observation is null)
        {
            using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO pppoe_create_observations(OperationId,ClaimId,RemoteId,ReturnedIdMatched)
                VALUES($operation,$claim,$remote,$matched);
                """;
            cmd.Parameters.AddWithValue("$operation", operation);
            cmd.Parameters.AddWithValue("$claim", claim.ClaimId);
            cmd.Parameters.AddWithValue("$remote", observation.Account.RemoteId);
            cmd.Parameters.AddWithValue("$matched", observation.Account.ReturnedIdMatched ? 1 : 0);
            try { cmd.ExecuteNonQuery(); }
            catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
            { throw new InvalidOperationException("Conflicting PPPoE observation.", ex); }
        }
        cancellationToken.ThrowIfCancellationRequested();
        tx.Commit();
        return accepted.Observation!;
    }

    internal PppoeCreateEvidence? ReadEvidence(Guid operationId)
    {
        if (operationId == Guid.Empty) throw new ArgumentException("Operation identity required.");
        using var c = DatabaseBackup.OpenRaw(databasePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(c);
        return ReadSnapshot(c).Rows.SingleOrDefault(x => x.Claim.Intent.OperationId == operationId);
    }

    // Read claim and evidence under the same SQLite snapshot. Null evidence
    // is distinct from a bare acknowledgement and from an absent claim.
    internal PppoeCreateEvidence? ReadReviewState(PppoeCreateDispatchClaim expected)
    {
        ArgumentNullException.ThrowIfNull(expected);
        using var c = DatabaseBackup.OpenRaw(databasePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(c);
        var snapshot = ReadSnapshot(c);
        var operation = expected.Intent.OperationId;
        if (snapshot.Claims.SingleOrDefault(x => x.Intent.OperationId == operation) != expected)
            throw Conflict();
        return snapshot.Rows.SingleOrDefault(x => x.Claim.Intent.OperationId == operation);
    }

    internal static void ValidateRetainedRows(SqliteConnection c, bool includeObservations) =>
        ReadSnapshot(c, includeObservations);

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
        ReadSnapshot(SqliteConnection c, bool includeObservations = true)
    {
        using var tx = c.BeginTransaction(deferred: true);
        var claims = ReadClaims(c, tx);
        return (claims, ReadRows(c, tx, claims, includeObservations));
    }

    private static List<PppoeCreateDispatchClaim> ReadClaims(SqliteConnection c, SqliteTransaction tx) =>
        PppoeCreateClaimStore.ReadAll(c, tx, PppoeCreateIntentStore.ReadValidated(c, tx));

    private static List<PppoeCreateEvidence> ReadRows(SqliteConnection c, SqliteTransaction tx,
        List<PppoeCreateDispatchClaim> claims, bool includeObservations)
    {
        var byOperation = claims.ToDictionary(x => x.Intent.OperationId);
        var rows = new Dictionary<Guid, PppoeCreateEvidence>();
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT OperationId,ClaimId,ReturnedId FROM pppoe_create_acknowledgements;";
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
            {
                var claim = ReadBoundClaim(reader, byOperation);
                var returnedId = reader.IsDBNull(2) ? null : reader.GetString(2);
                var evidence = PppoeCreateEvidenceContract.RecordAcknowledgement(claim, null,
                    new(claim, PppoeCreateWireOutcome.Acknowledged, returnedId));
                if (!rows.TryAdd(claim.Intent.OperationId, evidence)) throw Conflict();
            }
        }

        if (includeObservations)
        {
            cmd.CommandText = "SELECT OperationId,ClaimId,RemoteId,ReturnedIdMatched FROM pppoe_create_observations;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var claim = ReadBoundClaim(reader, byOperation);
                var flag = reader.GetValue(3);
                if (flag is not long matched || matched is not (0 or 1)) throw Conflict();
                var observation = new PppoeDisabledQualification(claim, new(reader.GetString(2), matched == 1),
                    claim.Intent.ExpectedProfile);
                var operation = claim.Intent.OperationId;
                rows.TryGetValue(operation, out var current);
                if (current?.Observation is not null) throw Conflict();
                rows[operation] = PppoeCreateEvidenceContract.RecordObservation(claim, current, observation);
            }
        }
        var result = rows.Values.ToList();
        PppoeCreateEvidenceContract.RequireEquivalent(claims, result, result);
        return result;
    }

    private static PppoeCreateDispatchClaim ReadBoundClaim(SqliteDataReader reader,
        Dictionary<Guid, PppoeCreateDispatchClaim> byOperation)
    {
        var operation = reader.GetGuid(0);
        if (!byOperation.TryGetValue(operation, out var claim) ||
            reader.GetString(0) != operation.ToString("D").ToUpperInvariant() ||
            reader.GetString(1) != claim.ClaimId.ToString("D").ToUpperInvariant())
            throw Conflict();
        return claim;
    }

    private static InvalidOperationException Conflict() =>
        new("PPPoE acknowledgement conflicts with the retained claim; explicit review required.");
}
