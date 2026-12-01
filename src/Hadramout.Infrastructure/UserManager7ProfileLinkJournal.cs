using Microsoft.Data.Sqlite;

namespace Hadramout.Infrastructure;

internal sealed record UserManager7ProfileLinkReview(UserManager7ProfileLinkScope Scope,
    UserManager7ProfileLinkPreflightEvidence Evidence);
internal enum UserManager7ProfileLinkClaimState { DispatchStarted = 2, Indeterminate = 3 }
internal sealed record UserManager7ProfileLinkClaim(string AccountRemoteId, string ProfileRemoteId,
    string GroupRemoteId, UserManager7ProfileLinkClaimState State);

internal sealed record UserManager7ProfileLinkAcknowledgement(string? ReturnedId);

internal sealed record UserManager7AcknowledgedLinkScope(UserManager7ProfileLinkScope Creation,
    UserManager7ProfileLinkClaim Claim, UserManager7ProfileLinkAcknowledgement Acknowledgement);

internal sealed record UserManager7LinkReadbackEvidence(UserManager7AcknowledgedLinkScope Scope,
    UserManager7Assignment? Observation);

internal sealed record UserManager7UncertainLinkScope(UserManager7ProfileLinkScope Creation,
    UserManager7ProfileLinkClaim Claim);

internal sealed record UserManager7UncertainLinkReview(UserManager7UncertainLinkScope Scope,
    UserManager7Assignment? Observation);

internal sealed record UserManager7StoredLinkRecovery(UserManager7ProfileLinkClaimState StateAtObservation, string RemoteId);

// A historical identity is not activation or print authorization.
internal sealed record UserManager7PositiveLinkScope(UserManager7ProfileLinkScope Creation,
    UserManager7ProfileLinkClaim Claim, string AssignmentRemoteId,
    UserManager7ProfileLinkAcknowledgement? Acknowledgement, UserManager7StoredLinkRecovery? Recovery);

internal sealed record UserManager7PositiveLinkAudit(UserManager7PositiveLinkScope Scope,
    UserManager7Assignment Observation);

// Qualification-only durable reservation. Caller must hold the managed
// generation and supply a fresh, pinned preflight. No remote command here.
internal sealed class UserManager7ProfileLinkJournal(string databasePath)
{
    internal bool TryClaimForQualification(UserManager7ProfileLinkReview review)
    {
        ArgumentNullException.ThrowIfNull(review);
        ValidateReview(review);
        var scope = review.Scope;
        var e = review.Evidence;
        Guid id = scope.Intent.ReservationId;
        using var c = DatabaseStore.OpenExisting(databasePath);
        using var tx = c.BeginTransaction(deferred: false);
        if (UserManager7CreateClaimStore.ReadProfileLinkScope(c, tx, id) != scope)
            throw new InvalidOperationException("UM7 profile link scope changed.");
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.CommandText = "SELECT 1 FROM um7_profile_link_claims WHERE ReservationId=$id;";
        if (cmd.ExecuteScalar() is not null) return false;
        cmd.CommandText = """
            INSERT INTO um7_profile_link_claims(ReservationId,AccountRemoteId,ProfileRemoteId,GroupRemoteId,State)
            VALUES($id,$account,$profile,$group,2);
            """;
        cmd.Parameters.AddWithValue("$account", scope.RemoteId);
        cmd.Parameters.AddWithValue("$profile", e.Profile!.RemoteId);
        cmd.Parameters.AddWithValue("$group", e.Group!.RemoteId);
        cmd.ExecuteNonQuery();
        tx.Commit();
        return true;
    }

