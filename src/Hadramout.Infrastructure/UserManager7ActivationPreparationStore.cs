using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Hadramout.Infrastructure;

// Local historical preparation only. No authenticated review token, timestamp
// freshness guarantee, dispatch permission, activation claim or remote write.
internal sealed class UserManager7ActivationPreparationStore(string databasePath)
{
    private const string Query = "SELECT ReservationId,AssignmentRemoteId FROM um7_activation_preparations";

    internal bool TryPrepare(UserManager7IndividualPolicyAudit review)
    {
        ArgumentNullException.ThrowIfNull(review);
        var audit = review.GroupAudit.LinkAudit;
        var scope = audit.Scope;
        var id = scope.Creation.Intent.ReservationId;
        using var c = DatabaseStore.OpenExisting(databasePath);
        using var tx = c.BeginTransaction(deferred: false);
        RequireMatchingReview(c, tx, review);

        string? existing = Read(c, tx, id);
        if (existing is not null)
        {
            if (existing != scope.AssignmentRemoteId) throw Conflict();
            return false;
        }
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO um7_activation_preparations(ReservationId,AssignmentRemoteId) VALUES($id,$remote);";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$remote", scope.AssignmentRemoteId);
        cmd.ExecuteNonQuery();
        tx.Commit();
        return true;
    }

    internal static void RequireMatchingReview(SqliteConnection c, SqliteTransaction tx,
        UserManager7IndividualPolicyAudit review)
    {
        ArgumentNullException.ThrowIfNull(review);
        var audit = review.GroupAudit.LinkAudit;
        var scope = audit.Scope;
        var id = scope.Creation.Intent.ReservationId;
        var current = UserManager7ProfileLinkJournal.ReadPositiveLinkScope(c, tx, id);
        if (current != scope) throw Conflict();
        var (plan, group, count) = RequireBaselines(c, tx, current);
        UserManager7PolicyComparison.RequireMatch(plan, audit);
        UserManager7PreactivationChecks.RequireReadyAssignment(audit.Observation);
        if (review.GroupAudit.Group != group ||
            review.User != new UserManager7IndividualPolicy(current.Claim.AccountRemoteId,
                current.Creation.Intent.Username, current.Creation.Intent.GroupName,
                count.ToString(CultureInfo.InvariantCulture), "", ""))
            throw Conflict();

    }

    private static (UserManager7ExpectedPolicy Plan, UserManager7GroupPolicy Group, int Count)
        RequireBaselines(SqliteConnection c, SqliteTransaction tx, UserManager7PositiveLinkScope scope)
    {
        var planId = scope.Creation.Intent.PlanId;
        var plan = UserManager7ExpectedPolicyStore.Read(c, tx, planId) ?? throw Conflict();
        var group = UserManager7ExpectedGroupPolicyStore.Read(c, tx, planId) ?? throw Conflict();
        int count = UserManager7ExpectedIndividualPolicyStore.Read(c, tx, planId) ?? throw Conflict();
        UserManager7PolicyComparison.RequireBoundScope(plan, scope);
        UserManager7PreactivationChecks.RequireCompatibleProfile(plan.Policy.Profile,
            count.ToString(CultureInfo.InvariantCulture));
        return (plan, group, count);
    }

    internal string? Read(Guid reservationId)
    {
        if (reservationId == Guid.Empty) throw new ArgumentException("Reservation required.", nameof(reservationId));
        if (!Path.IsPathFullyQualified(databasePath))
            throw new ArgumentException("Absolute database path required.", nameof(databasePath));
        using var c = DatabaseBackup.OpenRaw(databasePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(c);
        using var tx = c.BeginTransaction(deferred: true);
        return Read(c, tx, reservationId);
    }

    internal static string? Read(SqliteConnection c, SqliteTransaction tx, Guid id)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = Query + " WHERE ReservationId=$id;";
        cmd.Parameters.AddWithValue("$id", id);
        string remote;
        using (var reader = cmd.ExecuteReader())
        {
            if (!reader.Read()) return null;
            remote = reader.GetString(1);
        }
        RequireRetained(c, tx, id, remote);
        return remote;
    }

    private static void RequireRetained(SqliteConnection c, SqliteTransaction tx, Guid id, string remote)
    {
        var scope = UserManager7ProfileLinkJournal.ReadPositiveLinkScope(c, tx, id);
        if (scope.AssignmentRemoteId != remote || !UserManager6Records.IsOpaqueRemoteId(remote))
            throw Conflict();
        _ = RequireBaselines(c, tx, scope);
    }

    internal static void RequireEquivalentForRestore(string currentPath, string candidatePath)
    {
        using var current = DatabaseBackup.OpenRaw(currentPath, SqliteOpenMode.ReadOnly);
        using var candidate = DatabaseBackup.OpenRaw(candidatePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(current);
        DatabaseBackup.RequireIdentity(candidate);
        if (!ReadAll(current).SequenceEqual(ReadAll(candidate))) throw Conflict();
    }

    private static List<(Guid Id, string RemoteId)> ReadAll(SqliteConnection c)
    {
        using var tx = c.BeginTransaction(deferred: true);
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = Query + " ORDER BY ReservationId COLLATE BINARY;";
        var rows = new List<(Guid Id, string RemoteId)>();
        using (var reader = cmd.ExecuteReader())
            while (reader.Read()) rows.Add((reader.GetGuid(0), reader.GetString(1)));
        foreach (var row in rows) RequireRetained(c, tx, row.Id, row.RemoteId);
        return rows;
    }

    private static InvalidOperationException Conflict() =>
        new("UM7 local activation preparation differs or has stale scope; reconciliation required.");
}
