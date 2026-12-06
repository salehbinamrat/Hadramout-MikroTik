using Microsoft.Data.Sqlite;

namespace Hadramout.Infrastructure;

// Claim means a potential dispatch is consumed forever. Even a crash before
// transmission leaves a retained claim. Neither state proves a network write.
// This store does not send commands or authorize operational dispatch.
internal enum PppoeCreateDispatchState { Claimed = 1, Indeterminate = 2 }

internal sealed class PppoeCreateDispatchStore(string databasePath)
{
    internal bool TryClaim(PppoeCreateIntent expected, CancellationToken cancellationToken = default) =>
        Advance(expected, true, cancellationToken);

    internal bool MarkIndeterminate(PppoeCreateIntent expected, CancellationToken cancellationToken = default) =>
        Advance(expected, false, cancellationToken);

    private bool Advance(PppoeCreateIntent expected, bool claim, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(expected);
        cancellationToken.ThrowIfCancellationRequested();
        using var c = DatabaseStore.OpenExisting(databasePath);
        using var tx = c.BeginTransaction(deferred: false);
        var intents = PppoeCreateIntentStore.ReadValidated(c, tx);
        if (intents.SingleOrDefault(x => x.OperationId == expected.OperationId) != expected) throw Conflict();
        var states = ReadStates(c, tx, intents);
        bool exists = states.TryGetValue(expected.OperationId, out var state);
        cancellationToken.ThrowIfCancellationRequested();
        if (claim && exists) return false;
        if (!claim && !exists) throw Conflict();
        if (!claim && state == PppoeCreateDispatchState.Indeterminate) return false;

        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = claim
            ? "INSERT INTO pppoe_create_dispatch(OperationId,State) VALUES($id,1);"
            : "UPDATE pppoe_create_dispatch SET State=2 WHERE OperationId=$id AND State=1;";
        cmd.Parameters.AddWithValue("$id", expected.OperationId);
        if (cmd.ExecuteNonQuery() != 1) throw Conflict();
        cancellationToken.ThrowIfCancellationRequested();
        tx.Commit();
        // Never conceal a successful commit with a later cancellation check.
        return true;
    }

    internal PppoeCreateDispatchState? Read(Guid operationId)
    {
        if (operationId == Guid.Empty) throw new ArgumentException("Operation identity required.");
        using var c = DatabaseBackup.OpenRaw(databasePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(c);
        var states = ReadValidated(c);
        return states.TryGetValue(operationId, out var state) ? state : null;
    }

    private static Dictionary<Guid, PppoeCreateDispatchState> ReadStates(SqliteConnection c,
        SqliteTransaction tx, IReadOnlyList<PppoeCreateIntent> intents)
    {
        var ids = intents.Select(x => x.OperationId).ToHashSet();
        var result = new Dictionary<Guid, PppoeCreateDispatchState>();
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT OperationId,State,typeof(State) FROM pppoe_create_dispatch;";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            Guid id = r.GetGuid(0);
            if (r.GetString(0) != id.ToString("D").ToUpperInvariant() ||
                !ids.Contains(id) || r.GetString(2) != "integer") throw Conflict();
            long raw = r.GetInt64(1);
            if (raw is not (1 or 2) || !result.TryAdd(id, (PppoeCreateDispatchState)raw))
                throw Conflict();
        }
        return result;
    }

    private static Dictionary<Guid, PppoeCreateDispatchState> ReadValidated(SqliteConnection c)
    {
        using var tx = c.BeginTransaction(deferred: true);
        return ReadStates(c, tx, PppoeCreateIntentStore.ReadValidated(c, tx));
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
        if (left.Count != right.Count || left.Any(x => !right.TryGetValue(x.Key, out var state) || state != x.Value))
            throw Conflict();
    }

    private static InvalidOperationException Conflict() =>
        new("PPPoE create dispatch claim or retained state conflicts; explicit review required.");
}
