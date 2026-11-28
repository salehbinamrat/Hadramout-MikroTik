using System.Runtime.Versioning;
using Microsoft.Data.Sqlite;

namespace Hadramout.Infrastructure;

internal enum UserManager7CreateClaimState { DispatchStarted = 2, Indeterminate = 3 }
internal sealed record UserManager7UncertainCreationScope(UserManager7CreateIntent Intent, UserManager7CreateClaimState State);
internal sealed record UserManager7UncertainCreationReview(UserManager7UncertainCreationScope Scope,
    UserManager7DisabledCreationObservation? Observation);
internal sealed record UserManager7StoredRecovery(UserManager7CreateClaimState StateAtObservation, string RemoteId);
internal sealed record UserManager7ProfileLinkScope(UserManager7CreateIntent Intent,
    UserManager7CreateClaimState ClaimState, string RemoteId, bool FromRecovery);
internal enum UserManager7ProfileLinkPreflightState
{
    ServiceDisabled, PolicyUnknown, ProfilesNotUsed, AccountNotVisible,
    ProfileNotVisible, GroupNotVisible, AssignmentsVisible, NoVisibleConflict
}
internal sealed record UserManager7ProfileLinkPreflightEvidence(UserManager7ProfileLinkPreflightState State,
    UserManager7Profile? Profile = null, UserManager7GroupIdentity? Group = null,
    IReadOnlyList<UserManager7Assignment>? Assignments = null);
internal sealed record UserManager7StoredAcknowledgement(string? ReturnedId);
internal sealed record UserManager7ReadbackScope(UserManager7CreateIntent Intent, UserManager7StoredAcknowledgement Acknowledgement);
internal sealed record UserManager7ReadbackEvidence(UserManager7ReadbackScope Scope, UserManager7DisabledCreationObservation? Observation);

// Local qualification primitive only. No network I/O, no authorization or proof
// of remote execution. An exclusive managed-generation lease is required for
// future production integration.
internal sealed class UserManager7CreateClaimStore(string databasePath)
{
    [SupportedOSPlatform("windows")]
    internal UserManager6VoucherSecretLease? TryClaimForQualification(Guid reservationId)
    {
        ValidateId(reservationId);
        using var c = DatabaseStore.OpenExisting(databasePath);
        using var tx = c.BeginTransaction(deferred: false);
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT State FROM um7_create_claims WHERE ReservationId=$id;";
        cmd.Parameters.AddWithValue("$id", reservationId);
        if (cmd.ExecuteScalar() is not null) return null;
        // Validation is in the same write transaction as the insert. No lease
        // escapes on missing secret, invalid scope, decrypt or commit failure.
        var secret = UserManager7VoucherSecretStore.Load(c, tx, reservationId);
        if (secret is null) return null;
        try
        {
            cmd.CommandText = "INSERT INTO um7_create_claims(ReservationId,State) VALUES($id,2);";
            cmd.ExecuteNonQuery();
            tx.Commit();
            return secret;
        }
        catch { secret.Dispose(); throw; }
    }

