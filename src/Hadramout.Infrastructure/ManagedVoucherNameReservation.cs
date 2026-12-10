using System.Runtime.Versioning;
using Hadramout.Core;
using Microsoft.Data.Sqlite;

namespace Hadramout.Infrastructure;

internal sealed record VoucherNameScope(Guid RouterId, Guid BackendId, BackendKind Kind,
    Guid PlanId, Guid BatchId);

internal enum VoucherNameReservationState
{
    Reserved, NameCollision, ReservationIdAlreadyUsed, ScopeMismatch
}

// Local admission only. The password paths prepare local evidence, not a dispatch.
// Never discard a generated password by using this name-only path. Never retry
// an ambiguous commit with a new reservation ID. The existing database unique
// index is the authority for exact binary local names; no remote uniqueness claim.
internal sealed class ManagedVoucherNameReservation(ManagedDatabaseSession session)
{
    internal const int MaximumNameAttempts = 4;

    internal (VoucherNameReservationState State, string? Username) GenerateAndReserve(
        Guid expectedGeneration, VoucherNameScope scope, Guid reservationId,
        VoucherGenerationOptions options, CancellationToken cancellationToken = default) =>
        GenerateAndReserve(expectedGeneration, scope, reservationId, options,
            SecureVoucherGenerator.Generate, cancellationToken);

    // The test seam owns each candidate returned by generate. Only an exact
    // persisted-name collision can start another attempt. Scope, generation and
    // reservation ID never change; exceptions propagate without a retry.
    internal (VoucherNameReservationState State, string? Username) GenerateAndReserve(
        Guid expectedGeneration, VoucherNameScope scope, Guid reservationId,
        VoucherGenerationOptions options, Func<VoucherGenerationOptions, GeneratedVoucher> generate,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(generate);
        if (options.Mode != VoucherLoginMode.UsernameOnly)
            throw new ArgumentException("Only name-only generation can use this path.", nameof(options));

        return GenerateAndAdmit(options, generate,
            candidate => TryReserve(expectedGeneration, scope, reservationId, candidate, cancellationToken),
            cancellationToken);
    }

    [SupportedOSPlatform("windows")]
    internal (VoucherNameReservationState State, string? Username) GenerateAndReserveHotspotWithPassword(
        Guid expectedGeneration, VoucherNameScope scope, Guid reservationId, string profileName,
        VoucherGenerationOptions options, CancellationToken cancellationToken = default) =>
        GenerateAndReserveHotspotWithPassword(expectedGeneration, scope, reservationId, profileName,
            options, SecureVoucherGenerator.Generate, cancellationToken);

    [SupportedOSPlatform("windows")]
    internal (VoucherNameReservationState State, string? Username) GenerateAndReserveHotspotWithPassword(
        Guid expectedGeneration, VoucherNameScope scope, Guid reservationId, string profileName,
        VoucherGenerationOptions options, Func<VoucherGenerationOptions, GeneratedVoucher> generate,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(generate);
        ArgumentNullException.ThrowIfNull(scope);
        if (scope.Kind != BackendKind.Hotspot)
            throw new ArgumentException("Only Hotspot may use this reservation path.", nameof(scope));
        if (options.Mode is not (VoucherLoginMode.Identical or VoucherLoginMode.Different))
            throw new ArgumentException("A password-bearing mode is required.", nameof(options));
        HotspotRecords.ValidateName(profileName, nameof(profileName));
        return GenerateProtectedAndAdmit(options, generate,
            candidate => TryReserveHotspotWithPassword(
                expectedGeneration, scope, reservationId, profileName, candidate, cancellationToken),
            cancellationToken);
    }

    [SupportedOSPlatform("windows")]
    internal (VoucherNameReservationState State, string? Username) GenerateAndReserveUm7WithPassword(
        Guid expectedGeneration, VoucherNameScope scope, Guid reservationId, string profileName, string groupName,
        VoucherGenerationOptions options, CancellationToken cancellationToken = default) =>
        GenerateAndReserveUm7WithPassword(expectedGeneration, scope, reservationId, profileName, groupName,
            options, SecureVoucherGenerator.Generate, cancellationToken);

