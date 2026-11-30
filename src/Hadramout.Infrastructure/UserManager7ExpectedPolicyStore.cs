using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Hadramout.Infrastructure;

// Registration requires an independently reviewed baseline supplied by the
// qualification caller. Never populate this store from a live audit result.
internal sealed class UserManager7ExpectedPolicyStore(string databasePath)
{
    private const int MaxPayload = 65536;
    private const string Query = """
        SELECT e.PlanId,e.BackendId,e.RouterId,e.PlanName,e.LeafSha256,e.PolicyJson,
            CASE WHEN p.Id IS NOT NULL AND p.Name=e.PlanName AND b.Kind=3
                AND b.RouterId=e.RouterId AND t.LeafSha256=e.LeafSha256 THEN 1 ELSE 0 END
        FROM um7_expected_policies e
        LEFT JOIN plans p ON p.Id=e.PlanId AND p.BackendId=e.BackendId
        LEFT JOIN backends b ON b.Id=e.BackendId
        LEFT JOIN router_targets t ON t.RouterId=e.RouterId
        """;

    internal bool Register(UserManager7ExpectedPolicy expected)
    {
        var snapshot = UserManager7PolicyComparison.Snapshot(expected);
        string json = Encode(snapshot);
        using var c = DatabaseStore.OpenExisting(databasePath);
        using var tx = c.BeginTransaction(deferred: false);
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("$id", snapshot.PlanId);
        cmd.CommandText = Query + " WHERE e.PlanId=$id;";
        using (var reader = cmd.ExecuteReader())
        {
            if (reader.Read())
            {
                _ = Parse(reader);
                if (reader.GetString(5) != json) throw Conflict();
                return false;
            }
        }
        cmd.CommandText = """
            INSERT INTO um7_expected_policies(PlanId,BackendId,RouterId,PlanName,LeafSha256,PolicyJson)
            VALUES($id,$backend,$router,$name,$pin,$json);
            """;
        cmd.Parameters.AddWithValue("$backend", snapshot.BackendId);
        cmd.Parameters.AddWithValue("$router", snapshot.RouterId);
        cmd.Parameters.AddWithValue("$name", snapshot.PlanName);
        cmd.Parameters.AddWithValue("$pin", snapshot.LeafSha256);
        cmd.Parameters.AddWithValue("$json", json);
        cmd.ExecuteNonQuery();
        tx.Commit();
        return true;
    }

    internal UserManager7ExpectedPolicy? Read(Guid planId)
    {
        if (planId == Guid.Empty) throw new ArgumentException("Plan identity required.", nameof(planId));
        if (!Path.IsPathFullyQualified(databasePath))
            throw new ArgumentException("Absolute database path required.", nameof(databasePath));
        using var c = DatabaseBackup.OpenRaw(databasePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(c);
        return Read(c, null, planId);
    }

    internal static UserManager7ExpectedPolicy? Read(SqliteConnection c, SqliteTransaction? tx, Guid planId)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("$id", planId);
        cmd.CommandText = Query + " WHERE e.PlanId=$id;";
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? Parse(reader) : null;
    }

    private static string Encode(UserManager7ExpectedPolicy policy)
    {
        string json = JsonSerializer.Serialize(policy);
        if (json.Length > MaxPayload)
            throw new InvalidDataException("UM7 expected policy exceeds the retained payload limit.");
        return json;
    }

    private static UserManager7ExpectedPolicy Parse(SqliteDataReader reader)
    {
        if (reader.GetInt32(6) != 1) throw Conflict();
        string json = reader.GetString(5);
        if (json.Length is < 2 or > MaxPayload) throw Conflict();
        UserManager7ExpectedPolicy snapshot;
        try
        {
            var parsed = JsonSerializer.Deserialize<UserManager7ExpectedPolicy>(json)
                ?? throw Conflict();
            snapshot = UserManager7PolicyComparison.Snapshot(parsed);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Malformed retained UM7 expected policy.", ex);
        }
        if (snapshot.PlanId != reader.GetGuid(0) || snapshot.BackendId != reader.GetGuid(1) ||
            snapshot.RouterId != reader.GetGuid(2) || snapshot.PlanName != reader.GetString(3) ||
            snapshot.LeafSha256 != reader.GetString(4) || Encode(snapshot) != json)
            throw Conflict();
        return snapshot;
    }

    // Compare complete canonical rows; old backups cannot remove or replace
    // a reviewed baseline. Caller holds the managed restore generation gate.
    internal static void RequireEquivalentForRestore(string currentPath, string candidatePath)
    {
        using var current = DatabaseBackup.OpenRaw(currentPath, SqliteOpenMode.ReadOnly);
        using var candidate = DatabaseBackup.OpenRaw(candidatePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(current);
        DatabaseBackup.RequireIdentity(candidate);
        using var left = current.CreateCommand();
        using var right = candidate.CreateCommand();
        left.CommandText = Query + " ORDER BY e.PlanId COLLATE BINARY;";
        right.CommandText = left.CommandText;
        using var a = left.ExecuteReader();
        using var b = right.ExecuteReader();
        while (true)
        {
            bool hasA = a.Read(), hasB = b.Read();
            if (hasA != hasB) throw Conflict();
            if (!hasA) return;
            _ = Parse(a);
            _ = Parse(b);
            if (a.GetString(5) != b.GetString(5)) throw Conflict();
        }
    }

    internal static bool Same(UserManager7ExpectedPolicy left, UserManager7ExpectedPolicy right) =>
        Encode(UserManager7PolicyComparison.Snapshot(left)) == Encode(UserManager7PolicyComparison.Snapshot(right));

    private static InvalidOperationException Conflict() =>
        new("UM7 expected policy differs or has stale scope; reconciliation required.");
}