    internal UserManager7CreateClaimState? Read(Guid reservationId)
    {
        ValidateId(reservationId);
        if (!Path.IsPathFullyQualified(databasePath))
            throw new ArgumentException("Absolute database path required.", nameof(databasePath));
        using var c = DatabaseBackup.OpenRaw(databasePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(c);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT State FROM um7_create_claims WHERE ReservationId=$id;";
        cmd.Parameters.AddWithValue("$id", reservationId);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;
        return reader.GetInt32(0) switch
        {
            2 => UserManager7CreateClaimState.DispatchStarted,
            3 => UserManager7CreateClaimState.Indeterminate,
            _ => throw new InvalidDataException("Invalid UM7 creation claim state.")
        };
    }

    internal bool TryMarkIndeterminate(Guid reservationId)
    {
        ValidateId(reservationId);
        using var c = DatabaseStore.OpenExisting(databasePath);
        using var tx = c.BeginTransaction(deferred: false);
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE um7_create_claims SET State=3 WHERE ReservationId=$id AND State=2
            AND NOT EXISTS (SELECT 1 FROM um7_create_acknowledgements WHERE ReservationId=$id);
            """;
        cmd.Parameters.AddWithValue("$id", reservationId);
        bool changed = cmd.ExecuteNonQuery() == 1;
        tx.Commit();
        return changed;
    }

    // The caller must have received the receipt on the exclusively held
    // qualification stream. This API itself does not authenticate a receipt.
    // Persist a separate fact without rearming the original claim.
    internal bool TryRecordAcknowledgement(Guid reservationId, UserManager7CreateWireReceipt receipt)
    {
        ValidateId(reservationId);
        ArgumentNullException.ThrowIfNull(receipt);
        if (receipt.Outcome != UserManager7CreateWireOutcome.Acknowledged ||
            (receipt.ReturnedId is not null && !UserManager6Records.IsOpaqueRemoteId(receipt.ReturnedId)))
            throw new ArgumentException("Valid UM7 acknowledgement required.", nameof(receipt));
        using var c = DatabaseStore.OpenExisting(databasePath);
        using var tx = c.BeginTransaction(deferred: false);
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO um7_create_acknowledgements(ReservationId,RemoteId)
            SELECT ReservationId,$remoteId FROM um7_create_claims WHERE ReservationId=$id AND State=2
                AND NOT EXISTS (SELECT 1 FROM um7_create_acknowledgements WHERE ReservationId=$id)
                AND NOT EXISTS (SELECT 1 FROM um7_recovery_evidence WHERE ReservationId=$id);
            """;
        cmd.Parameters.AddWithValue("$id", reservationId);
        cmd.Parameters.AddWithValue("$remoteId", (object?)receipt.ReturnedId ?? DBNull.Value);
        bool changed = cmd.ExecuteNonQuery() == 1;
        tx.Commit();
        return changed;
    }

    // Null record = no receipt. A record with null ID = bare acknowledgement.
    internal UserManager7StoredAcknowledgement? ReadAcknowledgement(Guid reservationId)
    {
        ValidateId(reservationId);
        if (!Path.IsPathFullyQualified(databasePath))
            throw new ArgumentException("Absolute database path required.", nameof(databasePath));
        using var c = DatabaseBackup.OpenRaw(databasePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(c);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT RemoteId FROM um7_create_acknowledgements WHERE ReservationId=$id;";
        cmd.Parameters.AddWithValue("$id", reservationId);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;
        string? id = reader.IsDBNull(0) ? null : reader.GetString(0);
        if (id is not null && !UserManager6Records.IsOpaqueRemoteId(id))
            throw new InvalidDataException("Invalid retained UM7 acknowledgement.");
        return new(id);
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
            SELECT a.ReservationId,a.RemoteId,claim.State
            FROM um7_create_acknowledgements a LEFT JOIN um7_create_claims claim ON claim.ReservationId=a.ReservationId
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
            if (a.GetString(0) != b.GetString(0) || a.IsDBNull(2) || b.IsDBNull(2) ||
                a.GetInt32(2) != 2 || b.GetInt32(2) != 2 || !Equals(a.GetValue(1), b.GetValue(1)))
                throw Conflict();
            if (!a.IsDBNull(1) && !UserManager6Records.IsOpaqueRemoteId(a.GetString(1))) throw Conflict();
        }
    }

    // No receipt is invented: only a retained unacknowledged claim can be reviewed.
    internal UserManager7UncertainCreationScope ReadUncertainCreationScope(Guid reservationId)
    {
        ValidateId(reservationId);
        if (!Path.IsPathFullyQualified(databasePath))
            throw new ArgumentException("Absolute database path required.", nameof(databasePath));
        using var c = DatabaseBackup.OpenRaw(databasePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(c);
        using var tx = c.BeginTransaction(deferred: true);
        return ReadUncertainCreationScope(c, tx, reservationId);
    }

    private static UserManager7UncertainCreationScope ReadUncertainCreationScope(
        SqliteConnection c, SqliteTransaction tx, Guid reservationId)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT i.ReservationId,i.BackendId,i.RouterId,i.BatchId,i.PlanId,i.Username,i.PlanName,
                   i.LeafSha256,i.ProfileName,i.GroupName,claim.State
            FROM um7_create_intents i
            JOIN um7_create_claims claim ON claim.ReservationId=i.ReservationId AND claim.State IN (2,3)
            JOIN um7_voucher_secrets secret ON secret.ReservationId=i.ReservationId
            JOIN voucher_reservations v ON v.Id=i.ReservationId AND v.BackendId=i.BackendId AND v.BatchId=i.BatchId AND v.Username=i.Username
            JOIN backends b ON b.Id=i.BackendId AND b.Kind=3 AND b.RouterId=i.RouterId
            JOIN voucher_batches batch ON batch.Id=i.BatchId AND batch.BackendId=i.BackendId AND batch.PlanId=i.PlanId
            JOIN plans p ON p.Id=i.PlanId AND p.BackendId=i.BackendId AND p.Name=i.PlanName
            JOIN router_targets t ON t.RouterId=i.RouterId AND t.LeafSha256=i.LeafSha256
            WHERE i.ReservationId=$id
                AND NOT EXISTS (SELECT 1 FROM um7_create_acknowledgements a WHERE a.ReservationId=i.ReservationId)
                AND NOT EXISTS (SELECT 1 FROM um6_create_journal j WHERE j.ReservationId=i.ReservationId);
            """;
        cmd.Parameters.AddWithValue("$id", reservationId);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) throw new InvalidOperationException("Valid unacknowledged UM7 claim required.");
        var intent = new UserManager7CreateIntent(reader.GetGuid(0),reader.GetGuid(1),reader.GetGuid(2),
            reader.GetGuid(3),reader.GetGuid(4),reader.GetString(5),reader.GetString(6),reader.GetString(7),
            reader.GetString(8),reader.GetString(9));
        UserManager6Records.ValidateKey(intent.Username, nameof(intent.Username));
        UserManager6Records.ValidateKey(intent.GroupName, nameof(intent.GroupName));
        UserManager6Records.ValidateKey(intent.ProfileName, nameof(intent.ProfileName));
        return new(intent, (UserManager7CreateClaimState)reader.GetInt32(10));
    }

    // Only positive observations from a qualified caller can be retained.
    // No acknowledgement or change to the claim is synthesized.
    internal bool TryRecordRecoveryObservation(UserManager7UncertainCreationReview review)
    {
        ArgumentNullException.ThrowIfNull(review);
        var scope = review.Scope;
        ValidateId(scope.Intent.ReservationId);
        var observed = review.Observation;
        if (observed is null) return false;
        if (observed.ReturnedIdMatched || !UserManager6Records.IsOpaqueRemoteId(observed.RemoteId))
            throw new ArgumentException("Valid unacknowledged UM7 observation required.", nameof(review));
        using var c = DatabaseStore.OpenExisting(databasePath);
        using var tx = c.BeginTransaction(deferred: false);
        if (ReadUncertainCreationScope(c, tx, scope.Intent.ReservationId) != scope)
            throw new InvalidOperationException("UM7 creation scope changed during recovery.");
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("$id", scope.Intent.ReservationId);
        cmd.CommandText = "SELECT RemoteId FROM um7_recovery_evidence WHERE ReservationId=$id;";
        if (cmd.ExecuteScalar() is string existing)
        {
            if (existing != observed.RemoteId) throw Conflict();
            return false;
        }
        cmd.CommandText = """
            INSERT INTO um7_recovery_evidence(ReservationId,StateAtObservation,RemoteId)
            VALUES($id,$state,$remote);
            """;
        cmd.Parameters.AddWithValue("$state", (int)scope.State);
        cmd.Parameters.AddWithValue("$remote", observed.RemoteId);
        cmd.ExecuteNonQuery();
        tx.Commit();
        return true;
    }

    internal UserManager7StoredRecovery? ReadRecoveryEvidence(Guid reservationId)
    {
        ValidateId(reservationId);
        if (!Path.IsPathFullyQualified(databasePath))
            throw new ArgumentException("Absolute database path required.", nameof(databasePath));
        using var c = DatabaseBackup.OpenRaw(databasePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(c);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT StateAtObservation,RemoteId FROM um7_recovery_evidence WHERE ReservationId=$id;";
        cmd.Parameters.AddWithValue("$id", reservationId);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;
        int state = reader.GetInt32(0);
        string remote = reader.GetString(1);
        if (state is not (2 or 3) || !UserManager6Records.IsOpaqueRemoteId(remote))
            throw new InvalidDataException("Invalid retained UM7 recovery evidence.");
        return new((UserManager7CreateClaimState)state, remote);
    }

    internal static void RequireEquivalentRecoveryForRestore(string currentPath, string candidatePath)
    {
        using var current = DatabaseBackup.OpenRaw(currentPath, SqliteOpenMode.ReadOnly);
        using var candidate = DatabaseBackup.OpenRaw(candidatePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(current);
        DatabaseBackup.RequireIdentity(candidate);
        using var left = current.CreateCommand();
        using var right = candidate.CreateCommand();
        const string query = """
            SELECT r.ReservationId,r.StateAtObservation,r.RemoteId,
                CASE WHEN claim.State IN (2,3)
                    AND (r.StateAtObservation=2 OR (r.StateAtObservation=3 AND claim.State=3))
                    AND a.ReservationId IS NULL THEN 1 ELSE 0 END
            FROM um7_recovery_evidence r
            LEFT JOIN um7_create_claims claim ON claim.ReservationId=r.ReservationId
            LEFT JOIN um7_create_acknowledgements a ON a.ReservationId=r.ReservationId
            ORDER BY r.ReservationId COLLATE BINARY;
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
            if (a.GetInt32(3) != 1 || b.GetInt32(3) != 1 ||
                a.GetString(0) != b.GetString(0) || a.GetInt32(1) != b.GetInt32(1) ||
                !UserManager6Records.IsOpaqueRemoteId(a.GetString(2)) || a.GetString(2) != b.GetString(2))
                throw Conflict();
        }
    }