    [SupportedOSPlatform("windows")]
    internal (VoucherNameReservationState State, string? Username) GenerateAndReserveUm7WithPassword(
        Guid expectedGeneration, VoucherNameScope scope, Guid reservationId, string profileName, string groupName,
        VoucherGenerationOptions options, Func<VoucherGenerationOptions, GeneratedVoucher> generate,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(generate);
        ArgumentNullException.ThrowIfNull(scope);
        if (scope.Kind != BackendKind.UserManager7)
            throw new ArgumentException("Only User Manager 7 may use this reservation path.", nameof(scope));
        if (options.Mode is not (VoucherLoginMode.Identical or VoucherLoginMode.Different))
            throw new ArgumentException("A password-bearing mode is required.", nameof(options));
        UserManager6Records.ValidateKey(profileName, nameof(profileName));
        UserManager6Records.ValidateKey(groupName, nameof(groupName));
        return GenerateProtectedAndAdmit(options, generate,
            candidate => TryReserveUm7WithPassword(
                expectedGeneration, scope, reservationId, profileName, groupName, candidate, cancellationToken),
            cancellationToken);
    }

    [SupportedOSPlatform("windows")]
    internal (VoucherNameReservationState State, string? Username) GenerateAndReserveUm6WithPassword(
        Guid expectedGeneration, VoucherNameScope scope, Guid reservationId,
        string customer, string profileOwner, string profileName, VoucherGenerationOptions options,
        CancellationToken cancellationToken = default) =>
        GenerateAndReserveUm6WithPassword(expectedGeneration, scope, reservationId,
            customer, profileOwner, profileName, options, SecureVoucherGenerator.Generate, cancellationToken);

    [SupportedOSPlatform("windows")]
    internal (VoucherNameReservationState State, string? Username) GenerateAndReserveUm6WithPassword(
        Guid expectedGeneration, VoucherNameScope scope, Guid reservationId,
        string customer, string profileOwner, string profileName, VoucherGenerationOptions options,
        Func<VoucherGenerationOptions, GeneratedVoucher> generate, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(generate);
        ArgumentNullException.ThrowIfNull(scope);
        if (scope.Kind != BackendKind.UserManager6)
            throw new ArgumentException("Only User Manager 6 may use this reservation path.", nameof(scope));
        if (options.Mode is not (VoucherLoginMode.Identical or VoucherLoginMode.Different))
            throw new ArgumentException("A password-bearing mode is required.", nameof(options));
        UserManager6Records.ValidateKey(customer, nameof(customer));
        UserManager6Records.ValidateKey(profileOwner, nameof(profileOwner));
        UserManager6Records.ValidateKey(profileName, nameof(profileName));
        return GenerateProtectedAndAdmit(options, generate,
            candidate => TryReserveUm6WithPassword(
                expectedGeneration, scope, reservationId, customer, profileOwner, profileName,
                candidate, cancellationToken), cancellationToken);
    }

    private static (VoucherNameReservationState State, string? Username) GenerateProtectedAndAdmit(
        VoucherGenerationOptions options, Func<VoucherGenerationOptions, GeneratedVoucher> generate,
        Func<GeneratedVoucher, VoucherNameReservationState> admit, CancellationToken cancellationToken) =>
        GenerateAndAdmit(options, generate, candidate =>
        {
            if (candidate.Mode != options.Mode)
                throw new ArgumentException("Generated candidate mode does not match the request.", nameof(generate));
            return admit(candidate);
        }, cancellationToken);

    private static (VoucherNameReservationState State, string? Username) GenerateAndAdmit(
        VoucherGenerationOptions options, Func<VoucherGenerationOptions, GeneratedVoucher> generate,
        Func<GeneratedVoucher, VoucherNameReservationState> admit, CancellationToken cancellationToken)
    {
        for (int attempt = 0; attempt < MaximumNameAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var candidate = generate(options);
            var state = admit(candidate);
            if (state != VoucherNameReservationState.NameCollision)
                return (state, state == VoucherNameReservationState.Reserved ? candidate.Username : null);
        }

        return (VoucherNameReservationState.NameCollision, null);
    }

    internal VoucherNameReservationState TryReserve(Guid expectedGeneration,
        VoucherNameScope scope, Guid reservationId, GeneratedVoucher candidate,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        if (candidate.Mode != VoucherLoginMode.UsernameOnly || !candidate.Password.IsEmpty)
            throw new ArgumentException("Only a name-only candidate may use this reservation path.", nameof(candidate));
        return Reserve(expectedGeneration, scope, reservationId, candidate.Username, null, cancellationToken);
    }

