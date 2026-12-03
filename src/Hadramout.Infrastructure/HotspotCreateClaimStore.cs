using System.Runtime.Versioning;
using Microsoft.Data.Sqlite;

namespace Hadramout.Infrastructure;

internal enum HotspotCreateClaimState { DispatchStarted = 2, Indeterminate = 3 }
internal sealed record HotspotBoundClaimScope(HotspotCreateIntent Intent, string ServerName, HotspotCreateClaimState State);
internal sealed record HotspotStoredAcknowledgement(string? ReturnedId);
internal sealed record HotspotReviewScope(HotspotBoundClaimScope Scope, HotspotStoredAcknowledgement? Acknowledgement);
internal sealed record HotspotStoredCreationRecovery(string RemoteId, HotspotCreateClaimState ObservedState);
internal sealed record HotspotAcknowledgedScope(HotspotBoundClaimScope Scope, HotspotStoredAcknowledgement Acknowledgement);

// Local qualification only. No network I/O, production authorization,
// evidence of remote execution or permission to automatically retry.
// Future integration requires an exclusive managed-generation lease.
internal sealed class HotspotCreateClaimStore(string databasePath)
{
    [SupportedOSPlatform("windows")]
    internal HotspotVoucherCredentialLease? TryClaimForQualification(HotspotCreateIntent expected, string serverName,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ValidateServer(serverName);
        Guid id = expected.ReservationId;
        ValidateId(id);
        cancellationToken.ThrowIfCancellationRequested();
        using var c = DatabaseStore.OpenExisting(databasePath);
        using var tx = c.BeginTransaction(deferred: false);
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT State FROM hotspot_create_claims WHERE ReservationId=$id;";
        cmd.Parameters.AddWithValue("$id", id);
        cancellationToken.ThrowIfCancellationRequested();
        if (cmd.ExecuteScalar() is not null) return null;
        if (HotspotCreateIntentStore.Read(c, tx, id) != expected)
            throw new InvalidOperationException("Expected Hotspot intent no longer matches local scope.");
        var secret = HotspotVoucherCredentialStore.Load(c, tx, id);
        if (secret is null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            cmd.CommandText = "INSERT INTO hotspot_claim_servers(ReservationId,ServerName) VALUES($id,$server);";
            cmd.Parameters.AddWithValue("$server", serverName);
            cmd.ExecuteNonQuery();
            cmd.Parameters.RemoveAt("$server");
            cmd.CommandText = "INSERT INTO hotspot_create_claims(ReservationId,State) VALUES($id,2);";
            cmd.ExecuteNonQuery();
            // Cancellation observed before commit rolls back both rows. Once
            // commit begins, keep the irreversible claim and never rearm it.
            cancellationToken.ThrowIfCancellationRequested();
            tx.Commit();
            return secret;
        }
        catch { secret.Dispose(); throw; }
    }

