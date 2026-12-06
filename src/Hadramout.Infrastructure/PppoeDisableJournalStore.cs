using Microsoft.Data.Sqlite;

namespace Hadramout.Infrastructure;

// Local persistence only. No caller here can dispatch a router command.
// Use under the managed generation gate before future operational integration.
internal sealed class PppoeDisableJournalStore(string databasePath)
{
    private const string Projection = """
        SELECT OperationId,RouterId,Host,Port,Username,RemoteId,ProfileName,State
        FROM pppoe_disable_journal
        """;

    internal PppoeDisableJournalRow Prepare(PppoeDisableIntent intent)
    {
        var row = PppoeDisableJournalRow.FromIntent(intent);
        using var c = DatabaseStore.OpenExisting(databasePath);
        using var tx = c.BeginTransaction(deferred: false);
        var existing = Read(c, tx, row.OperationId);
        if (existing is not null)
        {
            if (existing != row) throw Conflict();
            return existing;
        }
        PppoeCreateIntentStore.RequireDisableCompatible(c, tx, row);
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO pppoe_disable_journal
                (OperationId,RouterId,Host,Port,Username,RemoteId,ProfileName,State)
            VALUES($id,$router,$host,$port,$name,$remote,$profile,1);
            """;
        cmd.Parameters.AddWithValue("$id", row.OperationId);
        cmd.Parameters.AddWithValue("$router", row.RouterId);
        cmd.Parameters.AddWithValue("$host", row.Host);
        cmd.Parameters.AddWithValue("$port", row.Port);
        cmd.Parameters.AddWithValue("$name", row.Username);
        cmd.Parameters.AddWithValue("$remote", row.RemoteId);
        cmd.Parameters.AddWithValue("$profile", row.ProfileName);
        try { cmd.ExecuteNonQuery(); }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
        { throw new InvalidOperationException("Conflicting PPPoE intent scope.", ex); }
        tx.Commit();
        return row;
    }

    internal PppoeDisableJournalRow? Read(Guid operationId)
    {
        if (operationId == Guid.Empty) throw new ArgumentException("Operation identity required.");
        using var c = DatabaseBackup.OpenRaw(databasePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(c);
        using var tx = c.BeginTransaction(deferred: true);
        return Read(c, tx, operationId);
    }

    internal bool TryAdvance(PppoeDisableJournalRow expected, PppoeDisableIntentState next)
    {
        var updated = PppoeDisableJournalContract.Advance(expected, next);
        using var c = DatabaseStore.OpenExisting(databasePath);
        using var tx = c.BeginTransaction(deferred: false);
        var current = Read(c, tx, expected.OperationId) ?? throw Conflict();
        if (current != expected)
        {
            if ((current with { State = expected.State }) != expected) throw Conflict();
            return false;
        }
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE pppoe_disable_journal SET State=$next WHERE OperationId=$id AND State=$previous;";
        cmd.Parameters.AddWithValue("$next", (int)updated.State);
        cmd.Parameters.AddWithValue("$id", expected.OperationId);
        cmd.Parameters.AddWithValue("$previous", (int)expected.State);
        if (cmd.ExecuteNonQuery() != 1) throw Conflict();
        tx.Commit();
        return true;
    }

    private static PppoeDisableJournalRow? Read(SqliteConnection c, SqliteTransaction tx, Guid id)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = Projection + " WHERE OperationId=$id;";
        cmd.Parameters.AddWithValue("$id", id);
        PppoeDisableJournalRow row;
        using (var r = cmd.ExecuteReader())
        {
            if (!r.Read()) return null;
            row = Parse(r);
        }
        RequireScope(c, tx, row);
        return row;
    }

    private static PppoeDisableJournalRow Parse(SqliteDataReader r)
    {
        var row = new PppoeDisableJournalRow(r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetInt32(3),
            r.GetString(4), r.GetString(5), r.GetString(6), (PppoeDisableIntentState)r.GetInt32(7));
        PppoeDisableJournalContract.RequireEquivalent([row], [row]);
        if (r.GetString(0) != row.OperationId.ToString("D").ToUpperInvariant() ||
            r.GetString(1) != row.RouterId.ToString("D").ToUpperInvariant()) throw Conflict();
        return row;
    }

    private static void RequireScope(SqliteConnection c, SqliteTransaction tx, PppoeDisableJournalRow row)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT count(*) FROM backends b JOIN routers r ON r.Id=b.RouterId
            WHERE b.RouterId=$router AND b.Kind=4;
            """;
        cmd.Parameters.AddWithValue("$router", row.RouterId);
        if ((long)cmd.ExecuteScalar()! != 1) throw Conflict();
    }

    internal static void RequireEquivalentForRestore(string currentPath, string candidatePath)
    {
        using var current = DatabaseBackup.OpenRaw(currentPath, SqliteOpenMode.ReadOnly);
        using var candidate = DatabaseBackup.OpenRaw(candidatePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(current);
        DatabaseBackup.RequireIdentity(candidate);
        PppoeDisableJournalContract.RequireEquivalent(ReadAll(current), ReadAll(candidate));
    }

    internal static void ValidateRetainedRows(SqliteConnection connection) => ReadAll(connection);

    private static List<PppoeDisableJournalRow> ReadAll(SqliteConnection c)
    {
        using var tx = c.BeginTransaction(deferred: true);
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = Projection + " ORDER BY OperationId COLLATE BINARY;";
        var rows = new List<PppoeDisableJournalRow>();
        using (var r = cmd.ExecuteReader())
            while (r.Read()) rows.Add(Parse(r));
        foreach (var row in rows) RequireScope(c, tx, row);
        PppoeDisableJournalContract.RequireEquivalent(rows, rows);
        var byRouter = new Dictionary<Guid, (string Host, int Port)>();
        var byEndpoint = new Dictionary<(string Host, int Port), Guid>();
        var names = new HashSet<(Guid RouterId, string Username)>();
        var ids = new HashSet<(Guid RouterId, string RemoteId)>();
        foreach (var row in rows)
        {
            var endpoint = (row.Host, row.Port);
            if ((byRouter.TryGetValue(row.RouterId, out var previous) && previous != endpoint) ||
                (byEndpoint.TryGetValue(endpoint, out Guid router) && router != row.RouterId) ||
                !names.Add((row.RouterId, row.Username)) ||
                !ids.Add((row.RouterId, row.RemoteId.ToUpperInvariant()))) throw Conflict();
            byRouter[row.RouterId] = endpoint;
            byEndpoint[endpoint] = row.RouterId;
        }
        return rows;
    }

    private static InvalidOperationException Conflict() =>
        new("PPPoE retained journal scope or operation state conflicts.");
}