    // Require positive retained identity evidence; acknowledgement alone is not enough.
    // This scope is not permission to link or activate a voucher.
    internal UserManager7ProfileLinkScope ReadProfileLinkScope(Guid reservationId)
    {
        ValidateId(reservationId);
        if (!Path.IsPathFullyQualified(databasePath))
            throw new ArgumentException("Absolute database path required.", nameof(databasePath));
        using var c = DatabaseBackup.OpenRaw(databasePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(c);
        using var tx = c.BeginTransaction(deferred: true);
        return ReadProfileLinkScope(c, tx, reservationId);
    }

    internal static UserManager7ProfileLinkScope ReadProfileLinkScope(SqliteConnection c, SqliteTransaction tx, Guid reservationId)
    {
        ValidateId(reservationId);
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT i.ReservationId,i.BackendId,i.RouterId,i.BatchId,i.PlanId,i.Username,i.PlanName,
                   i.LeafSha256,i.ProfileName,i.GroupName,claim.State,
                   COALESCE(o.RemoteId,r.RemoteId), CASE WHEN r.ReservationId IS NOT NULL THEN 1 ELSE 0 END
            FROM um7_create_intents i
            JOIN um7_create_claims claim ON claim.ReservationId=i.ReservationId AND claim.State IN (2,3)
            JOIN um7_voucher_secrets secret ON secret.ReservationId=i.ReservationId
            JOIN voucher_reservations v ON v.Id=i.ReservationId AND v.BackendId=i.BackendId AND v.BatchId=i.BatchId AND v.Username=i.Username
            JOIN backends b ON b.Id=i.BackendId AND b.Kind=3 AND b.RouterId=i.RouterId
            JOIN voucher_batches batch ON batch.Id=i.BatchId AND batch.BackendId=i.BackendId AND batch.PlanId=i.PlanId
            JOIN plans p ON p.Id=i.PlanId AND p.BackendId=i.BackendId AND p.Name=i.PlanName
            JOIN router_targets t ON t.RouterId=i.RouterId AND t.LeafSha256=i.LeafSha256
            LEFT JOIN um7_create_acknowledgements a ON a.ReservationId=i.ReservationId
            LEFT JOIN um7_disabled_observations o ON o.ReservationId=i.ReservationId
            LEFT JOIN um7_recovery_evidence r ON r.ReservationId=i.ReservationId
            WHERE i.ReservationId=$id
                AND NOT EXISTS (SELECT 1 FROM um6_create_journal j WHERE j.ReservationId=i.ReservationId)
                AND ((o.ReservationId IS NOT NULL AND a.ReservationId IS NOT NULL AND claim.State=2
                      AND (a.RemoteId IS NULL OR a.RemoteId=o.RemoteId) AND r.ReservationId IS NULL)
                    OR (r.ReservationId IS NOT NULL AND a.ReservationId IS NULL AND o.ReservationId IS NULL
                        AND (r.StateAtObservation=2 OR (r.StateAtObservation=3 AND claim.State=3))));
            """;
        cmd.Parameters.AddWithValue("$id", reservationId);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) throw new InvalidOperationException("Positive bound UM7 creation evidence required.");
        var intent = new UserManager7CreateIntent(reader.GetGuid(0),reader.GetGuid(1),reader.GetGuid(2),
            reader.GetGuid(3),reader.GetGuid(4),reader.GetString(5),reader.GetString(6),reader.GetString(7),
            reader.GetString(8),reader.GetString(9));
        UserManager6Records.ValidateKey(intent.Username, nameof(intent.Username));
        UserManager6Records.ValidateKey(intent.GroupName, nameof(intent.GroupName));
        UserManager6Records.ValidateKey(intent.ProfileName, nameof(intent.ProfileName));
        string remote = reader.GetString(11);
        if (!UserManager6Records.IsOpaqueRemoteId(remote))
            throw new InvalidDataException("Invalid retained UM7 creation identity.");
        return new(intent, (UserManager7CreateClaimState)reader.GetInt32(10), remote, reader.GetInt32(12)==1);
    }

    internal UserManager7ReadbackScope ReadAcknowledgedScope(Guid reservationId)
    {
        ValidateId(reservationId);
        if (!Path.IsPathFullyQualified(databasePath))
            throw new ArgumentException("Absolute database path required.", nameof(databasePath));
        using var c = DatabaseBackup.OpenRaw(databasePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(c);
        using var tx = c.BeginTransaction(deferred: true);
        return ReadAcknowledgedScope(c, tx, reservationId);
    }

    private static UserManager7ReadbackScope ReadAcknowledgedScope(SqliteConnection c, SqliteTransaction tx, Guid reservationId)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT i.ReservationId,i.BackendId,i.RouterId,i.BatchId,i.PlanId,i.Username,i.PlanName,
                   i.LeafSha256,i.ProfileName,i.GroupName,a.RemoteId
            FROM um7_create_intents i
            JOIN um7_create_claims claim ON claim.ReservationId=i.ReservationId AND claim.State=2
            JOIN um7_create_acknowledgements a ON a.ReservationId=i.ReservationId
            JOIN um7_voucher_secrets secret ON secret.ReservationId=i.ReservationId
            JOIN voucher_reservations v ON v.Id=i.ReservationId AND v.BackendId=i.BackendId AND v.BatchId=i.BatchId AND v.Username=i.Username
            JOIN backends b ON b.Id=i.BackendId AND b.Kind=3 AND b.RouterId=i.RouterId
            JOIN voucher_batches batch ON batch.Id=i.BatchId AND batch.BackendId=i.BackendId AND batch.PlanId=i.PlanId
            JOIN plans p ON p.Id=i.PlanId AND p.BackendId=i.BackendId AND p.Name=i.PlanName
            JOIN router_targets t ON t.RouterId=i.RouterId AND t.LeafSha256=i.LeafSha256
            WHERE i.ReservationId=$id
                AND NOT EXISTS (SELECT 1 FROM um6_create_journal j WHERE j.ReservationId=i.ReservationId);
            """;
        cmd.Parameters.AddWithValue("$id", reservationId);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) throw new InvalidOperationException("Valid bound UM7 acknowledgement required.");
        var intent = new UserManager7CreateIntent(reader.GetGuid(0),reader.GetGuid(1),reader.GetGuid(2),
            reader.GetGuid(3),reader.GetGuid(4),reader.GetString(5),reader.GetString(6),reader.GetString(7),
            reader.GetString(8),reader.GetString(9));
        UserManager6Records.ValidateKey(intent.Username, nameof(intent.Username));
        UserManager6Records.ValidateKey(intent.GroupName, nameof(intent.GroupName));
        UserManager6Records.ValidateKey(intent.ProfileName, nameof(intent.ProfileName));
        string? returned = reader.IsDBNull(10) ? null : reader.GetString(10);
        if (returned is not null && !UserManager6Records.IsOpaqueRemoteId(returned))
            throw new InvalidDataException("Invalid retained UM7 acknowledgement.");
        return new(intent, new(returned));
    }

