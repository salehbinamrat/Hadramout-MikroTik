using System.Runtime.Versioning;
using Microsoft.Data.Sqlite;

namespace Hadramout.Infrastructure;

// A bounded read-only local projection, never a remote account or sales report.
public sealed record LocalWorkspaceCatalogRow(string Site, string Router, string Backend, string Plan, string Batch, long Count);

[SupportedOSPlatform("windows")]
public static class LocalWorkspaceCatalog
{
    public static IReadOnlyList<LocalWorkspaceCatalogRow> Read(ManagedDatabaseSession session, Guid expectedGeneration, bool batches)
    {
        ArgumentNullException.ThrowIfNull(session);
        using var gate = session.AcquireQualificationOperation(expectedGeneration);
        using var connection = DatabaseBackup.OpenRaw(session.DatabasePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(connection);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = batches ? """
            SELECT s.Name,r.Name,b.Kind,p.Name,CAST(v.Id AS TEXT),
                (SELECT COUNT(*) FROM voucher_reservations n WHERE n.BackendId=b.Id AND n.BatchId=v.Id)
            FROM voucher_batches v JOIN plans p ON p.Id=v.PlanId AND p.BackendId=v.BackendId
            JOIN backends b ON b.Id=p.BackendId JOIN routers r ON r.Id=b.RouterId JOIN sites s ON s.Id=r.SiteId
            ORDER BY s.Name,r.Name,b.Kind,p.Name,v.Id LIMIT 501;
            """ : """
            SELECT s.Name,r.Name,b.Kind,p.Name,'',
                (SELECT COUNT(*) FROM voucher_batches v WHERE v.BackendId=b.Id AND v.PlanId=p.Id)
            FROM plans p JOIN backends b ON b.Id=p.BackendId JOIN routers r ON r.Id=b.RouterId JOIN sites s ON s.Id=r.SiteId
            ORDER BY s.Name,r.Name,b.Kind,p.Name,p.Id LIMIT 501;
            """;
        using var reader = cmd.ExecuteReader();
        var rows = new List<LocalWorkspaceCatalogRow>();
        while (reader.Read())
        {
            if (rows.Count == 500) throw new InvalidOperationException("Local list exceeds the view limit; pagination is required.");
            var kind = (Hadramout.Core.BackendKind)reader.GetInt32(2);
            if (!Enum.IsDefined(kind)) throw new InvalidDataException("Unknown local backend.");
            rows.Add(new(reader.GetString(0), reader.GetString(1), kind.ToString(), reader.GetString(3), reader.GetString(4), reader.GetInt64(5)));
        }
        return rows.AsReadOnly();
    }
}
