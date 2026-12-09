using System.Runtime.Versioning;
using Hadramout.Core;
using Microsoft.Data.Sqlite;

namespace Hadramout.Infrastructure;

// Only local records; no router authentication, remote provisioning or pricing.
[SupportedOSPlatform("windows")]
public static class LocalWorkspaceAdministration
{
    public static Guid CreatePlan(ManagedDatabaseSession session, Guid expectedGeneration,
        Guid routerId, BackendKind kind, string name)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(name);
        if (routerId == Guid.Empty || !Enum.IsDefined(kind))
            throw new ArgumentException("Select an existing router and service.");
        if (name.Length is < 1 or > 128 || string.IsNullOrWhiteSpace(name) ||
            name != name.Trim() || name.Any(char.IsControl))
            throw new ArgumentException("A canonical local plan name is required.", nameof(name));

        using var gate = session.AcquireQualificationOperation(expectedGeneration);
        using var connection = DatabaseStore.OpenExisting(session.DatabasePath);
        using var tx = connection.BeginTransaction(deferred: false);
        using var findRouter = Command(connection, tx, "SELECT 1 FROM routers WHERE Id=$router;", ("$router", routerId));
        if (findRouter.ExecuteScalar() is null)
            throw new InvalidOperationException("Local router is missing.");
        using var findBackend = Command(connection, tx,
            "SELECT Id FROM backends WHERE RouterId=$router AND Kind=$kind;",
            ("$router", routerId), ("$kind", (int)kind));
        object? existing = findBackend.ExecuteScalar();
        Guid backendId;
        if (existing is null)
        {
            backendId = Guid.NewGuid();
            using var insertBackend = Command(connection, tx,
                "INSERT INTO backends(Id,RouterId,Kind) VALUES($id,$router,$kind);",
                ("$id", backendId), ("$router", routerId), ("$kind", (int)kind));
            RequireInserted(insertBackend);
        }
        else if (existing is string id) backendId = Guid.Parse(id);
        else throw new InvalidDataException("Invalid stored backend ID.");

        Guid planId = Guid.NewGuid();
        using var insertPlan = Command(connection, tx,
            "INSERT INTO plans(Id,BackendId,Name) VALUES($id,$backend,$name);",
            ("$id", planId), ("$backend", backendId), ("$name", name));
        RequireInserted(insertPlan);
        tx.Commit();
        return planId;
    }

    public static Guid CreateEmptyBatch(ManagedDatabaseSession session, Guid expectedGeneration,
        Guid routerId, Guid backendId, Guid planId)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (routerId == Guid.Empty || backendId == Guid.Empty || planId == Guid.Empty)
            throw new ArgumentException("An exact local plan scope is required.");
        using var gate = session.AcquireQualificationOperation(expectedGeneration);
        using var connection = DatabaseStore.OpenExisting(session.DatabasePath);
        using var tx = connection.BeginTransaction(deferred: false);
        using var verify = Command(connection, tx, """
            SELECT b.Kind FROM plans p JOIN backends b ON b.Id=p.BackendId
            WHERE p.Id=$plan AND p.BackendId=$backend AND b.RouterId=$router;
            """, ("$plan", planId), ("$backend", backendId), ("$router", routerId));
        object? kind = verify.ExecuteScalar();
        if (kind is not long stored || (BackendKind)stored is not
            (BackendKind.Hotspot or BackendKind.UserManager6 or BackendKind.UserManager7))
            throw new InvalidOperationException("An exact local voucher service plan is required.");
        Guid batchId = Guid.NewGuid();
        using var insert = Command(connection, tx,
            "INSERT INTO voucher_batches(Id,BackendId,PlanId) VALUES($id,$backend,$plan);",
            ("$id", batchId), ("$backend", backendId), ("$plan", planId));
        RequireInserted(insert);
        tx.Commit();
        return batchId;
    }

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction tx,
        string sql, params (string Name, object Value)[] parameters)
    {
        var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        return cmd;
    }

    private static void RequireInserted(SqliteCommand cmd)
    {
        if (cmd.ExecuteNonQuery() != 1)
            throw new InvalidOperationException("Local insert was not completed.");
    }
}
