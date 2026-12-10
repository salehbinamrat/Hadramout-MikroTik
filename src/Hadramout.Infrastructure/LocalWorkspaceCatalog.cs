using System.Runtime.Versioning;
using Microsoft.Data.Sqlite;
using Hadramout.Core;

namespace Hadramout.Infrastructure;

// A bounded read-only local projection, never a remote account or sales report.
public sealed record LocalWorkspaceCatalogRow(string Site, string Router, string Backend, string Plan, string Batch, long Count)
{
    public Guid RouterId { get; init; }
    public Guid BackendId { get; init; }
    public Guid PlanId { get; init; }
}

public sealed record LocalCatalogPage(IReadOnlyList<LocalWorkspaceCatalogRow> Rows, bool HasNext);

[SupportedOSPlatform("windows")]
public static class LocalWorkspaceCatalog
{
    public static IReadOnlyList<LocalWorkspaceCatalogRow> Read(ManagedDatabaseSession session, Guid expectedGeneration, bool batches)
        => ReadPageCore(session, expectedGeneration, batches, 0, 500, "", true).Rows;

    public static LocalCatalogPage ReadPage(ManagedDatabaseSession session, Guid expectedGeneration,
        bool batches, int page, string search, BackendKind? backend = null, Guid? planId = null) =>
        ReadPageCore(session, expectedGeneration, batches, page, 100, search, false, backend, planId);

    private static LocalCatalogPage ReadPageCore(ManagedDatabaseSession session, Guid expectedGeneration,
        bool batches, int page, int size, string search, bool requireComplete,
        BackendKind? backend = null, Guid? planId = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(search);
        if (page is < 0 or > 100000) throw new ArgumentOutOfRangeException(nameof(page));
        if (search.Length > 128) throw new ArgumentException("Search too long.", nameof(search));
        if (backend is { } kindFilter && !Enum.IsDefined(kindFilter)) throw new ArgumentOutOfRangeException(nameof(backend));
        if (planId.HasValue && (!batches || planId.Value == Guid.Empty)) throw new ArgumentException("Exact batch plan required.", nameof(planId));
        using var gate = session.AcquireQualificationOperation(expectedGeneration);
        using var connection = DatabaseBackup.OpenRaw(session.DatabasePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(connection);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = batches ? """
            SELECT s.Name,r.Name,b.Kind,p.Name,CAST(v.Id AS TEXT),
                (SELECT COUNT(*) FROM voucher_reservations n WHERE n.BackendId=b.Id AND n.BatchId=v.Id),r.Id,b.Id,p.Id
            FROM voucher_batches v JOIN plans p ON p.Id=v.PlanId AND p.BackendId=v.BackendId
            JOIN backends b ON b.Id=p.BackendId JOIN routers r ON r.Id=b.RouterId JOIN sites s ON s.Id=r.SiteId
            WHERE ($backend IS NULL OR b.Kind=$backend) AND ($plan IS NULL OR p.Id=$plan)
                AND ($search='' OR instr(s.Name,$search)>0 OR instr(r.Name,$search)>0 OR instr(p.Name,$search)>0 OR instr(CAST(v.Id AS TEXT),$search)>0)
            ORDER BY s.Name,r.Name,b.Kind,p.Name,v.Id LIMIT $limit OFFSET $offset;
            """ : """
            SELECT s.Name,r.Name,b.Kind,p.Name,'',
                (SELECT COUNT(*) FROM voucher_batches v WHERE v.BackendId=b.Id AND v.PlanId=p.Id),r.Id,b.Id,p.Id
            FROM plans p JOIN backends b ON b.Id=p.BackendId JOIN routers r ON r.Id=b.RouterId JOIN sites s ON s.Id=r.SiteId
            WHERE ($backend IS NULL OR b.Kind=$backend)
                AND ($search='' OR instr(s.Name,$search)>0 OR instr(r.Name,$search)>0 OR instr(p.Name,$search)>0)
            ORDER BY s.Name,r.Name,b.Kind,p.Name,p.Id LIMIT $limit OFFSET $offset;
            """;
        cmd.Parameters.AddWithValue("$search", search);
        cmd.Parameters.AddWithValue("$backend", backend.HasValue ? (object)(int)backend.Value : DBNull.Value);
        if (batches) cmd.Parameters.AddWithValue("$plan", planId.HasValue ? (object)planId.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("$limit", size + 1);
        cmd.Parameters.AddWithValue("$offset", (long)page * size);
        using var reader = cmd.ExecuteReader();
        var rows = new List<LocalWorkspaceCatalogRow>();
        while (reader.Read())
        {
            if (rows.Count == size)
            {
                if (requireComplete) throw new InvalidOperationException("Local list exceeds the view limit; pagination is required.");
                return new(rows.AsReadOnly(), true);
            }
            var kind = (Hadramout.Core.BackendKind)reader.GetInt32(2);
            if (!Enum.IsDefined(kind)) throw new InvalidDataException("Unknown local backend.");
            rows.Add(new(reader.GetString(0), reader.GetString(1), kind.ToString(), reader.GetString(3), reader.GetString(4), reader.GetInt64(5))
            { RouterId = reader.GetGuid(6), BackendId = reader.GetGuid(7), PlanId = reader.GetGuid(8) });
        }
        return new(rows.AsReadOnly(), false);
    }
}
