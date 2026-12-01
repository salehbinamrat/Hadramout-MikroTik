using Microsoft.Data.Sqlite;

namespace Hadramout.Infrastructure;

// Qualification storage. Never register automatically from a live observation.
internal sealed class UserManager7ExpectedGroupPolicyStore(string databasePath)
{
    private const string Query = """
        SELECT PlanId,GroupRemoteId,GroupName,OuterAuths,InnerAuths,Attributes
        FROM um7_expected_group_policies
        """;

    private static void RequireBound(UserManager7ExpectedPolicy? plan, UserManager7GroupPolicy group)
    {
        if (plan is null || plan.GroupName != group.Name || plan.GroupRemoteId != group.RemoteId)
            throw Conflict();
        Validate(group);
    }

    internal static void Validate(UserManager7GroupPolicy group)
    {
        ArgumentNullException.ThrowIfNull(group);
        UserManager6Records.ValidateKey(group.Name, nameof(group.Name));
        if (group.Name.StartsWith('*') || !UserManager6Records.IsOpaqueRemoteId(group.RemoteId) ||
            string.IsNullOrEmpty(group.OuterAuthsRaw) ||
            !ValidField(group.OuterAuthsRaw, 512) || !ValidField(group.InnerAuthsRaw, 512) ||
            !ValidField(group.AttributesRaw, 4096))
            throw new ArgumentException("Valid explicit UM7 group policy required.", nameof(group));
    }

    private static bool ValidField(string? value, int maxBytes) =>
        value is not null && !value.Any(char.IsControl) &&
        System.Text.Encoding.UTF8.GetByteCount(value) <= maxBytes;

    internal bool Register(Guid planId, UserManager7GroupPolicy group)
    {
        ValidateId(planId);
        Validate(group);
        using var c = DatabaseStore.OpenExisting(databasePath);
        using var tx = c.BeginTransaction(deferred: false);
        var plan = UserManager7ExpectedPolicyStore.Read(c, tx, planId);
        RequireBound(plan, group);
        var existing = Read(c, tx, planId);
        if (existing is not null)
        {
            if (existing != group) throw Conflict();
            return false;
        }
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO um7_expected_group_policies(PlanId,GroupRemoteId,GroupName,OuterAuths,InnerAuths,Attributes)
            VALUES($id,$remote,$name,$outer,$inner,$attributes);
            """;
        cmd.Parameters.AddWithValue("$id", planId);
        cmd.Parameters.AddWithValue("$remote", group.RemoteId);
        cmd.Parameters.AddWithValue("$name", group.Name);
        cmd.Parameters.AddWithValue("$outer", group.OuterAuthsRaw);
        cmd.Parameters.AddWithValue("$inner", group.InnerAuthsRaw);
        cmd.Parameters.AddWithValue("$attributes", group.AttributesRaw);
        cmd.ExecuteNonQuery();
        tx.Commit();
        return true;
    }

    internal UserManager7GroupPolicy? Read(Guid planId)
    {
        ValidateId(planId);
        if (!Path.IsPathFullyQualified(databasePath))
            throw new ArgumentException("Absolute database path required.", nameof(databasePath));
        using var c = DatabaseBackup.OpenRaw(databasePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(c);
        using var tx = c.BeginTransaction(deferred: true);
        return Read(c, tx, planId);
    }

    internal static UserManager7GroupPolicy? Read(SqliteConnection c, SqliteTransaction tx, Guid planId)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = Query + " WHERE PlanId=$id;";
        cmd.Parameters.AddWithValue("$id", planId);
        UserManager7GroupPolicy group;
        using (var reader = cmd.ExecuteReader())
        {
            if (!reader.Read()) return null;
            group = Parse(reader);
        }
        RequireBound(UserManager7ExpectedPolicyStore.Read(c, tx, planId), group);
        return group;
    }

    private static UserManager7GroupPolicy Parse(SqliteDataReader reader)
    {
        var group = new UserManager7GroupPolicy(reader.GetString(1), reader.GetString(2),
            reader.GetString(3), reader.GetString(4), reader.GetString(5));
        Validate(group);
        return group;
    }

    internal static void RequireEquivalentForRestore(string currentPath, string candidatePath)
    {
        using var current = DatabaseBackup.OpenRaw(currentPath, SqliteOpenMode.ReadOnly);
        using var candidate = DatabaseBackup.OpenRaw(candidatePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(current);
        DatabaseBackup.RequireIdentity(candidate);
        var left = ReadAll(current);
        var right = ReadAll(candidate);
        if (!left.SequenceEqual(right)) throw Conflict();
    }

    private static List<(Guid PlanId, UserManager7GroupPolicy Group)> ReadAll(SqliteConnection c)
    {
        using var tx = c.BeginTransaction(deferred: true);
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = Query + " ORDER BY PlanId COLLATE BINARY;";
        var rows = new List<(Guid PlanId, UserManager7GroupPolicy Group)>();
        using (var reader = cmd.ExecuteReader())
            while (reader.Read()) rows.Add((reader.GetGuid(0), Parse(reader)));
        foreach (var row in rows)
            RequireBound(UserManager7ExpectedPolicyStore.Read(c, tx, row.PlanId), row.Group);
        return rows;
    }

    private static void ValidateId(Guid id)
    {
        if (id == Guid.Empty) throw new ArgumentException("Plan identity required.", nameof(id));
    }

    private static InvalidOperationException Conflict() =>
        new("UM7 expected group policy differs or has stale scope; reconciliation required.");
}
