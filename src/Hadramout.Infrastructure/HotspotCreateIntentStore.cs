using System.Runtime.Versioning;
using Microsoft.Data.Sqlite;

namespace Hadramout.Infrastructure;

internal sealed record HotspotCreateIntent(Guid ReservationId, Guid BackendId, Guid RouterId,
    Guid BatchId, Guid PlanId, string Username, string PlanName, string LeafSha256, string ProfileName);

// Local preparation only. No password, dispatch permission, activation or network I/O.
internal sealed class HotspotCreateIntentStore(string databasePath)
{
    private const string CurrentScope = """
        SELECT v.Id,v.BackendId,b.RouterId,batch.Id,p.Id,v.Username,p.Name,t.LeafSha256
        FROM voucher_reservations v
        JOIN backends b ON b.Id=v.BackendId AND b.Kind=1
        JOIN voucher_batches batch ON batch.Id=v.BatchId AND batch.BackendId=v.BackendId
        JOIN plans p ON p.Id=batch.PlanId AND p.BackendId=v.BackendId
        JOIN router_targets t ON t.RouterId=b.RouterId
        WHERE v.Id=$id
            AND NOT EXISTS (SELECT 1 FROM um6_create_journal j WHERE j.ReservationId=v.Id)
            AND NOT EXISTS (SELECT 1 FROM um7_create_intents i WHERE i.ReservationId=v.Id);
        """;
    private const string Projection = """
        SELECT ReservationId,BackendId,RouterId,BatchId,PlanId,Username,PlanName,LeafSha256,ProfileName
        FROM hotspot_create_intents
        """;

    internal HotspotCreateIntent Prepare(Guid reservationId, string profileName)
    {
        ValidateId(reservationId);
        HotspotRecords.ValidateName(profileName, nameof(profileName));
        using var c = DatabaseStore.OpenExisting(databasePath);
        using var tx = c.BeginTransaction(deferred: false);
        var intent = Prepare(c, tx, reservationId, profileName);
        tx.Commit();
        return intent;
    }

    // Only local preparation for an existing reservation. No claim or dispatch.
    [SupportedOSPlatform("windows")]
    internal HotspotCreateIntent PrepareWithPassword(Guid reservationId, string profileName,
        ReadOnlySpan<byte> password)
    {
        using var c = DatabaseStore.OpenExisting(databasePath);
        using var tx = c.BeginTransaction(deferred: false);
        var intent = PrepareWithPassword(c, tx, reservationId, profileName, password);
        tx.Commit();
        return intent;
    }

    [SupportedOSPlatform("windows")]
    internal static HotspotCreateIntent PrepareWithPassword(SqliteConnection c, SqliteTransaction tx,
        Guid reservationId, string profileName, ReadOnlySpan<byte> password)
    {
        ValidateId(reservationId);
        HotspotRecords.ValidateName(profileName, nameof(profileName));
        var intent = Prepare(c, tx, reservationId, profileName);
        HotspotVoucherCredentialStore.SavePassword(c, tx, reservationId, password);
        return intent;
    }

