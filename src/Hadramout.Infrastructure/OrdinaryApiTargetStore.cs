using Microsoft.Data.Sqlite;

namespace Hadramout.Infrastructure;

// Local configuration storage only. No transport or credential acquisition.
// Use inside an owned managed generation before application integration.
internal sealed class OrdinaryApiTargetStore(string databasePath)
{
    internal bool Enroll(OrdinaryApiTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        using var c = DatabaseStore.OpenExisting(databasePath);
        using var tx = c.BeginTransaction(deferred: false);
        if (!Enroll(c, tx, target))
            return false;
        tx.Commit();
        return true;
    }

    internal static bool Enroll(SqliteConnection c, SqliteTransaction tx, OrdinaryApiTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        var retained = ReadAll(c, tx);
        using var tls = c.CreateCommand();
        tls.Transaction = tx;
        tls.CommandText = "SELECT RouterId FROM router_targets;";
        var tlsIds = new List<Guid>();
        using (var reader = tls.ExecuteReader())
            while (reader.Read()) tlsIds.Add(reader.GetGuid(0));
        if (!OrdinaryApiTargetContract.RequiresInsert(retained, tlsIds, target))
            return false;

        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO ordinary_api_targets(RouterId,Host,Port) VALUES($router,$host,$port);";
        cmd.Parameters.AddWithValue("$router", target.RouterId);
        cmd.Parameters.AddWithValue("$host", target.Host);
        cmd.Parameters.AddWithValue("$port", target.Port);
        try
        {
            if (cmd.ExecuteNonQuery() != 1)
                throw new InvalidOperationException("Ordinary API target was not saved.");
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
        { throw new InvalidOperationException("Conflicting local ordinary API enrollment.", ex); }
        return true;
    }

    internal OrdinaryApiTarget? Read(Guid routerId)
    {
        if (routerId == Guid.Empty) throw new ArgumentException("Router identity required.", nameof(routerId));
        using var c = DatabaseBackup.OpenRaw(databasePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(c);
        using var tx = c.BeginTransaction(deferred: true);
        return ReadAll(c, tx).SingleOrDefault(t => t.RouterId == routerId);
    }

    internal static void ValidateRetainedTargets(SqliteConnection connection)
    {
        using var tx = connection.BeginTransaction(deferred: true);
        ReadAll(connection, tx);
    }

    internal static void RequireEquivalentForRestore(string currentPath, string candidatePath)
    {
        using var current = DatabaseBackup.OpenRaw(currentPath, SqliteOpenMode.ReadOnly);
        using var candidate = DatabaseBackup.OpenRaw(candidatePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(current);
        DatabaseBackup.RequireIdentity(candidate);
        using var a = current.BeginTransaction(deferred: true);
        using var b = candidate.BeginTransaction(deferred: true);
        OrdinaryApiTargetContract.RequireEquivalent(ReadAll(current, a), ReadAll(candidate, b));
    }

    private static List<OrdinaryApiTarget> ReadAll(SqliteConnection c, SqliteTransaction tx)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT RouterId,Host,Port FROM ordinary_api_targets ORDER BY RouterId COLLATE BINARY;
            """;
        var targets = new List<OrdinaryApiTarget>();
        using (var reader = cmd.ExecuteReader())
            while (reader.Read())
            {
                Guid id = reader.GetGuid(0);
                if (reader.GetString(0) != id.ToString("D").ToUpperInvariant())
                    throw Conflict();
                targets.Add(OrdinaryApiTargetContract.Create(id, reader.GetString(1), reader.GetInt32(2)));
            }
        OrdinaryApiTargetContract.RequireEquivalent(targets, targets);
        cmd.CommandText = """
            SELECT count(*) FROM ordinary_api_targets t
            WHERE NOT EXISTS(SELECT 1 FROM routers r WHERE r.Id=t.RouterId)
            OR EXISTS(SELECT 1 FROM router_targets s WHERE s.RouterId=t.RouterId OR (s.Host=t.Host AND s.Port=t.Port))
            OR EXISTS(SELECT 1 FROM pppoe_disable_journal j WHERE
                (j.RouterId=t.RouterId AND (j.Host<>t.Host OR j.Port<>t.Port))
                OR (j.Host=t.Host AND j.Port=t.Port AND j.RouterId<>t.RouterId));
            """;
        if ((long)cmd.ExecuteScalar()! != 0) throw Conflict();
        return targets;
    }

    private static InvalidOperationException Conflict() =>
        new("Retained ordinary API enrollment conflicts; explicit review required.");
}