    // Preserve historical claim visibility even when the current target changes.
    internal HotspotCreateClaimState? Read(Guid reservationId)
    {
        ValidateId(reservationId);
        if (!Path.IsPathFullyQualified(databasePath))
            throw new ArgumentException("Absolute database path required.", nameof(databasePath));
        using var c = DatabaseBackup.OpenRaw(databasePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(c);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT State FROM hotspot_create_claims WHERE ReservationId=$id;";
        cmd.Parameters.AddWithValue("$id", reservationId);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;
        return reader.GetInt32(0) switch
        {
            2 => HotspotCreateClaimState.DispatchStarted,
            3 => HotspotCreateClaimState.Indeterminate,
            _ => throw new InvalidDataException("Invalid retained Hotspot claim state.")
        };
    }

    // A committed claim remains consumed after interruption. Marking uncertainty
    // is monotonic; it does not assert that a command ever reached the router.
    internal bool TryMarkIndeterminate(Guid reservationId)
    {
        ValidateId(reservationId);
        using var c = DatabaseStore.OpenExisting(databasePath);
        using var tx = c.BeginTransaction(deferred: false);
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE hotspot_create_claims SET State=3 WHERE ReservationId=$id AND State=2 AND NOT EXISTS (SELECT 1 FROM hotspot_create_acknowledgements a WHERE a.ReservationId=$id);";
        cmd.Parameters.AddWithValue("$id", reservationId);
        bool changed = cmd.ExecuteNonQuery() == 1;
        tx.Commit();
        return changed;
    }

    // Compare exact history; a pre-claim or pre-uncertainty backup must never
    // rearm a reservation. Intent and ciphertext parity are checked separately.
    internal static void RequireEquivalentForRestore(string currentPath, string candidatePath)
    {
        using var current = DatabaseBackup.OpenRaw(currentPath, SqliteOpenMode.ReadOnly);
        using var candidate = DatabaseBackup.OpenRaw(candidatePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(current);
        DatabaseBackup.RequireIdentity(candidate);
        using var left = current.CreateCommand();
        using var right = candidate.CreateCommand();
        const string query = "SELECT ReservationId,State FROM hotspot_create_claims ORDER BY ReservationId COLLATE BINARY;";
        left.CommandText = query;
        right.CommandText = query;
        using var a = left.ExecuteReader();
        using var b = right.ExecuteReader();
        while (true)
        {
            bool hasA = a.Read(), hasB = b.Read();
            if (hasA != hasB) throw Conflict();
            if (!hasA) return;
            if (a.GetString(0) != b.GetString(0) || a.GetInt32(1) is not (2 or 3) ||
                a.GetInt32(1) != b.GetInt32(1)) throw Conflict();
        }
    }

    // Only a current, explicitly bound claim is eligible for later review.
    // Historical unbound v31 claims remain consumed, not inferred or repaired.
    internal HotspotBoundClaimScope ReadBoundScope(Guid reservationId)
    {
        ValidateId(reservationId);
        if (!Path.IsPathFullyQualified(databasePath))
            throw new ArgumentException("Absolute database path required.", nameof(databasePath));
        using var c = DatabaseBackup.OpenRaw(databasePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(c);
        using var tx = c.BeginTransaction(deferred: true);
        return ReadBoundScope(c, tx, reservationId);
    }

    private static HotspotBoundClaimScope ReadBoundScope(SqliteConnection c, SqliteTransaction tx, Guid reservationId)
    {
        var intent = HotspotCreateIntentStore.Read(c, tx, reservationId)
            ?? throw new InvalidOperationException("Current Hotspot intent required.");
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT s.ServerName,c.State FROM hotspot_claim_servers s
            JOIN hotspot_create_claims c ON c.ReservationId=s.ReservationId
            WHERE s.ReservationId=$id;
            """;
        cmd.Parameters.AddWithValue("$id", reservationId);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) throw new InvalidOperationException("Explicit bound Hotspot claim required.");
        string server = reader.GetString(0);
        ValidateServer(server);
        int state = reader.GetInt32(1);
        if (state is not (2 or 3)) throw new InvalidDataException("Invalid Hotspot claim state.");
        return new(intent, server, (HotspotCreateClaimState)state);
    }

    internal static void RequireEquivalentServerScopesForRestore(string currentPath, string candidatePath)
    {
        using var current = DatabaseBackup.OpenRaw(currentPath, SqliteOpenMode.ReadOnly);
        using var candidate = DatabaseBackup.OpenRaw(candidatePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(current);
        DatabaseBackup.RequireIdentity(candidate);
        using var left = current.CreateCommand();
        using var right = candidate.CreateCommand();
        const string query = """
            SELECT s.ReservationId,s.ServerName,c.State
            FROM hotspot_claim_servers s LEFT JOIN hotspot_create_claims c ON c.ReservationId=s.ReservationId
            ORDER BY s.ReservationId COLLATE BINARY;
            """;
        left.CommandText = query;
        right.CommandText = query;
        using var a = left.ExecuteReader();
        using var b = right.ExecuteReader();
        while (true)
        {
            bool hasA = a.Read(), hasB = b.Read();
            if (hasA != hasB) throw Conflict();
            if (!hasA) return;
            if (a.IsDBNull(2) || b.IsDBNull(2) || a.GetInt32(2) is not (2 or 3) ||
                a.GetInt32(2) != b.GetInt32(2) || a.GetString(0) != b.GetString(0) ||
                a.GetString(1) != b.GetString(1)) throw Conflict();
            ValidateServer(a.GetString(1));
        }
    }

    // Only the qualification caller with the exclusive authenticated stream
    // may supply the receipt. Persistence does not authenticate its provenance.
    internal bool TryRecordAcknowledgement(HotspotBoundClaimScope expected, HotspotCreateWireReceipt receipt)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(receipt);
        if (receipt.Outcome != HotspotCreateWireOutcome.Acknowledged ||
            (receipt.ReturnedId is not null && !UserManager6Records.IsOpaqueRemoteId(receipt.ReturnedId)))
            throw new ArgumentException("Valid Hotspot acknowledgement required.", nameof(receipt));
        Guid id = expected.Intent.ReservationId;
        ValidateId(id);
        using var c = DatabaseStore.OpenExisting(databasePath);
        using var tx = c.BeginTransaction(deferred: false);
        if (expected.State != HotspotCreateClaimState.DispatchStarted || ReadBoundScope(c, tx, id) != expected)
            throw Conflict();
        if (ReadCreationRecovery(c, tx, id) is not null) throw Conflict();
        var existing = ReadAcknowledgement(c, tx, id);
        if (existing is not null)
        {
            if (existing.ReturnedId != receipt.ReturnedId) throw Conflict();
            return false;
        }
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO hotspot_create_acknowledgements(ReservationId,RemoteId) VALUES($id,$remote);";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$remote", (object?)receipt.ReturnedId ?? DBNull.Value);
        cmd.ExecuteNonQuery();
        tx.Commit();
        return true;
    }

    // Null record = no receipt. Null returned ID within a record = bare receipt.
    internal HotspotStoredAcknowledgement? ReadAcknowledgement(Guid reservationId)
    {
        ValidateId(reservationId);
        if (!Path.IsPathFullyQualified(databasePath))
            throw new ArgumentException("Absolute database path required.", nameof(databasePath));
        using var c = DatabaseBackup.OpenRaw(databasePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(c);
        using var tx = c.BeginTransaction(deferred: true);
        return ReadAcknowledgement(c, tx, reservationId);
    }

    private static HotspotStoredAcknowledgement? ReadAcknowledgement(SqliteConnection c, SqliteTransaction tx, Guid id)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT a.RemoteId,claim.State,s.ServerName
            FROM hotspot_create_acknowledgements a
            LEFT JOIN hotspot_create_claims claim ON claim.ReservationId=a.ReservationId
            LEFT JOIN hotspot_claim_servers s ON s.ReservationId=a.ReservationId
            WHERE a.ReservationId=$id;
            """;
        cmd.Parameters.AddWithValue("$id", id);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;
        if (reader.IsDBNull(1) || reader.GetInt32(1) != 2 || reader.IsDBNull(2)) throw Conflict();
        ValidateServer(reader.GetString(2));
        string? returned = reader.IsDBNull(0) ? null : reader.GetString(0);
        if (returned is not null && !UserManager6Records.IsOpaqueRemoteId(returned))
            throw Conflict();
        return new(returned);
    }

    internal static void RequireEquivalentAcknowledgementsForRestore(string currentPath, string candidatePath)
    {
        using var current = DatabaseBackup.OpenRaw(currentPath, SqliteOpenMode.ReadOnly);
        using var candidate = DatabaseBackup.OpenRaw(candidatePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(current);
        DatabaseBackup.RequireIdentity(candidate);
        using var left = current.CreateCommand();
        using var right = candidate.CreateCommand();
        const string query = """
            SELECT a.ReservationId,a.RemoteId,c.State,s.ServerName
            FROM hotspot_create_acknowledgements a
            LEFT JOIN hotspot_create_claims c ON c.ReservationId=a.ReservationId
            LEFT JOIN hotspot_claim_servers s ON s.ReservationId=a.ReservationId
            ORDER BY a.ReservationId COLLATE BINARY;
            """;
        left.CommandText = query;
        right.CommandText = query;
        using var a = left.ExecuteReader();
        using var b = right.ExecuteReader();
        while (true)
        {
            bool hasA = a.Read(), hasB = b.Read();
            if (hasA != hasB) throw Conflict();
            if (!hasA) return;
            if (a.GetString(0) != b.GetString(0) || !Equals(a.GetValue(1), b.GetValue(1)) ||
                a.IsDBNull(2) || b.IsDBNull(2) || a.GetInt32(2) != 2 || b.GetInt32(2) != 2 ||
                a.IsDBNull(3) || b.IsDBNull(3) || a.GetString(3) != b.GetString(3) ||
                (!a.IsDBNull(1) && !UserManager6Records.IsOpaqueRemoteId(a.GetString(1))))
                throw Conflict();
            ValidateServer(a.GetString(3));
        }
    }

    internal HotspotAcknowledgedScope ReadAcknowledgedScope(Guid reservationId)
    {
        ValidateId(reservationId);
        if (!Path.IsPathFullyQualified(databasePath))
            throw new ArgumentException("Absolute database path required.", nameof(databasePath));
        using var c = DatabaseBackup.OpenRaw(databasePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(c);
        using var tx = c.BeginTransaction(deferred: true);
        return ReadAcknowledgedScope(c, tx, reservationId);
    }

    private static HotspotAcknowledgedScope ReadAcknowledgedScope(SqliteConnection c, SqliteTransaction tx, Guid id)
    {
        var scope = ReadBoundScope(c, tx, id);
        var ack = ReadAcknowledgement(c, tx, id) ?? throw Conflict();
        if (scope.State != HotspotCreateClaimState.DispatchStarted) throw Conflict();
        return new(scope, ack);
    }

    // Only qualified callers supply observations from the exact independent
    // readback. This store cannot authenticate their provenance or freshness.
    internal bool TryRecordDisabledObservation(HotspotAcknowledgedScope expected, HotspotDisabledObservation? observed)
    {
        ArgumentNullException.ThrowIfNull(expected);
        if (observed is null) return false;
        string? returned = expected.Acknowledgement.ReturnedId;
        if (!UserManager6Records.IsOpaqueRemoteId(observed.RemoteId) ||
            observed.ReturnedIdMatched != (returned is not null) ||
            (returned is not null && observed.RemoteId != returned))
            throw new ArgumentException("Valid matching Hotspot observation required.", nameof(observed));
        Guid id = expected.Scope.Intent.ReservationId;
        ValidateId(id);
        using var c = DatabaseStore.OpenExisting(databasePath);
        using var tx = c.BeginTransaction(deferred: false);
        if (ReadAcknowledgedScope(c, tx, id) != expected) throw Conflict();
        string? existing = ReadDisabledObservationId(c, tx, id);
        if (existing is not null)
        {
            if (existing != observed.RemoteId) throw Conflict();
            return false;
        }
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO hotspot_disabled_observations(ReservationId,RemoteId) VALUES($id,$remote);";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$remote", observed.RemoteId);
        cmd.ExecuteNonQuery();
        tx.Commit();
        return true;
    }

    internal string? ReadDisabledObservationId(Guid reservationId)
    {
        ValidateId(reservationId);
        if (!Path.IsPathFullyQualified(databasePath))
            throw new ArgumentException("Absolute database path required.", nameof(databasePath));
        using var c = DatabaseBackup.OpenRaw(databasePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(c);
        using var tx = c.BeginTransaction(deferred: true);
        return ReadDisabledObservationId(c, tx, reservationId);
    }

    private static string? ReadDisabledObservationId(SqliteConnection c, SqliteTransaction tx, Guid id)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = ObservationProjection + " WHERE o.ReservationId=$id;";
        cmd.Parameters.AddWithValue("$id", id);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;
        return ValidateObservation(reader);
    }

    private const string ObservationProjection = """
        SELECT o.ReservationId,o.RemoteId,a.ReservationId,a.RemoteId,c.State,s.ServerName
        FROM hotspot_disabled_observations o
        LEFT JOIN hotspot_create_acknowledgements a ON a.ReservationId=o.ReservationId
        LEFT JOIN hotspot_create_claims c ON c.ReservationId=o.ReservationId
        LEFT JOIN hotspot_claim_servers s ON s.ReservationId=o.ReservationId
        """;

    private static string ValidateObservation(SqliteDataReader reader)
    {
        if (reader.IsDBNull(1) || reader.IsDBNull(2) || reader.IsDBNull(4) ||
            reader.GetInt32(4) != 2 || reader.IsDBNull(5)) throw Conflict();
        string id = reader.GetString(1);
        if (!UserManager6Records.IsOpaqueRemoteId(id) ||
            (!reader.IsDBNull(3) && reader.GetString(3) != id)) throw Conflict();
        ValidateServer(reader.GetString(5));
        return id;
    }

    internal static void RequireEquivalentDisabledObservationsForRestore(string currentPath, string candidatePath)
    {
        using var current = DatabaseBackup.OpenRaw(currentPath, SqliteOpenMode.ReadOnly);
        using var candidate = DatabaseBackup.OpenRaw(candidatePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(current);
        DatabaseBackup.RequireIdentity(candidate);
        using var left = current.CreateCommand();
        using var right = candidate.CreateCommand();
        left.CommandText = ObservationProjection + " ORDER BY o.ReservationId COLLATE BINARY;";
        right.CommandText = left.CommandText;
        using var a = left.ExecuteReader();
        using var b = right.ExecuteReader();
        while (true)
        {
            bool hasA = a.Read(), hasB = b.Read();
            if (hasA != hasB) throw Conflict();
            if (!hasA) return;
            if (ValidateObservation(a) != ValidateObservation(b) || a.GetString(0) != b.GetString(0) ||
                !Equals(a.GetValue(3), b.GetValue(3)) || a.GetString(5) != b.GetString(5))
                throw Conflict();
        }
    }

    internal HotspotBoundClaimScope ReadUnacknowledgedScope(Guid reservationId)
    {
        ValidateId(reservationId);
        if (!Path.IsPathFullyQualified(databasePath))
            throw new ArgumentException("Absolute database path required.", nameof(databasePath));
        using var c = DatabaseBackup.OpenRaw(databasePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(c);
        using var tx = c.BeginTransaction(deferred: true);
        return ReadUnacknowledgedScope(c, tx, reservationId);
    }

    private static HotspotBoundClaimScope ReadUnacknowledgedScope(SqliteConnection c, SqliteTransaction tx, Guid id)
    {
        var scope = ReadBoundScope(c, tx, id);
        if (ReadAcknowledgement(c, tx, id) is not null) throw Conflict();
        return scope;
    }

    // Caller supplies positive independent readback on the exact bound scope,
    // without a returned wire ID. Never synthesize a receipt or authorize retry.
    internal bool TryRecordCreationRecovery(HotspotBoundClaimScope expected, HotspotDisabledObservation? observed)
    {
        ArgumentNullException.ThrowIfNull(expected);
        if (observed is null) return false;
        if (!UserManager6Records.IsOpaqueRemoteId(observed.RemoteId) || observed.ReturnedIdMatched)
            throw new ArgumentException("Valid unacknowledged Hotspot observation required.", nameof(observed));
        Guid id = expected.Intent.ReservationId;
        ValidateId(id);
        using var c = DatabaseStore.OpenExisting(databasePath);
        using var tx = c.BeginTransaction(deferred: false);
        if (ReadUnacknowledgedScope(c, tx, id) != expected) throw Conflict();
        var existing = ReadCreationRecovery(c, tx, id);
        if (existing is not null)
        {
            if (existing.RemoteId != observed.RemoteId) throw Conflict();
            return false;
        }
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO hotspot_creation_recoveries(ReservationId,RemoteId,ObservedState) VALUES($id,$remote,$state);";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$remote", observed.RemoteId);
        cmd.Parameters.AddWithValue("$state", (int)expected.State);
        cmd.ExecuteNonQuery();
        tx.Commit();
        return true;
    }

    internal HotspotStoredCreationRecovery? ReadCreationRecovery(Guid reservationId)
    {
        ValidateId(reservationId);
        if (!Path.IsPathFullyQualified(databasePath))
            throw new ArgumentException("Absolute database path required.", nameof(databasePath));
        using var c = DatabaseBackup.OpenRaw(databasePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(c);
        using var tx = c.BeginTransaction(deferred: true);
        return ReadCreationRecovery(c, tx, reservationId);
    }

    private static HotspotStoredCreationRecovery? ReadCreationRecovery(SqliteConnection c, SqliteTransaction tx, Guid id)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = RecoveryProjection + " WHERE r.ReservationId=$id;";
        cmd.Parameters.AddWithValue("$id", id);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ValidateRecovery(reader) : null;
    }

    private const string RecoveryProjection = """
        SELECT r.ReservationId,r.RemoteId,r.ObservedState,c.State,s.ServerName,a.ReservationId
        FROM hotspot_creation_recoveries r
        LEFT JOIN hotspot_create_claims c ON c.ReservationId=r.ReservationId
        LEFT JOIN hotspot_claim_servers s ON s.ReservationId=r.ReservationId
        LEFT JOIN hotspot_create_acknowledgements a ON a.ReservationId=r.ReservationId
        """;

    private static HotspotStoredCreationRecovery ValidateRecovery(SqliteDataReader reader)
    {
        if (reader.IsDBNull(1) || reader.IsDBNull(2) || reader.IsDBNull(3) ||
            reader.IsDBNull(4) || !reader.IsDBNull(5)) throw Conflict();
        string remote = reader.GetString(1);
        int observed = reader.GetInt32(2), current = reader.GetInt32(3);
        if (!UserManager6Records.IsOpaqueRemoteId(remote) || observed is not (2 or 3) ||
            current is not (2 or 3) || observed > current) throw Conflict();
        ValidateServer(reader.GetString(4));
        return new(remote, (HotspotCreateClaimState)observed);
    }

    internal static void RequireEquivalentCreationRecoveriesForRestore(string currentPath, string candidatePath)
    {
        using var current = DatabaseBackup.OpenRaw(currentPath, SqliteOpenMode.ReadOnly);
        using var candidate = DatabaseBackup.OpenRaw(candidatePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(current);
        DatabaseBackup.RequireIdentity(candidate);
        using var left = current.CreateCommand();
        using var right = candidate.CreateCommand();
        left.CommandText = RecoveryProjection + " ORDER BY r.ReservationId COLLATE BINARY;";
        right.CommandText = left.CommandText;
        using var a = left.ExecuteReader();
        using var b = right.ExecuteReader();
        while (true)
        {
            bool hasA = a.Read(), hasB = b.Read();
            if (hasA != hasB) throw Conflict();
            if (!hasA) return;
            if (ValidateRecovery(a) != ValidateRecovery(b) || a.GetString(0) != b.GetString(0) ||
                a.GetInt32(3) != b.GetInt32(3) || a.GetString(4) != b.GetString(4))
                throw Conflict();
        }
    }

    // Snapshot the exact current bound intent and receipt together. No permission
    // to create, activate or connect is derived from this snapshot.
    internal HotspotReviewScope ReadReviewScope(Guid reservationId)
    {
        ValidateId(reservationId);
        if (!Path.IsPathFullyQualified(databasePath))
            throw new ArgumentException("Absolute database path required.", nameof(databasePath));
        using var c = DatabaseBackup.OpenRaw(databasePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(c);
        using var tx = c.BeginTransaction(deferred: true);
        var scope = ReadBoundScope(c, tx, reservationId);
        var ack = ReadAcknowledgement(c, tx, reservationId);
        // Validate retained evidence even when a new observation is absent.
        var recovery = ReadCreationRecovery(c, tx, reservationId);
        var observation = ReadDisabledObservationId(c, tx, reservationId);
        if ((ack is not null && recovery is not null) || (ack is null && observation is not null))
            throw Conflict();
        return new(scope, ack);
    }

    private static void ValidateServer(string serverName)
    {
        HotspotRecords.ValidateName(serverName, nameof(serverName));
        if (string.Equals(serverName, "all", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("An explicit isolated Hotspot server is required.", nameof(serverName));
    }

    private static void ValidateId(Guid id)
    {
        if (id == Guid.Empty) throw new ArgumentException("Reservation identity required.", nameof(id));
    }

    private static InvalidOperationException Conflict() =>
        new("Hotspot claim evidence differs; reconciliation required.");
}