    internal static void ValidateReview(UserManager7ProfileLinkReview review)
    {
        ArgumentNullException.ThrowIfNull(review);
        var scope = review.Scope;
        var e = review.Evidence;
        ValidateId(scope.Intent.ReservationId);
        UserManager6Records.ValidateKey(scope.Intent.Username, nameof(scope.Intent.Username));
        UserManager6Records.ValidateKey(scope.Intent.ProfileName, nameof(scope.Intent.ProfileName));
        UserManager6Records.ValidateKey(scope.Intent.GroupName, nameof(scope.Intent.GroupName));
        if (scope.Intent.Username.StartsWith('*') || scope.Intent.ProfileName.StartsWith('*') ||
            scope.ClaimState is not (UserManager7CreateClaimState.DispatchStarted or UserManager7CreateClaimState.Indeterminate) ||
            (!scope.FromRecovery && scope.ClaimState != UserManager7CreateClaimState.DispatchStarted) ||
            e.State != UserManager7ProfileLinkPreflightState.NoVisibleConflict ||
            e.Assignments is null || e.Assignments.Count != 0 ||
            e.Profile is null || e.Group is null ||
            e.Profile.Name != scope.Intent.ProfileName || e.Group.Name != scope.Intent.GroupName ||
            e.Profile.StartsWhenRaw != "first-auth" ||
            !UserManager6Records.IsOpaqueRemoteId(scope.RemoteId) ||
            !UserManager6Records.IsOpaqueRemoteId(e.Profile.RemoteId) ||
            !UserManager6Records.IsOpaqueRemoteId(e.Group.RemoteId))
            throw new ArgumentException("Qualified empty UM7 assignment review with explicit first-auth profile required.", nameof(review));
    }

    internal UserManager7ProfileLinkClaim? Read(Guid reservationId)
    {
        ValidateId(reservationId);
        if (!Path.IsPathFullyQualified(databasePath))
            throw new ArgumentException("Absolute database path required.", nameof(databasePath));
        using var c = DatabaseBackup.OpenRaw(databasePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(c);
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT AccountRemoteId,ProfileRemoteId,GroupRemoteId,State
            FROM um7_profile_link_claims WHERE ReservationId=$id;
            """;
        cmd.Parameters.AddWithValue("$id", reservationId);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? Parse(reader, 0) : null;
    }

    internal bool TryMarkIndeterminate(Guid reservationId)
    {
        ValidateId(reservationId);
        using var c = DatabaseStore.OpenExisting(databasePath);
        using var tx = c.BeginTransaction(deferred: false);
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE um7_profile_link_claims SET State=3 WHERE ReservationId=$id AND State=2
                AND NOT EXISTS (SELECT 1 FROM um7_profile_link_acknowledgements WHERE ReservationId=$id);
            """;
        cmd.Parameters.AddWithValue("$id", reservationId);
        bool changed = cmd.ExecuteNonQuery() == 1;
        tx.Commit();
        return changed;
    }

    // Caller supplies a receipt from the qualified exclusive session, not an
    // arbitrary success assertion. Local types alone cannot authenticate it.
    internal bool TryRecordAcknowledgement(UserManager7ProfileLinkScope scope,
        UserManager7ProfileLinkClaim claim, UserManager7ProfileLinkWireReceipt receipt)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(claim);
        ArgumentNullException.ThrowIfNull(receipt);
        Guid id = scope.Intent.ReservationId;
        ValidateId(id);
        if (claim.State != UserManager7ProfileLinkClaimState.DispatchStarted ||
            claim.AccountRemoteId != scope.RemoteId ||
            !UserManager6Records.IsOpaqueRemoteId(claim.AccountRemoteId) ||
            !UserManager6Records.IsOpaqueRemoteId(claim.ProfileRemoteId) ||
            !UserManager6Records.IsOpaqueRemoteId(claim.GroupRemoteId) ||
            receipt.Outcome != UserManager7ProfileLinkWireOutcome.Acknowledged ||
            (receipt.ReturnedId is not null && !UserManager6Records.IsOpaqueRemoteId(receipt.ReturnedId)))
            throw new ArgumentException("Matching UM7 link claim and acknowledgement required.");
        using var c = DatabaseStore.OpenExisting(databasePath);
        using var tx = c.BeginTransaction(deferred: false);
        if (UserManager7CreateClaimStore.ReadProfileLinkScope(c, tx, id) != scope)
            throw new InvalidOperationException("UM7 creation scope changed during link acknowledgement.");
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.CommandText = """
            SELECT AccountRemoteId,ProfileRemoteId,GroupRemoteId,State
            FROM um7_profile_link_claims WHERE ReservationId=$id;
            """;
        UserManager7ProfileLinkClaim? retained;
        using (var reader = cmd.ExecuteReader()) retained = reader.Read() ? Parse(reader, 0) : null;
        if (retained is null) return false;
        if (retained.AccountRemoteId != claim.AccountRemoteId ||
            retained.ProfileRemoteId != claim.ProfileRemoteId ||
            retained.GroupRemoteId != claim.GroupRemoteId) throw Conflict();
        if (retained.State != UserManager7ProfileLinkClaimState.DispatchStarted) return false;
        cmd.CommandText = "SELECT 1 FROM um7_profile_link_recovery WHERE ReservationId=$id;";
        if (cmd.ExecuteScalar() is not null) throw Conflict();
        cmd.CommandText = "SELECT RemoteId FROM um7_profile_link_acknowledgements WHERE ReservationId=$id;";
        using (var reader = cmd.ExecuteReader())
        {
            if (reader.Read())
            {
                string? existing = reader.IsDBNull(0) ? null : reader.GetString(0);
                if (existing != receipt.ReturnedId) throw Conflict();
                return false;
            }
        }
        cmd.CommandText = "INSERT INTO um7_profile_link_acknowledgements(ReservationId,RemoteId) VALUES($id,$remote);";
        cmd.Parameters.AddWithValue("$remote", (object?)receipt.ReturnedId ?? DBNull.Value);
        cmd.ExecuteNonQuery();
        tx.Commit();
        return true;
    }

