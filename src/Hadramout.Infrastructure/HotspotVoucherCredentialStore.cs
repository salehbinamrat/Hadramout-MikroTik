using System.Runtime.Versioning;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace Hadramout.Infrastructure;

// A local-only credential lease. Username-only is an explicit mode, not a
// missing record or an empty password accidentally supplied by a caller.
internal sealed class HotspotVoucherCredentialLease(bool usernameOnly, byte[] clear) : IDisposable
{
    private byte[]? value = clear;
    internal bool UsernameOnly { get; } = usernameOnly;
    internal ReadOnlyMemory<byte> Password
    {
        get
        {
            var bytes = value ?? throw new ObjectDisposedException(nameof(HotspotVoucherCredentialLease));
            return UsernameOnly ? ReadOnlyMemory<byte>.Empty : bytes;
        }
    }
    public void Dispose()
    {
        var bytes = Interlocked.Exchange(ref value, null);
        if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
    }
}

[SupportedOSPlatform("windows")]
internal sealed class HotspotVoucherCredentialStore(string databasePath)
{
    private const string UsernameOnlyPurpose = "hotspot-username-only/v1";
    private const string PasswordPurpose = "hotspot-voucher-password/v1";

    internal void SaveUsernameOnly(Guid reservationId) => Save(reservationId, 1, "username-only"u8);

    internal void SavePassword(Guid reservationId, ReadOnlySpan<byte> password)
    {
        ValidatePassword(password);
        Save(reservationId, 2, password);
    }

    internal static void SavePassword(SqliteConnection c, SqliteTransaction tx,
        Guid reservationId, ReadOnlySpan<byte> password)
    {
        ValidatePassword(password);
        Save(c, tx, reservationId, 2, password);
    }

    private static void ValidatePassword(ReadOnlySpan<byte> password)
    {
        if (password.IsEmpty) throw new ArgumentException("Explicit username-only mode required.", nameof(password));
        UserManager6CreateWire.ValidatePassword(password);
    }

    private void Save(Guid reservationId, int mode, ReadOnlySpan<byte> clear)
    {
        ValidateId(reservationId);
        using var c = DatabaseStore.OpenExisting(databasePath);
        using var tx = c.BeginTransaction(deferred: false);
        Save(c, tx, reservationId, mode, clear);
        tx.Commit();
    }

    private static void Save(SqliteConnection c, SqliteTransaction tx, Guid reservationId,
        int mode, ReadOnlySpan<byte> clear)
    {
        ValidateId(reservationId);
        if (HotspotCreateIntentStore.Read(c, tx, reservationId) is null)
            throw new InvalidOperationException("Prepared Hotspot intent required.");
        byte[] envelope = RouterCredentialProtector.Protect(reservationId, Purpose(mode), clear);
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO hotspot_voucher_credentials(ReservationId,Mode,Envelope) VALUES($id,$mode,$envelope);";
        cmd.Parameters.AddWithValue("$id", reservationId);
        cmd.Parameters.AddWithValue("$mode", mode);
        cmd.Parameters.Add("$envelope", SqliteType.Blob).Value = envelope;
        if (cmd.ExecuteNonQuery() != 1)
            throw new InvalidOperationException("Hotspot credential was not stored.");
    }

    internal HotspotVoucherCredentialLease? Load(Guid reservationId)
    {
        ValidateId(reservationId);
        if (!Path.IsPathFullyQualified(databasePath))
            throw new ArgumentException("Absolute database path required.");
        using var c = DatabaseBackup.OpenRaw(databasePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(c);
        using var tx = c.BeginTransaction(deferred: true);
        return Load(c, tx, reservationId);
    }

    internal static HotspotVoucherCredentialLease? Load(SqliteConnection c, SqliteTransaction tx, Guid reservationId)
    {
        ValidateId(reservationId);
        int mode;
        byte[] envelope;
        using (var cmd = c.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                SELECT CASE WHEN typeof(Mode)='integer' AND Mode IN (1,2) THEN Mode END,
                       CASE WHEN typeof(Envelope)='blob' AND length(Envelope) BETWEEN 1 AND $max THEN Envelope END
                FROM hotspot_voucher_credentials WHERE ReservationId=$id;
                """;
            cmd.Parameters.AddWithValue("$id", reservationId);
            cmd.Parameters.AddWithValue("$max", RouterCredentialProtector.MaxEnvelopeLength);
            using var reader = cmd.ExecuteReader();
            if (!reader.Read()) return null;
            if (reader.IsDBNull(0) || reader.IsDBNull(1)) throw Failure();
            mode = reader.GetInt32(0);
            envelope = reader.GetFieldValue<byte[]>(1);
        }
        if (HotspotCreateIntentStore.Read(c, tx, reservationId) is null)
            throw new InvalidOperationException("Retained Hotspot intent required.");
        byte[]? clear = null;
        try
        {
            clear = RouterCredentialProtector.Unprotect(reservationId, Purpose(mode), envelope);
            if (mode == 1)
            {
                if (!clear.AsSpan().SequenceEqual("username-only"u8)) throw Failure();
            }
            else
            {
                if (clear.Length == 0) throw Failure();
                UserManager6CreateWire.ValidatePassword(clear);
            }
            var lease = new HotspotVoucherCredentialLease(mode == 1, clear);
            clear = null;
            return lease;
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException) { throw Failure(); }
        finally { if (clear is not null) CryptographicOperations.ZeroMemory(clear); }
    }

    // Ciphertext parity only; the managed restore gate also checks intent scope.
    internal static void RequireEquivalentForRestore(string currentPath, string candidatePath)
    {
        using var current = DatabaseBackup.OpenRaw(currentPath, SqliteOpenMode.ReadOnly);
        using var candidate = DatabaseBackup.OpenRaw(candidatePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(current);
        DatabaseBackup.RequireIdentity(candidate);
        using var a = current.CreateCommand();
        using var b = candidate.CreateCommand();
        const string query = """
            SELECT ReservationId,
                CASE WHEN typeof(Mode)='integer' AND Mode IN (1,2) THEN Mode END,
                CASE WHEN typeof(Envelope)='blob' AND length(Envelope) BETWEEN 1 AND 20513 THEN Envelope END
            FROM hotspot_voucher_credentials ORDER BY ReservationId COLLATE BINARY;
            """;
        a.CommandText = query;
        b.CommandText = query;
        using var left = a.ExecuteReader();
        using var right = b.ExecuteReader();
        while (true)
        {
            bool hasLeft = left.Read(), hasRight = right.Read();
            if (hasLeft != hasRight) throw Conflict();
            if (!hasLeft) return;
            if (left.GetString(0) != right.GetString(0) || left.IsDBNull(1) || right.IsDBNull(1) ||
                left.GetInt32(1) != right.GetInt32(1) || left.IsDBNull(2) || right.IsDBNull(2) ||
                !left.GetFieldValue<byte[]>(2).AsSpan().SequenceEqual(right.GetFieldValue<byte[]>(2)))
                throw Conflict();
        }
    }

    private static string Purpose(int mode) => mode switch
    {
        1 => UsernameOnlyPurpose,
        2 => PasswordPurpose,
        _ => throw Failure()
    };
    private static void ValidateId(Guid id)
    {
        if (id == Guid.Empty) throw new ArgumentException("Reservation identity required.", nameof(id));
    }
    private static CryptographicException Failure() => new("Stored Hotspot credential is unavailable or invalid.");
    private static InvalidOperationException Conflict() => new("Hotspot credential evidence differs; reconciliation required.");
}