    private static HotspotCreateIntent Prepare(SqliteConnection c, SqliteTransaction tx,
        Guid reservationId, string profileName)
    {
        var expected = ReadCurrent(c, tx, reservationId, profileName);
        var existing = Read(c, tx, reservationId);
        if (existing is not null)
        {
            if (existing != expected) throw Conflict();
            return existing;
        }
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO hotspot_create_intents(ReservationId,BackendId,RouterId,BatchId,PlanId,Username,
                PlanName,LeafSha256,ProfileName)
            VALUES($id,$backend,$router,$batch,$plan,$username,$planName,$pin,$profile);
            """;
        cmd.Parameters.AddWithValue("$id", expected.ReservationId);
        cmd.Parameters.AddWithValue("$backend", expected.BackendId);
        cmd.Parameters.AddWithValue("$router", expected.RouterId);
        cmd.Parameters.AddWithValue("$batch", expected.BatchId);
        cmd.Parameters.AddWithValue("$plan", expected.PlanId);
        cmd.Parameters.AddWithValue("$username", expected.Username);
        cmd.Parameters.AddWithValue("$planName", expected.PlanName);
        cmd.Parameters.AddWithValue("$pin", expected.LeafSha256);
        cmd.Parameters.AddWithValue("$profile", expected.ProfileName);
        if (cmd.ExecuteNonQuery() != 1)
            throw new InvalidOperationException("Hotspot intent was not stored.");
        return expected;
    }

    internal HotspotCreateIntent? Read(Guid reservationId)
    {
        ValidateId(reservationId);
        if (!Path.IsPathFullyQualified(databasePath))
            throw new ArgumentException("Absolute database path required.");
        using var c = DatabaseBackup.OpenRaw(databasePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(c);
        using var tx = c.BeginTransaction(deferred: true);
        return Read(c, tx, reservationId);
    }

    internal static HotspotCreateIntent? Read(SqliteConnection c, SqliteTransaction tx, Guid id)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = Projection + " WHERE ReservationId=$id;";
        cmd.Parameters.AddWithValue("$id", id);
        HotspotCreateIntent row;
        using (var reader = cmd.ExecuteReader())
        {
            if (!reader.Read()) return null;
            row = Parse(reader);
        }
        RequireCurrent(c, tx, row);
        return row;
    }

    private static HotspotCreateIntent Parse(SqliteDataReader r) =>
        new(r.GetGuid(0), r.GetGuid(1), r.GetGuid(2), r.GetGuid(3), r.GetGuid(4),
            r.GetString(5), r.GetString(6), r.GetString(7), r.GetString(8));

    private static HotspotCreateIntent ReadCurrent(SqliteConnection c, SqliteTransaction tx,
        Guid id, string profileName)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = CurrentScope;
        cmd.Parameters.AddWithValue("$id", id);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) throw Conflict();
        var row = new HotspotCreateIntent(r.GetGuid(0), r.GetGuid(1), r.GetGuid(2),
            r.GetGuid(3), r.GetGuid(4), r.GetString(5), r.GetString(6), r.GetString(7), profileName);
        Validate(row);
        return row;
    }

    private static void RequireCurrent(SqliteConnection c, SqliteTransaction tx, HotspotCreateIntent row)
    {
        Validate(row);
        if (ReadCurrent(c, tx, row.ReservationId, row.ProfileName) != row) throw Conflict();
    }

    private static void Validate(HotspotCreateIntent row)
    {
        if (row.ReservationId == Guid.Empty || row.BackendId == Guid.Empty || row.RouterId == Guid.Empty ||
            row.BatchId == Guid.Empty || row.PlanId == Guid.Empty ||
            !UserManager7SignedLabEvidence.IsHex(row.LeafSha256, 64, upper: true))
            throw Conflict();
        try
        {
            HotspotRecords.ValidateName(row.Username, nameof(row.Username));
            HotspotRecords.ValidateName(row.ProfileName, nameof(row.ProfileName));
            UserManager6Records.ValidateKey(row.PlanName, nameof(row.PlanName));
        }
        catch (ArgumentException ex) { throw new InvalidOperationException("Invalid retained Hotspot intent.", ex); }
    }

    internal static void RequireEquivalentForRestore(string currentPath, string candidatePath)
    {
        using var current = DatabaseBackup.OpenRaw(currentPath, SqliteOpenMode.ReadOnly);
        using var candidate = DatabaseBackup.OpenRaw(candidatePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(current);
        DatabaseBackup.RequireIdentity(candidate);
        if (!ReadAll(current).SequenceEqual(ReadAll(candidate))) throw Conflict();
    }

    private static List<HotspotCreateIntent> ReadAll(SqliteConnection c)
    {
        using var tx = c.BeginTransaction(deferred: true);
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = Projection + " ORDER BY ReservationId COLLATE BINARY;";
        var rows = new List<HotspotCreateIntent>();
        using (var r = cmd.ExecuteReader())
            while (r.Read()) rows.Add(Parse(r));
        foreach (var row in rows) RequireCurrent(c, tx, row);
        return rows;
    }

    private static void ValidateId(Guid id)
    {
        if (id == Guid.Empty) throw new ArgumentException("Reservation identity required.", nameof(id));
    }

    private static InvalidOperationException Conflict() =>
        new("Hotspot creation intent is missing, conflicting or no longer bound to its retained scope.");
}