    // Read all retained identities and the protocol receipt in one local snapshot.
    internal UserManager7AcknowledgedLinkScope ReadAcknowledgedLinkScope(Guid reservationId)
    {
        ValidateId(reservationId);
        if (!Path.IsPathFullyQualified(databasePath))
            throw new ArgumentException("Absolute database path required.", nameof(databasePath));
        using var c = DatabaseBackup.OpenRaw(databasePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(c);
        using var tx = c.BeginTransaction(deferred: true);
        return ReadAcknowledgedLinkScope(c, tx, reservationId);
    }

    private static UserManager7AcknowledgedLinkScope ReadAcknowledgedLinkScope(
        SqliteConnection c, SqliteTransaction tx, Guid reservationId)
    {
        var scope = UserManager7CreateClaimStore.ReadProfileLinkScope(c, tx, reservationId);
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("$id", reservationId);
        cmd.CommandText = """
            SELECT l.AccountRemoteId,l.ProfileRemoteId,l.GroupRemoteId,l.State,a.RemoteId
            FROM um7_profile_link_claims l
            JOIN um7_profile_link_acknowledgements a ON a.ReservationId=l.ReservationId
            WHERE l.ReservationId=$id;
            """;
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) throw new InvalidOperationException("Retained UM7 link acknowledgement required.");
        var claim = Parse(reader, 0);
        string? returned = reader.IsDBNull(4) ? null : reader.GetString(4);
        if (claim.State != UserManager7ProfileLinkClaimState.DispatchStarted ||
            claim.AccountRemoteId != scope.RemoteId ||
            (returned is not null && !UserManager6Records.IsOpaqueRemoteId(returned)))
            throw new InvalidDataException("Invalid retained UM7 link scope.");
        return new(scope, claim, new(returned));
    }

    // An uncertain claim has no protocol receipt. Read both in one local snapshot.
    internal UserManager7UncertainLinkScope ReadUncertainLinkScope(Guid reservationId)
    {
        ValidateId(reservationId);
        if (!Path.IsPathFullyQualified(databasePath))
            throw new ArgumentException("Absolute database path required.", nameof(databasePath));
        using var c = DatabaseBackup.OpenRaw(databasePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(c);
        using var tx = c.BeginTransaction(deferred: true);
        return ReadUncertainLinkScope(c, tx, reservationId);
    }

    private static UserManager7UncertainLinkScope ReadUncertainLinkScope(
        SqliteConnection c, SqliteTransaction tx, Guid reservationId)
    {
        var creation = UserManager7CreateClaimStore.ReadProfileLinkScope(c, tx, reservationId);
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("$id", reservationId);
        cmd.CommandText = """
            SELECT l.AccountRemoteId,l.ProfileRemoteId,l.GroupRemoteId,l.State
            FROM um7_profile_link_claims l
            WHERE l.ReservationId=$id
                AND NOT EXISTS (SELECT 1 FROM um7_profile_link_acknowledgements a WHERE a.ReservationId=l.ReservationId)
                AND NOT EXISTS (SELECT 1 FROM um7_profile_link_observations o WHERE o.ReservationId=l.ReservationId);
            """;
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) throw new InvalidOperationException("Unacknowledged UM7 profile link claim required.");
        var claim = Parse(reader, 0);
        if (claim.AccountRemoteId != creation.RemoteId)
            throw new InvalidDataException("Invalid retained UM7 uncertain link scope.");
        return new(creation, claim);
    }

