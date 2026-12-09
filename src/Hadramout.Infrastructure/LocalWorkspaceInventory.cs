using System.Runtime.Versioning;
using Microsoft.Data.Sqlite;

namespace Hadramout.Infrastructure;

// Local database inventory only. Counts are not router readings, live
// sessions, confirmed creations, card lifecycle states or sales.
public sealed record LocalWorkspaceSnapshot(long Sites, long Routers, long Backends,
    long Plans, long Batches, long ReservedNames, DateTimeOffset ObservedAtUtc);

[SupportedOSPlatform("windows")]
public static class LocalWorkspaceInventory
{
    public static LocalWorkspaceSnapshot Read(ManagedDatabaseSession session, Guid expectedGeneration)
    {
        ArgumentNullException.ThrowIfNull(session);
        using var gate = session.AcquireQualificationOperation(expectedGeneration);
        using var connection = DatabaseBackup.OpenRaw(session.DatabasePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(connection);
        using var command = connection.CreateCommand();
        // A single SQL statement observes one SQLite snapshot. No names,
        // credentials, raw secrets, remote data or application writes.
        command.CommandText = """
            SELECT (SELECT COUNT(*) FROM sites),
                   (SELECT COUNT(*) FROM routers),
                   (SELECT COUNT(*) FROM backends),
                   (SELECT COUNT(*) FROM plans),
                   (SELECT COUNT(*) FROM voucher_batches),
                   (SELECT COUNT(*) FROM voucher_reservations);
            """;
        using var reader = command.ExecuteReader();
        if (!reader.Read()) throw new InvalidDataException("Local inventory did not return a snapshot.");
        var result = new LocalWorkspaceSnapshot(reader.GetInt64(0), reader.GetInt64(1),
            reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4), reader.GetInt64(5),
            DateTimeOffset.UtcNow);
        if (reader.Read()) throw new InvalidDataException("Unexpected local inventory rows.");
        return result;
    }
}
