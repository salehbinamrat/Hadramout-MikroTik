using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Hadramout.Infrastructure;

// Qualification only. An explicit per-plan limit, never inferred from a router.
internal sealed class UserManager7ExpectedIndividualPolicyStore(string databasePath)
{
    private const string Query = "SELECT PlanId,SharedUsers FROM um7_expected_individual_policies";

    internal static int ParseSharedUsers(string? raw)
    {
        if (!int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out int count) ||
            count < 1 || count.ToString(CultureInfo.InvariantCulture) != raw)
            throw new ArgumentException("Explicit positive canonical shared-users required.", nameof(raw));
        return count;
    }

    internal bool Register(Guid planId, int sharedUsers)
    {
        ValidateId(planId);
        if (sharedUsers < 1) throw new ArgumentOutOfRangeException(nameof(sharedUsers));
        using var c = DatabaseStore.OpenExisting(databasePath);
        using var tx = c.BeginTransaction(deferred: false);
        RequireGroup(c, tx, planId);
        int? existing = Read(c, tx, planId);
        if (existing.HasValue)
        {
            if (existing.Value != sharedUsers) throw Conflict();
            return false;
        }
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO um7_expected_individual_policies(PlanId,SharedUsers) VALUES($id,$shared);";
        cmd.Parameters.AddWithValue("$id", planId);
        cmd.Parameters.AddWithValue("$shared", sharedUsers);
        cmd.ExecuteNonQuery();
        tx.Commit();
        return true;
    }

    internal int? Read(Guid planId)
    {
        ValidateId(planId);
        if (!Path.IsPathFullyQualified(databasePath))
            throw new ArgumentException("Absolute database path required.", nameof(databasePath));
        using var c = DatabaseBackup.OpenRaw(databasePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(c);
        using var tx = c.BeginTransaction(deferred: true);
        return Read(c, tx, planId);
    }

    internal static int? Read(SqliteConnection c, SqliteTransaction tx, Guid planId)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = Query + " WHERE PlanId=$id;";
        cmd.Parameters.AddWithValue("$id", planId);
        int count;
        using (var reader = cmd.ExecuteReader())
        {
            if (!reader.Read()) return null;
            count = ReadCount(reader);
        }
        RequireGroup(c, tx, planId);
        return count;
    }

    private static int ReadCount(SqliteDataReader reader)
    {
        if (reader.GetValue(1) is not long value || value < 1 || value > int.MaxValue)
            throw Conflict();
        return (int)value;
    }

    private static void RequireGroup(SqliteConnection c, SqliteTransaction tx, Guid planId)
    {
        // This also validates the canonical plan and current backend/router/pin.
        if (UserManager7ExpectedGroupPolicyStore.Read(c, tx, planId) is null)
            throw Conflict();
    }

    internal static void RequireEquivalentForRestore(string currentPath, string candidatePath)
    {
        using var current = DatabaseBackup.OpenRaw(currentPath, SqliteOpenMode.ReadOnly);
        using var candidate = DatabaseBackup.OpenRaw(candidatePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(current);
        DatabaseBackup.RequireIdentity(candidate);
        if (!ReadAll(current).SequenceEqual(ReadAll(candidate))) throw Conflict();
    }

    private static List<(Guid PlanId, int SharedUsers)> ReadAll(SqliteConnection c)
    {
        using var tx = c.BeginTransaction(deferred: true);
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = Query + " ORDER BY PlanId COLLATE BINARY;";
        var rows = new List<(Guid PlanId, int SharedUsers)>();
        using (var reader = cmd.ExecuteReader())
            while (reader.Read()) rows.Add((reader.GetGuid(0), ReadCount(reader)));
        foreach (var row in rows) RequireGroup(c, tx, row.PlanId);
        return rows;
    }

    private static void ValidateId(Guid id)
    {
        if (id == Guid.Empty) throw new ArgumentException("Plan identity required.", nameof(id));
    }

    private static InvalidOperationException Conflict() =>
        new("UM7 expected individual policy differs or has stale scope; reconciliation required.");
}
