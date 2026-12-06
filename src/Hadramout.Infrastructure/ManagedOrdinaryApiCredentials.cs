using System.Runtime.Versioning;
using Microsoft.Data.Sqlite;

namespace Hadramout.Infrastructure;

// Explicit local opt-in only. No automatic saving on connection, no returned
// plaintext, no automatic credential replacement, no transport or dispatch.
// A locally decryptable credential does not establish router authentication.
[SupportedOSPlatform("windows")]
internal sealed class ManagedOrdinaryApiCredentials(ManagedDatabaseSession session)
{
    internal void SaveInitial(Guid expectedGeneration, Guid routerId,
        ReadOnlySpan<byte> username, ReadOnlySpan<byte> password,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        cancellationToken.ThrowIfCancellationRequested();
        RouterCredentialStore.ValidateInput(routerId, username, password);
        using var lease = session.AcquireQualificationOperation(expectedGeneration);
        var target = RequireTarget(routerId);
        using var connection = DatabaseStore.OpenExisting(session.DatabasePath);
        using var tx = connection.BeginTransaction(deferred: false);
        RequireExactTarget(connection, tx, target);
        if (RestoreCredentialInspector.ReadStatus(connection, tx, routerId) != RestoreCredentialState.Missing)
            throw new InvalidOperationException("Existing credentials require explicit review; no replacement performed.");
        cancellationToken.ThrowIfCancellationRequested();
        RouterCredentialStore.WriteCredentials(connection, tx, routerId, username, password);
        OrdinaryApiCredentialBinding.Record(connection, tx, target);
        tx.Commit();
        // Never report cancellation after a potentially committed write.
    }

    // Recovery requires an explicit caller-selected target. It cannot rotate a
    // locally available credential or create an initial credential.
    internal void ReenterUnavailable(Guid expectedGeneration, OrdinaryApiTarget expectedTarget,
        ReadOnlySpan<byte> username, ReadOnlySpan<byte> password,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(expectedTarget);
        cancellationToken.ThrowIfCancellationRequested();
        Guid routerId = expectedTarget.RouterId;
        RouterCredentialStore.ValidateInput(routerId, username, password);
        using var lease = session.AcquireQualificationOperation(expectedGeneration);
        using var connection = DatabaseStore.OpenExisting(session.DatabasePath);
        using var tx = connection.BeginTransaction(deferred: false);
        RequireExactTarget(connection, tx, expectedTarget);
        if (RestoreCredentialInspector.ReadStatus(connection, tx, routerId) != RestoreCredentialState.Unavailable)
            throw new InvalidOperationException("Only unavailable ordinary API credentials may be re-entered.");
        cancellationToken.ThrowIfCancellationRequested();
        RouterCredentialStore.WriteCredentials(connection, tx, routerId, username, password);
        OrdinaryApiCredentialBinding.Record(connection, tx, expectedTarget);
        tx.Commit();
    }

    internal RestoreCredentialState ReadStatus(Guid expectedGeneration, Guid routerId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        cancellationToken.ThrowIfCancellationRequested();
        using var lease = session.AcquireQualificationOperation(expectedGeneration);
        var target = RequireTarget(routerId);
        using var connection = DatabaseBackup.OpenRaw(session.DatabasePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(connection);
        using var tx = connection.BeginTransaction(deferred: true);
        RequireExactTarget(connection, tx, target);
        var status = RestoreCredentialInspector.ReadStatus(connection, tx, routerId);
        cancellationToken.ThrowIfCancellationRequested();
        return status;
    }

    internal bool HasBinding(Guid expectedGeneration, OrdinaryApiTarget expectedTarget,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expectedTarget);
        cancellationToken.ThrowIfCancellationRequested();
        using var lease = session.AcquireQualificationOperation(expectedGeneration);
        using var connection = DatabaseBackup.OpenRaw(session.DatabasePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(connection);
        using var tx = connection.BeginTransaction(deferred: true);
        RequireExactTarget(connection, tx, expectedTarget);
        bool result = OrdinaryApiCredentialBinding.HasBinding(connection, tx, expectedTarget);
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    internal void ConfirmExisting(Guid expectedGeneration, OrdinaryApiTarget expectedTarget,
        ReadOnlySpan<byte> username, ReadOnlySpan<byte> password,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expectedTarget);
        cancellationToken.ThrowIfCancellationRequested();
        RouterCredentialStore.ValidateInput(expectedTarget.RouterId, username, password);
        using var lease = session.AcquireQualificationOperation(expectedGeneration);
        using var connection = DatabaseStore.OpenExisting(session.DatabasePath);
        using var tx = connection.BeginTransaction(deferred: false);
        RequireExactTarget(connection, tx, expectedTarget);
        cancellationToken.ThrowIfCancellationRequested();
        OrdinaryApiCredentialBinding.Confirm(connection, tx, expectedTarget, username, password);
        tx.Commit();
    }

    private OrdinaryApiTarget RequireTarget(Guid routerId) =>
        new OrdinaryApiTargetStore(session.DatabasePath).Read(routerId)
            ?? throw new InvalidOperationException("Explicit ordinary API enrollment required.");

    internal static void RequireExactTarget(SqliteConnection connection, SqliteTransaction tx,
        OrdinaryApiTarget target)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT count(*) FROM ordinary_api_targets t
            WHERE t.RouterId=$id AND t.Host=$host AND t.Port=$port
            AND NOT EXISTS(SELECT 1 FROM router_targets s WHERE s.RouterId=t.RouterId
                OR (s.Host=t.Host AND s.Port=t.Port));
            """;
        cmd.Parameters.AddWithValue("$id", target.RouterId);
        cmd.Parameters.AddWithValue("$host", target.Host);
        cmd.Parameters.AddWithValue("$port", target.Port);
        if ((long)cmd.ExecuteScalar()! != 1)
            throw new InvalidOperationException("Ordinary API target changed; explicit review required.");
    }
}