    // Positive historical identity only. No receipt synthesis, promotion or retry.
    internal bool TryRecordLinkRecovery(UserManager7UncertainLinkReview review)
    {
        ArgumentNullException.ThrowIfNull(review);
        var scope = review.Scope;
        var intent = scope.Creation.Intent;
        ValidateId(intent.ReservationId);
        var row = review.Observation;
        if (row is null) return false;
        if (row.Username != intent.Username || row.ProfileName != intent.ProfileName ||
            !UserManager6Records.IsOpaqueRemoteId(row.RemoteId))
            throw new ArgumentException("Matching uncertain UM7 link observation required.", nameof(review));
        using var c = DatabaseStore.OpenExisting(databasePath);
        using var tx = c.BeginTransaction(deferred: false);
        if (ReadUncertainLinkScope(c, tx, intent.ReservationId) != scope)
            throw Conflict();
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("$id", intent.ReservationId);
        cmd.CommandText = "SELECT StateAtObservation,RemoteId FROM um7_profile_link_recovery WHERE ReservationId=$id;";
        using (var reader = cmd.ExecuteReader())
        {
            if (reader.Read())
            {
                var existing = ParseRecovery(reader, 0, (int)scope.Claim.State);
                if (existing.RemoteId != row.RemoteId) throw Conflict();
                return false;
            }
        }
        cmd.CommandText = """
            INSERT INTO um7_profile_link_recovery(ReservationId,StateAtObservation,RemoteId)
            VALUES($id,$state,$remote);
            """;
        cmd.Parameters.AddWithValue("$state", (int)scope.Claim.State);
        cmd.Parameters.AddWithValue("$remote", row.RemoteId);
        cmd.ExecuteNonQuery();
        tx.Commit();
        return true;
    }

