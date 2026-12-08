using Hadramout.Core;
using Microsoft.Data.Sqlite;

namespace Hadramout.Infrastructure;

internal sealed record VoucherNameScope(Guid RouterId, Guid BackendId, BackendKind Kind,
    Guid PlanId, Guid BatchId);

internal enum VoucherNameReservationState
{
    Reserved, NameCollision, ReservationIdAlreadyUsed, ScopeMismatch
}

// Local name admission only. No credential mode is stored or qualified here.
// Never discard a generated password by using this name-only path. Never retry
// an ambiguous commit with a new reservation ID. The existing database unique
// index is the authority for exact binary local names; no remote uniqueness claim.
internal sealed class ManagedVoucherNameReservation(ManagedDatabaseSession session)
{
    internal VoucherNameReservationState TryReserve(Guid expectedGeneration,
        VoucherNameScope scope, Guid reservationId, GeneratedVoucher candidate,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(candidate);
        if (scope.RouterId == Guid.Empty || scope.BackendId == Guid.Empty ||
            scope.PlanId == Guid.Empty || scope.BatchId == Guid.Empty ||
            reservationId == Guid.Empty || !Enum.IsDefined(scope.Kind))
            throw new ArgumentException("Complete local reservation identity required.", nameof(scope));
        if (candidate.Mode != VoucherLoginMode.UsernameOnly || !candidate.Password.IsEmpty)
            throw new ArgumentException("Only a name-only candidate may use this reservation path.", nameof(candidate));

        cancellationToken.ThrowIfCancellationRequested();
        using var lease = session.AcquireQualificationOperation(expectedGeneration);
        cancellationToken.ThrowIfCancellationRequested();
        using var c = DatabaseStore.OpenExisting(session.DatabasePath);
        using var tx = c.BeginTransaction(deferred: false);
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
        insert.Parameters.AddWithValue("$name", candidate.Username);
        int changed = insert.ExecuteNonQuery();
        if (changed == 0)
        {
            // A suppressed insert must not be treated as a retryable collision
            // unless the exact competing name really exists in this transaction.
            using var collision = c.CreateCommand();
            collision.Transaction = tx;
            collision.CommandText = "SELECT 1 FROM voucher_reservations WHERE BackendId=$backend AND Username=$name;";
            collision.Parameters.AddWithValue("$backend", scope.BackendId);
            collision.Parameters.AddWithValue("$name", candidate.Username);
            if (collision.ExecuteScalar() is null)
                throw new InvalidOperationException("Local reservation insert was suppressed without a name collision.");
            return VoucherNameReservationState.NameCollision;
        }
        if (changed != 1)
            throw new InvalidOperationException("Unexpected local reservation result.");
        cancellationToken.ThrowIfCancellationRequested();
        tx.Commit();
        // Do not cancel or regenerate after a successful commit.
        return VoucherNameReservationState.Reserved;
    }
}