    // A qualification caller supplies a positive observation obtained from the
    // exact retained scope. This API is not an authentication boundary.
    internal bool TryRecordDisabledObservation(UserManager7ReadbackEvidence evidence)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        var scope = evidence.Scope;
        ValidateId(scope.Intent.ReservationId);
        var observation = evidence.Observation;
        if (observation is null) return false;
        string? returned = scope.Acknowledgement.ReturnedId;
        if (!UserManager6Records.IsOpaqueRemoteId(observation.RemoteId) ||
            observation.ReturnedIdMatched != (returned is not null) ||
            (returned is not null && returned != observation.RemoteId))
            throw new ArgumentException("Matching UM7 observation required.", nameof(evidence));

        using var c = DatabaseStore.OpenExisting(databasePath);
        using var tx = c.BeginTransaction(deferred: false);
        if (ReadAcknowledgedScope(c, tx, scope.Intent.ReservationId) != scope)
            throw new InvalidOperationException("UM7 creation scope changed during readback.");
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("$id", scope.Intent.ReservationId);
        cmd.CommandText = "SELECT RemoteId FROM um7_disabled_observations WHERE ReservationId=$id;";
        if (cmd.ExecuteScalar() is string existing)
        {
            if (existing != observation.RemoteId) throw Conflict();
            return false;
        }
        cmd.CommandText = "INSERT INTO um7_disabled_observations(ReservationId,RemoteId) VALUES($id,$remote);";
        cmd.Parameters.AddWithValue("$remote", observation.RemoteId);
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
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT RemoteId FROM um7_disabled_observations WHERE ReservationId=$id;";
        cmd.Parameters.AddWithValue("$id", reservationId);
        var result = cmd.ExecuteScalar();
        if (result is null) return null;
        if (result is not string id || !UserManager6Records.IsOpaqueRemoteId(id))
            throw new InvalidDataException("Invalid retained UM7 observation.");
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
        const string query = """
            SELECT o.ReservationId,o.RemoteId,
                CASE WHEN a.ReservationId IS NOT NULL AND claim.State=2
                    AND (a.RemoteId IS NULL OR a.RemoteId=o.RemoteId) THEN 1 ELSE 0 END
            FROM um7_disabled_observations o
            LEFT JOIN um7_create_acknowledgements a ON a.ReservationId=o.ReservationId
            LEFT JOIN um7_create_claims claim ON claim.ReservationId=o.ReservationId
            ORDER BY o.ReservationId COLLATE BINARY;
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
            if (a.GetString(0) != b.GetString(0) || a.GetInt32(2) != 1 || b.GetInt32(2) != 1 ||
                !UserManager6Records.IsOpaqueRemoteId(a.GetString(1)) || a.GetString(1) != b.GetString(1))
                throw Conflict();
        }
    }

    // Caller holds the managed restore gate; the intent and ciphertext are
    // compared independently before this exact claim comparison.
    internal static void RequireEquivalentForRestore(string currentPath, string candidatePath)
    {
        using var current = DatabaseBackup.OpenRaw(currentPath, SqliteOpenMode.ReadOnly);
        using var candidate = DatabaseBackup.OpenRaw(candidatePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(current);
        DatabaseBackup.RequireIdentity(candidate);
        using var left = current.CreateCommand();
        using var right = candidate.CreateCommand();
        const string query = "SELECT ReservationId,State FROM um7_create_claims ORDER BY ReservationId COLLATE BINARY;";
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

    private static void ValidateId(Guid id)
    {
        if (id == Guid.Empty) throw new ArgumentException("Reservation identity required.", nameof(id));
    }

    private static InvalidOperationException Conflict() =>
        new("UM7 creation claim evidence differs; reconciliation required.");
}