    [SupportedOSPlatform("windows")]
    internal VoucherNameReservationState TryReserveHotspotWithPassword(Guid expectedGeneration,
        VoucherNameScope scope, Guid reservationId, string profileName, GeneratedVoucher candidate,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(candidate);
        if (scope.Kind != BackendKind.Hotspot)
            throw new ArgumentException("Only Hotspot may use this reservation path.", nameof(scope));
        if (candidate.Mode is not (VoucherLoginMode.Identical or VoucherLoginMode.Different) ||
            candidate.Password.IsEmpty)
            throw new ArgumentException("A password-bearing candidate is required.", nameof(candidate));
        HotspotRecords.ValidateName(profileName, nameof(profileName));
        return Reserve(expectedGeneration, scope, reservationId, candidate.Username,
            (c, tx) => HotspotCreateIntentStore.PrepareWithPassword(
                c, tx, reservationId, profileName, candidate.Password.Span),
            cancellationToken);
    }

    [SupportedOSPlatform("windows")]
    internal VoucherNameReservationState TryReserveUm7WithPassword(Guid expectedGeneration,
        VoucherNameScope scope, Guid reservationId, string profileName, string groupName,
        GeneratedVoucher candidate, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(candidate);
        if (scope.Kind != BackendKind.UserManager7)
            throw new ArgumentException("Only User Manager 7 may use this reservation path.", nameof(scope));
        if (candidate.Mode is not (VoucherLoginMode.Identical or VoucherLoginMode.Different) ||
            candidate.Password.IsEmpty)
            throw new ArgumentException("A password-bearing candidate is required.", nameof(candidate));
        UserManager6Records.ValidateKey(profileName, nameof(profileName));
        UserManager6Records.ValidateKey(groupName, nameof(groupName));
        return Reserve(expectedGeneration, scope, reservationId, candidate.Username,
            (c, tx) => UserManager7CreateIntentStore.PrepareWithPassword(
                c, tx, reservationId, profileName, groupName, candidate.Password.Span),
            cancellationToken);
    }

    [SupportedOSPlatform("windows")]
    internal VoucherNameReservationState TryReserveUm6WithPassword(Guid expectedGeneration,
        VoucherNameScope scope, Guid reservationId, string customer, string profileOwner, string profileName,
        GeneratedVoucher candidate, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(candidate);
        if (scope.Kind != BackendKind.UserManager6)
            throw new ArgumentException("Only User Manager 6 may use this reservation path.", nameof(scope));
        if (candidate.Mode is not (VoucherLoginMode.Identical or VoucherLoginMode.Different) ||
            candidate.Password.IsEmpty)
            throw new ArgumentException("A password-bearing candidate is required.", nameof(candidate));
        UserManager6Records.ValidateKey(customer, nameof(customer));
        UserManager6Records.ValidateKey(profileOwner, nameof(profileOwner));
        UserManager6Records.ValidateKey(profileName, nameof(profileName));
        return Reserve(expectedGeneration, scope, reservationId, candidate.Username,
            (c, tx) => UserManager6CreateJournal.PrepareWithPassword(
                c, tx, reservationId, customer, profileOwner, profileName, candidate.Password.Span),
            cancellationToken);
    }

    private VoucherNameReservationState Reserve(Guid expectedGeneration, VoucherNameScope scope,
        Guid reservationId, string username, Action<SqliteConnection, SqliteTransaction>? prepare,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(scope);
        if (scope.RouterId == Guid.Empty || scope.BackendId == Guid.Empty ||
            scope.PlanId == Guid.Empty || scope.BatchId == Guid.Empty ||
            reservationId == Guid.Empty || !Enum.IsDefined(scope.Kind))
            throw new ArgumentException("Complete local reservation identity required.", nameof(scope));

        cancellationToken.ThrowIfCancellationRequested();
        using var lease = session.AcquireQualificationOperation(expectedGeneration);
        cancellationToken.ThrowIfCancellationRequested();
        using var c = DatabaseStore.OpenExisting(session.DatabasePath);
        using var tx = c.BeginTransaction(deferred: false);
        var state = ReserveWithinTransaction(c, tx, scope, reservationId, username, prepare, cancellationToken);
        if (state == VoucherNameReservationState.Reserved) tx.Commit();
        // Do not cancel or regenerate after a successful commit.
        return state;
    }