    internal UserManager7StoredLinkRecovery? ReadLinkRecovery(Guid reservationId)
    {
        ValidateId(reservationId);
        if (!Path.IsPathFullyQualified(databasePath))
            throw new ArgumentException("Absolute database path required.", nameof(databasePath));
        using var c = DatabaseBackup.OpenRaw(databasePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(c);
        using var cmd = c.CreateCommand();
        cmd.Parameters.AddWithValue("$id", reservationId);
        cmd.CommandText = LinkRecoveryQuery + " WHERE r.ReservationId=$id;";
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;
        if (reader.GetInt32(4) != 1) throw Conflict();
        return ParseRecovery(reader, 1, reader.GetInt32(3));
    }

    private const string LinkRecoveryQuery = """
        SELECT r.ReservationId,r.StateAtObservation,r.RemoteId,l.State,
            CASE WHEN l.State IN (2,3) AND a.ReservationId IS NULL AND o.ReservationId IS NULL
                AND (r.StateAtObservation=2 OR (r.StateAtObservation=3 AND l.State=3))
                THEN 1 ELSE 0 END
        FROM um7_profile_link_recovery r
        LEFT JOIN um7_profile_link_claims l ON l.ReservationId=r.ReservationId
        LEFT JOIN um7_profile_link_acknowledgements a ON a.ReservationId=r.ReservationId
        LEFT JOIN um7_profile_link_observations o ON o.ReservationId=r.ReservationId
        """;

    private static UserManager7StoredLinkRecovery ParseRecovery(SqliteDataReader reader, int offset, int claimState)
    {
        int state = reader.GetInt32(offset);
        string remote = reader.GetString(offset+1);
        if (claimState is not (2 or 3) || state is not (2 or 3) ||
            (state == 3 && claimState != 3) || !UserManager6Records.IsOpaqueRemoteId(remote))
            throw new InvalidDataException("Invalid retained UM7 link recovery evidence.");
        return new((UserManager7ProfileLinkClaimState)state, remote);
    }

    internal static void RequireEquivalentLinkRecoveryForRestore(string currentPath, string candidatePath)
    {
        using var current = DatabaseBackup.OpenRaw(currentPath, SqliteOpenMode.ReadOnly);
        using var candidate = DatabaseBackup.OpenRaw(candidatePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(current);
        DatabaseBackup.RequireIdentity(candidate);
        using var left = current.CreateCommand();
        using var right = candidate.CreateCommand();
        left.CommandText = LinkRecoveryQuery + " ORDER BY r.ReservationId COLLATE BINARY;";
        right.CommandText = left.CommandText;
        using var a = left.ExecuteReader();
        using var b = right.ExecuteReader();
        while (true)
        {
            bool hasA = a.Read(), hasB = b.Read();
            if (hasA != hasB) throw Conflict();
            if (!hasA) return;
            if (a.GetString(0) != b.GetString(0) || a.GetInt32(4) != 1 || b.GetInt32(4) != 1 ||
                ParseRecovery(a, 1, a.GetInt32(3)) != ParseRecovery(b, 1, b.GetInt32(3)))
                throw Conflict();
        }
    }

    // Require a positive link observation, not just a dispatch claim or receipt.
    // All creation/link identities and evidence provenance share one snapshot.
    internal UserManager7PositiveLinkScope ReadPositiveLinkScope(Guid reservationId)
    {
        ValidateId(reservationId);
        if (!Path.IsPathFullyQualified(databasePath))
            throw new ArgumentException("Absolute database path required.", nameof(databasePath));
        using var c = DatabaseBackup.OpenRaw(databasePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(c);
        using var tx = c.BeginTransaction(deferred: true);
        return ReadPositiveLinkScope(c, tx, reservationId);
    }

    internal static UserManager7PositiveLinkScope ReadPositiveLinkScope(SqliteConnection c, SqliteTransaction tx, Guid reservationId)
    {
        ValidateId(reservationId);
        var creation = UserManager7CreateClaimStore.ReadProfileLinkScope(c, tx, reservationId);
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("$id", reservationId);
        cmd.CommandText = """
            SELECT l.AccountRemoteId,l.ProfileRemoteId,l.GroupRemoteId,l.State,
                a.ReservationId,a.RemoteId,o.RemoteId,r.StateAtObservation,r.RemoteId
            FROM um7_profile_link_claims l
            LEFT JOIN um7_profile_link_acknowledgements a ON a.ReservationId=l.ReservationId
            LEFT JOIN um7_profile_link_observations o ON o.ReservationId=l.ReservationId
            LEFT JOIN um7_profile_link_recovery r ON r.ReservationId=l.ReservationId
            WHERE l.ReservationId=$id;
            """;
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) throw new InvalidOperationException("Positive UM7 link evidence required.");
        var claim = Parse(reader, 0);
        if (claim.AccountRemoteId != creation.RemoteId) throw Conflict();
        bool receipt = !reader.IsDBNull(4), observed = !reader.IsDBNull(6), recovered = !reader.IsDBNull(8);
        if (receipt && observed && !recovered && reader.IsDBNull(7) &&
            claim.State == UserManager7ProfileLinkClaimState.DispatchStarted)
        {
            string? returned = reader.IsDBNull(5) ? null : reader.GetString(5);
            string id = reader.GetString(6);
            if (!UserManager6Records.IsOpaqueRemoteId(id) || (returned is not null && returned != id))
                throw Conflict();
            return new(creation, claim, id, new(returned), null);
        }
        if (!receipt && reader.IsDBNull(5) && !observed && recovered && !reader.IsDBNull(7))
        {
            var evidence = ParseRecovery(reader, 7, (int)claim.State);
            return new(creation, claim, evidence.RemoteId, null, evidence);
        }
        throw new InvalidOperationException("Unambiguous positive UM7 link evidence required.");
    }

    // Retain only historical assignment identity. Volatile state and end-time
    // are not authorization, and cannot establish present readiness.
    internal bool TryRecordLinkObservation(UserManager7LinkReadbackEvidence evidence)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        var scope = evidence.Scope;
        var intent = scope.Creation.Intent;
        ValidateId(intent.ReservationId);
        var row = evidence.Observation;
        if (row is null) return false;
        if (row.Username != intent.Username || row.ProfileName != intent.ProfileName ||
            !UserManager6Records.IsOpaqueRemoteId(row.RemoteId) ||
            (scope.Acknowledgement.ReturnedId is string returned && returned != row.RemoteId))
            throw new ArgumentException("Matching UM7 link observation required.", nameof(evidence));
        using var c = DatabaseStore.OpenExisting(databasePath);
        using var tx = c.BeginTransaction(deferred: false);
        if (ReadAcknowledgedLinkScope(c, tx, intent.ReservationId) != scope)
            throw Conflict();
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("$id", intent.ReservationId);
        cmd.CommandText = "SELECT RemoteId FROM um7_profile_link_observations WHERE ReservationId=$id;";
        if (cmd.ExecuteScalar() is string existing)
        {
            if (existing != row.RemoteId) throw Conflict();
            return false;
        }
        cmd.CommandText = "INSERT INTO um7_profile_link_observations(ReservationId,RemoteId) VALUES($id,$remote);";
        cmd.Parameters.AddWithValue("$remote", row.RemoteId);
        cmd.ExecuteNonQuery();
        tx.Commit();
        return true;
    }

    internal string? ReadLinkObservationId(Guid reservationId)
    {
        ValidateId(reservationId);
        if (!Path.IsPathFullyQualified(databasePath))
            throw new ArgumentException("Absolute database path required.", nameof(databasePath));
        using var c = DatabaseBackup.OpenRaw(databasePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(c);
        using var cmd = c.CreateCommand();
        cmd.Parameters.AddWithValue("$id", reservationId);
        cmd.CommandText = """
            SELECT o.RemoteId, CASE WHEN a.ReservationId IS NOT NULL AND l.State=2
                AND (a.RemoteId IS NULL OR a.RemoteId=o.RemoteId) THEN 1 ELSE 0 END
            FROM um7_profile_link_observations o
            LEFT JOIN um7_profile_link_acknowledgements a ON a.ReservationId=o.ReservationId
            LEFT JOIN um7_profile_link_claims l ON l.ReservationId=o.ReservationId
            WHERE o.ReservationId=$id;
            """;
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;
        string id = reader.GetString(0);
        if (reader.GetInt32(1) != 1 || !UserManager6Records.IsOpaqueRemoteId(id))
            throw new InvalidDataException("Invalid retained UM7 link observation.");
        return id;
    }

    internal static void RequireEquivalentLinkObservationsForRestore(string currentPath, string candidatePath)
    {
        using var current = DatabaseBackup.OpenRaw(currentPath, SqliteOpenMode.ReadOnly);
        using var candidate = DatabaseBackup.OpenRaw(candidatePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(current);
        DatabaseBackup.RequireIdentity(candidate);
        using var left = current.CreateCommand();
        using var right = candidate.CreateCommand();
        const string query = """
            SELECT o.ReservationId,o.RemoteId, CASE WHEN a.ReservationId IS NOT NULL AND l.State=2
                AND (a.RemoteId IS NULL OR a.RemoteId=o.RemoteId) THEN 1 ELSE 0 END
            FROM um7_profile_link_observations o
            LEFT JOIN um7_profile_link_acknowledgements a ON a.ReservationId=o.ReservationId
            LEFT JOIN um7_profile_link_claims l ON l.ReservationId=o.ReservationId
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

    // Absent row is distinct from an acknowledgement without a returned ID.
    internal UserManager7ProfileLinkAcknowledgement? ReadAcknowledgement(Guid reservationId)
    {
        ValidateId(reservationId);
        if (!Path.IsPathFullyQualified(databasePath))
            throw new ArgumentException("Absolute database path required.", nameof(databasePath));
        using var c = DatabaseBackup.OpenRaw(databasePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(c);
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT a.RemoteId,l.State FROM um7_profile_link_acknowledgements a
            LEFT JOIN um7_profile_link_claims l ON l.ReservationId=a.ReservationId
            WHERE a.ReservationId=$id;
            """;
        cmd.Parameters.AddWithValue("$id", reservationId);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;
        string? remote = reader.IsDBNull(0) ? null : reader.GetString(0);
        if (reader.IsDBNull(1) || reader.GetInt32(1) != 2 ||
            (remote is not null && !UserManager6Records.IsOpaqueRemoteId(remote)))
            throw new InvalidDataException("Invalid retained UM7 link acknowledgement.");
        return new(remote);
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
            SELECT a.ReservationId,a.RemoteId,l.State FROM um7_profile_link_acknowledgements a
            LEFT JOIN um7_profile_link_claims l ON l.ReservationId=a.ReservationId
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
                a.GetInt32(2) != 2 || b.GetInt32(2) != 2 ||
                !Equals(a.GetValue(1), b.GetValue(1)) ||
                (!a.IsDBNull(1) && !UserManager6Records.IsOpaqueRemoteId(a.GetString(1))))
                throw Conflict();
        }
    }

    // Managed restore already checks the creation intent, credentials, claims
    // and evidence. Also reject orphaned or inconsistent link identities.
    internal static void RequireEquivalentForRestore(string currentPath, string candidatePath)
    {
        using var current = DatabaseBackup.OpenRaw(currentPath, SqliteOpenMode.ReadOnly);
        using var candidate = DatabaseBackup.OpenRaw(candidatePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(current);
        DatabaseBackup.RequireIdentity(candidate);
        using var left = current.CreateCommand();
        using var right = candidate.CreateCommand();
        const string query = """
            SELECT l.ReservationId,l.AccountRemoteId,l.ProfileRemoteId,l.GroupRemoteId,l.State,
                CASE WHEN c.State=2 AND o.RemoteId=l.AccountRemoteId AND a.ReservationId IS NOT NULL
                     AND (a.RemoteId IS NULL OR a.RemoteId=o.RemoteId) AND r.ReservationId IS NULL THEN 1
                     WHEN c.State IN (2,3) AND r.RemoteId=l.AccountRemoteId AND a.ReservationId IS NULL
                     AND o.ReservationId IS NULL AND (r.StateAtObservation=2 OR (r.StateAtObservation=3 AND c.State=3))
                     THEN 1 ELSE 0 END
            FROM um7_profile_link_claims l
            LEFT JOIN um7_create_claims c ON c.ReservationId=l.ReservationId
            LEFT JOIN um7_create_acknowledgements a ON a.ReservationId=l.ReservationId
            LEFT JOIN um7_disabled_observations o ON o.ReservationId=l.ReservationId
            LEFT JOIN um7_recovery_evidence r ON r.ReservationId=l.ReservationId
            ORDER BY l.ReservationId COLLATE BINARY;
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
            if (a.GetString(0) != b.GetString(0) || a.GetInt32(5) != 1 || b.GetInt32(5) != 1 ||
                Parse(a, 1) != Parse(b, 1)) throw Conflict();
        }
    }

    private static UserManager7ProfileLinkClaim Parse(SqliteDataReader reader, int offset)
    {
        string account = reader.GetString(offset), profile = reader.GetString(offset+1), group = reader.GetString(offset+2);
        int state = reader.GetInt32(offset+3);
        if (state is not (2 or 3) || !UserManager6Records.IsOpaqueRemoteId(account) ||
            !UserManager6Records.IsOpaqueRemoteId(profile) || !UserManager6Records.IsOpaqueRemoteId(group))
            throw new InvalidDataException("Invalid retained UM7 profile link claim.");
        return new(account, profile, group, (UserManager7ProfileLinkClaimState)state);
    }

    private static void ValidateId(Guid id)
    {
        if (id == Guid.Empty) throw new ArgumentException("Reservation identity required.", nameof(id));
    }

    private static InvalidOperationException Conflict() =>
        new("UM7 profile link claim evidence differs; reconciliation required.");
}
