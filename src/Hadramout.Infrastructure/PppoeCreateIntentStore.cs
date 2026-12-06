using Microsoft.Data.Sqlite;

namespace Hadramout.Infrastructure;

// Immutable local reservation only. No network, password or dispatch state.
internal sealed class PppoeCreateIntentStore(string databasePath)
{
    private const string Projection = """
        SELECT OperationId,RouterId,Host,Port,Username,ProfileId,ProfileName,
            RateLimit,OnlyOne,SessionTimeout,IdleTimeout FROM pppoe_create_intents
        """;

    internal PppoeCreateIntent Prepare(PppoeCreateIntent intent,
        CancellationToken cancellationToken = default,
        Action<SqliteConnection, SqliteTransaction>? requireCurrentBinding = null)
    {
        ArgumentNullException.ThrowIfNull(intent);
        cancellationToken.ThrowIfCancellationRequested();
        using var c = DatabaseStore.OpenExisting(databasePath);
        using var tx = c.BeginTransaction(deferred: false);
        RequireScope(c, tx, intent);
        var rows = ReadAll(c, tx);
        var history = ReadDisableHistory(c, tx);
        bool insert = PppoeCreateIntentContract.RequiresInsert(rows, history, intent);
        requireCurrentBinding?.Invoke(c, tx);
        cancellationToken.ThrowIfCancellationRequested();
        if (!insert) return rows.Single(x => x.OperationId == intent.OperationId);
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO pppoe_create_intents(OperationId,RouterId,Host,Port,Username,ProfileId,ProfileName,
                RateLimit,OnlyOne,SessionTimeout,IdleTimeout)
            VALUES($id,$router,$host,$port,$name,$profileId,$profileName,$rate,$one,$session,$idle);
            """;
        cmd.Parameters.AddWithValue("$id", intent.OperationId);
        cmd.Parameters.AddWithValue("$router", intent.Target.RouterId);
        cmd.Parameters.AddWithValue("$host", intent.Target.Host);
        cmd.Parameters.AddWithValue("$port", intent.Target.Port);
        cmd.Parameters.AddWithValue("$name", intent.Username);
        var p = intent.ExpectedProfile;
        cmd.Parameters.AddWithValue("$profileId", p.RemoteId);
        cmd.Parameters.AddWithValue("$profileName", p.Name);
        cmd.Parameters.AddWithValue("$rate", (object?)p.RateLimitRaw ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$one", (object?)p.OnlyOneRaw ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$session", (object?)p.SessionTimeoutRaw ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$idle", (object?)p.IdleTimeoutRaw ?? DBNull.Value);
        try { cmd.ExecuteNonQuery(); }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
        { throw new InvalidOperationException("Conflicting PPPoE creation reservation.", ex); }
        cancellationToken.ThrowIfCancellationRequested();
        tx.Commit();
        return intent;
    }

    internal PppoeCreateIntent? Read(Guid operationId)
    {
        if (operationId == Guid.Empty) throw new ArgumentException("Operation identity required.");
        using var c = DatabaseBackup.OpenRaw(databasePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(c);
        return ReadValidated(c).SingleOrDefault(x => x.OperationId == operationId);
    }

    private static List<PppoeCreateIntent> ReadAll(SqliteConnection c, SqliteTransaction tx)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = Projection + " ORDER BY OperationId COLLATE BINARY;";
        var rows = new List<PppoeCreateIntent>();
        using (var r = cmd.ExecuteReader())
            while (r.Read())
            {
                Guid id = r.GetGuid(0), router = r.GetGuid(1);
                if (r.GetString(0) != id.ToString("D").ToUpperInvariant() ||
                    r.GetString(1) != router.ToString("D").ToUpperInvariant()) throw Conflict();
                var target = OrdinaryApiTargetContract.Create(router, r.GetString(2), r.GetInt32(3));
                string name = r.GetString(4);
                string? Optional(int i) => r.IsDBNull(i) ? null : r.GetString(i);
                var profile = new PppoeLocalProfile(r.GetString(5), r.GetString(6), Optional(7),
                    Optional(8), Optional(9), Optional(10));
                rows.Add(PppoeCreateIntent.Prepare(id, target, name, profile.Name,
                    new(PppoeCreatePreflightState.NoVisibleLocalConflict, profile, name, target)));
            }
        foreach (var row in rows) RequireScope(c, tx, row);
        return rows;
    }

    // SQLite NOCASE handles ASCII only. Application admission also uses the
    // conservative ordinal-ignore-case rule for Unicode identities.
    internal static void RequireDisableCompatible(SqliteConnection c, SqliteTransaction tx,
        PppoeDisableJournalRow candidate)
    {
        var rows = ReadAll(c, tx);
        if (rows.Count == 0) return;
        var history = ReadDisableHistory(c, tx);
        if (!history.Any(x => x.OperationId == candidate.OperationId))
            history.Add(candidate);
        else if (history.Single(x => x.OperationId == candidate.OperationId) != candidate)
            throw Conflict();
        if (PppoeCreateIntentContract.RequiresInsert(rows, history, rows[0]))
            throw Conflict();
    }

    private static List<PppoeDisableJournalRow> ReadDisableHistory(SqliteConnection c, SqliteTransaction tx)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT OperationId,RouterId,Host,Port,Username,RemoteId,ProfileName,State
            FROM pppoe_disable_journal;
            """;
        var result = new List<PppoeDisableJournalRow>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
            result.Add(new(r.GetGuid(0),r.GetGuid(1),r.GetString(2),r.GetInt32(3),
                r.GetString(4),r.GetString(5),r.GetString(6),(PppoeDisableIntentState)r.GetInt32(7)));
        return result;
    }