    // One bounded, atomic local batch. Reuse the exact same name collision and
    // scope checks as the single-reservation path; a failure rolls back every
    // reservation in this invocation. No remote operations or password mode.
    internal int PrepareNameOnlyBatch(Guid expectedGeneration, VoucherNameScope scope,
        int count, VoucherGenerationOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(options);
        if (scope.RouterId == Guid.Empty || scope.BackendId == Guid.Empty ||
            scope.PlanId == Guid.Empty || scope.BatchId == Guid.Empty ||
            scope.Kind is not (BackendKind.Hotspot or BackendKind.UserManager6 or BackendKind.UserManager7))
            throw new ArgumentException("An exact local voucher batch scope is required.", nameof(scope));
        if (count is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(count));
        if (options.Mode != VoucherLoginMode.UsernameOnly)
            throw new ArgumentException("Only name-only preparation is enabled.", nameof(options));
        return PrepareBatch(expectedGeneration, scope, count, options, null, cancellationToken);
    }

    [SupportedOSPlatform("windows")]
    internal int PrepareProtectedBatch(Guid expectedGeneration, VoucherNameScope scope, int count,
        VoucherGenerationOptions options, string profile, string? group, string? customer,
        string? owner, CancellationToken cancellationToken, Action<int>? afterPreparedRow = null)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(options);
        if (options.Mode is not (VoucherLoginMode.Identical or VoucherLoginMode.Different))
            throw new ArgumentException("Password-bearing mode required.", nameof(options));
        Action<SqliteConnection, SqliteTransaction, Guid, GeneratedVoucher> prepare;
        switch (scope.Kind)
        {
            case BackendKind.Hotspot:
                if (group is not null || customer is not null || owner is not null)
                    throw new ArgumentException("Unexpected Hotspot fields.");
                HotspotRecords.ValidateName(profile, nameof(profile));
                prepare = (c, tx, id, candidate) => HotspotCreateIntentStore.PrepareWithPassword(c, tx, id, profile, candidate.Password.Span);
                break;
            case BackendKind.UserManager6:
                if (group is not null || customer is null || owner is null)
                    throw new ArgumentException("UM6 customer and profile owner required.");
                UserManager6Records.ValidateKey(profile, nameof(profile));
                UserManager6Records.ValidateKey(customer, nameof(customer));
                UserManager6Records.ValidateKey(owner, nameof(owner));
                prepare = (c, tx, id, candidate) => UserManager6CreateJournal.PrepareWithPassword(c, tx, id, customer, owner, profile, candidate.Password.Span);
                break;
            case BackendKind.UserManager7:
                if (group is null || customer is not null || owner is not null)
                    throw new ArgumentException("UM7 group required.");
                UserManager6Records.ValidateKey(profile, nameof(profile));
                UserManager6Records.ValidateKey(group, nameof(group));
                prepare = (c, tx, id, candidate) => UserManager7CreateIntentStore.PrepareWithPassword(c, tx, id, profile, group, candidate.Password.Span);
                break;
            default: throw new ArgumentException("Unsupported voucher service.");
        }
        return PrepareBatch(expectedGeneration, scope, count, options, prepare, cancellationToken, afterPreparedRow);
    }

    private int PrepareBatch(Guid expectedGeneration, VoucherNameScope scope, int count,
        VoucherGenerationOptions options,
        Action<SqliteConnection, SqliteTransaction, Guid, GeneratedVoucher>? prepare,
        CancellationToken cancellationToken, Action<int>? afterPreparedRow = null)
    {
        if (scope.RouterId == Guid.Empty || scope.BackendId == Guid.Empty ||
            scope.PlanId == Guid.Empty || scope.BatchId == Guid.Empty ||
            scope.Kind is not (BackendKind.Hotspot or BackendKind.UserManager6 or BackendKind.UserManager7))
            throw new ArgumentException("Exact batch scope required.", nameof(scope));
        if (count is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(count));
        cancellationToken.ThrowIfCancellationRequested();
        using var lease = session.AcquireQualificationOperation(expectedGeneration);
        using var c = DatabaseStore.OpenExisting(session.DatabasePath);
        using var tx = c.BeginTransaction(deferred: false);
        for (int i = 0; i < count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Guid id = Guid.NewGuid();
            var result = GenerateAndAdmit(options, SecureVoucherGenerator.Generate,
                candidate => ReserveWithinTransaction(c, tx, scope, id, candidate.Username,
                    prepare is null ? null : (connection, transaction) => prepare(connection, transaction, id, candidate),
                    cancellationToken),
                cancellationToken);
            if (result.State != VoucherNameReservationState.Reserved)
                throw new InvalidOperationException("Local batch preparation could not reserve every name.");
            // Internal test seam: observes a completed row inside the uncommitted transaction.
            // Public local preparation never supplies this callback.
            afterPreparedRow?.Invoke(i + 1);
        }
        cancellationToken.ThrowIfCancellationRequested();
        tx.Commit();
        return count;
    }

    private static VoucherNameReservationState ReserveWithinTransaction(SqliteConnection c, SqliteTransaction tx,
        VoucherNameScope scope, Guid reservationId, string username,
        Action<SqliteConnection, SqliteTransaction>? prepare, CancellationToken cancellationToken)
    {
        using (var check = c.CreateCommand())
        {
            check.Transaction = tx;
            check.CommandText = """
                SELECT 1 FROM voucher_batches batch
                JOIN plans p ON p.Id=batch.PlanId AND p.BackendId=batch.BackendId
                JOIN backends b ON b.Id=batch.BackendId
                WHERE batch.Id=$batch AND b.Id=$backend AND b.RouterId=$router
                  AND b.Kind=$kind AND p.Id=$plan;
                """;
            check.Parameters.AddWithValue("$batch", scope.BatchId);
            check.Parameters.AddWithValue("$backend", scope.BackendId);
            check.Parameters.AddWithValue("$router", scope.RouterId);
            check.Parameters.AddWithValue("$kind", (int)scope.Kind);
            check.Parameters.AddWithValue("$plan", scope.PlanId);
            if (check.ExecuteScalar() is null)
                return VoucherNameReservationState.ScopeMismatch;
        }
        using (var check = c.CreateCommand())
        {
            check.Transaction = tx;
            check.CommandText = "SELECT 1 FROM voucher_reservations WHERE Id=$id;";
            check.Parameters.AddWithValue("$id", reservationId);
            if (check.ExecuteScalar() is not null)
                return VoucherNameReservationState.ReservationIdAlreadyUsed;
        }

        cancellationToken.ThrowIfCancellationRequested();
        using var insert = c.CreateCommand();
        insert.Transaction = tx;
        insert.CommandText = """
            INSERT INTO voucher_reservations(Id,BackendId,BatchId,Username)
            VALUES($id,$backend,$batch,$name)
            ON CONFLICT(BackendId,Username) DO NOTHING;
            """;
        insert.Parameters.AddWithValue("$id", reservationId);
        insert.Parameters.AddWithValue("$backend", scope.BackendId);
        insert.Parameters.AddWithValue("$batch", scope.BatchId);
        insert.Parameters.AddWithValue("$name", username);
        int changed = insert.ExecuteNonQuery();
        if (changed == 0)
        {
            // A suppressed insert must not be treated as a retryable collision
            // unless the exact competing name really exists in this transaction.
            using var collision = c.CreateCommand();
            collision.Transaction = tx;
            collision.CommandText = "SELECT 1 FROM voucher_reservations WHERE BackendId=$backend AND Username=$name;";
            collision.Parameters.AddWithValue("$backend", scope.BackendId);
            collision.Parameters.AddWithValue("$name", username);
            if (collision.ExecuteScalar() is null)
                throw new InvalidOperationException("Local reservation insert was suppressed without a name collision.");
            return VoucherNameReservationState.NameCollision;
        }
        if (changed != 1)
            throw new InvalidOperationException("Unexpected local reservation result.");
        cancellationToken.ThrowIfCancellationRequested();
        prepare?.Invoke(c, tx);
        if (prepare is not null)
            cancellationToken.ThrowIfCancellationRequested();
        return VoucherNameReservationState.Reserved;
    }
}