    private static void RequireScope(SqliteConnection c, SqliteTransaction tx, PppoeCreateIntent intent)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT count(*) FROM ordinary_api_targets t JOIN backends b ON b.RouterId=t.RouterId AND b.Kind=4
            WHERE t.RouterId=$router AND t.Host=$host AND t.Port=$port
                AND NOT EXISTS(SELECT 1 FROM router_targets s WHERE s.RouterId=t.RouterId
                    OR (s.Host=t.Host AND s.Port=t.Port));
            """;
        cmd.Parameters.AddWithValue("$router", intent.Target.RouterId);
        cmd.Parameters.AddWithValue("$host", intent.Target.Host);
        cmd.Parameters.AddWithValue("$port", intent.Target.Port);
        if ((long)cmd.ExecuteScalar()! != 1) throw Conflict();
    }

    private static List<PppoeCreateIntent> ReadValidated(SqliteConnection c)
    {
        using var tx = c.BeginTransaction(deferred: true);
        return ReadValidated(c, tx);
    }

    internal static List<PppoeCreateIntent> ReadValidated(SqliteConnection c, SqliteTransaction tx)
    {
        var rows = ReadAll(c, tx);
        var history = ReadDisableHistory(c, tx);
        PppoeDisableJournalContract.RequireEquivalent(history, history);
        if (rows.Count > 0 && PppoeCreateIntentContract.RequiresInsert(rows, history, rows[0]))
            throw Conflict();
        return rows;
    }

    internal static void ValidateRetainedRows(SqliteConnection c) => ReadValidated(c);

    internal static void RequireEquivalentForRestore(string currentPath, string candidatePath)
    {
        using var current = DatabaseBackup.OpenRaw(currentPath, SqliteOpenMode.ReadOnly);
        using var candidate = DatabaseBackup.OpenRaw(candidatePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(current);
        DatabaseBackup.RequireIdentity(candidate);
        var left = ReadValidated(current);
        var right = ReadValidated(candidate);
        if (!left.SequenceEqual(right)) throw Conflict();
    }

    private static InvalidOperationException Conflict() =>
        new("PPPoE retained creation scope conflicts; explicit review required.");
}
