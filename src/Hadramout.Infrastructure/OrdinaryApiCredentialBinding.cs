using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace Hadramout.Infrastructure;

// A protected local receipt over the exact two encrypted credential envelopes
// and explicit ordinary endpoint. Never confers network identity or authorization.
[SupportedOSPlatform("windows")]
internal static class OrdinaryApiCredentialBinding
{
    private static string Purpose(OrdinaryApiTarget target) =>
        "ordinary-api-binding/v1/" + target.Host + "/" + target.Port.ToString(CultureInfo.InvariantCulture);

    private static (byte[] User, byte[] Password, byte[]? Proof)? Read(
        SqliteConnection c, SqliteTransaction tx, Guid routerId)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT CASE WHEN typeof(c.UsernameEnvelope)='blob' AND length(c.UsernameEnvelope) BETWEEN 1 AND $max
                THEN c.UsernameEnvelope END,
                   CASE WHEN typeof(c.PasswordEnvelope)='blob' AND length(c.PasswordEnvelope) BETWEEN 1 AND $max
                THEN c.PasswordEnvelope END,
                   CASE WHEN typeof(b.Proof)='blob' AND length(b.Proof) BETWEEN 1 AND $max
                THEN b.Proof END
            FROM router_credentials c LEFT JOIN ordinary_api_credential_bindings b ON b.RouterId=c.RouterId
            WHERE c.RouterId=$id;
            """;
        cmd.Parameters.AddWithValue("$max", RouterCredentialProtector.MaxEnvelopeLength);
        cmd.Parameters.AddWithValue("$id", routerId);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read() || reader.IsDBNull(0) || reader.IsDBNull(1)) return null;
        return (reader.GetFieldValue<byte[]>(0), reader.GetFieldValue<byte[]>(1),
            reader.IsDBNull(2) ? null : reader.GetFieldValue<byte[]>(2));
    }

    private static byte[] Digest(byte[] usernameEnvelope, byte[] passwordEnvelope)
    {
        Span<byte> pair = stackalloc byte[64];
        SHA256.HashData(usernameEnvelope, pair[..32]);
        SHA256.HashData(passwordEnvelope, pair[32..]);
        return SHA256.HashData(pair);
    }

    internal static bool HasBinding(SqliteConnection c, SqliteTransaction tx, OrdinaryApiTarget target)
    {
        var bound = OpenBound(c, tx, target);
        if (bound is not { } value) return false;
        using var lease = value.Lease;
        return true;
    }

    // Load and authenticate the exact credential envelopes from one SQLite
    // snapshot. The caller owns the plaintext lease; the stamp identifies
    // the authenticated receipt, not the router or the plaintext password.
    internal static (RouterCredentialLease Lease, byte[] Stamp)? OpenBound(
        SqliteConnection c, SqliteTransaction tx, OrdinaryApiTarget target)
    {
        var row = Read(c, tx, target.RouterId);
        if (row is not { } value || value.Proof is null) return null;
        try
        {
            byte[] clear = RouterCredentialProtector.Unprotect(target.RouterId, Purpose(target), value.Proof);
            try
            {
                if (!CryptographicOperations.FixedTimeEquals(clear, Digest(value.User, value.Password))) return null;
                byte[] stamp = SHA256.HashData(value.Proof);
                return (RouterCredentialStore.OpenLease(target.RouterId, value.User, value.Password), stamp);
            }
            finally { CryptographicOperations.ZeroMemory(clear); }
        }
        catch (CryptographicException) { return null; }
    }

    // The caller owns the exact target and generation transaction. An existing
    // credential must have been explicitly confirmed or written in that transaction.
    internal static void Record(SqliteConnection c, SqliteTransaction tx, OrdinaryApiTarget target)
    {
        var row = Read(c, tx, target.RouterId)
            ?? throw new InvalidOperationException("Available local credential required.");
        using var lease = RouterCredentialStore.OpenLease(target.RouterId, row.User, row.Password);
        byte[] digest = Digest(row.User, row.Password);
        byte[] proof = RouterCredentialProtector.Protect(target.RouterId, Purpose(target), digest);
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO ordinary_api_credential_bindings(RouterId,Proof) VALUES($id,$proof)
            ON CONFLICT(RouterId) DO UPDATE SET Proof=excluded.Proof;
            """;
        cmd.Parameters.AddWithValue("$id", target.RouterId);
        cmd.Parameters.Add("$proof", SqliteType.Blob).Value = proof;
        cmd.ExecuteNonQuery();
    }

    internal static void Confirm(SqliteConnection c, SqliteTransaction tx, OrdinaryApiTarget target,
        ReadOnlySpan<byte> username, ReadOnlySpan<byte> password)
    {
        var row = Read(c, tx, target.RouterId)
            ?? throw new InvalidOperationException("Available local credential required.");
        using var lease = RouterCredentialStore.OpenLease(target.RouterId, row.User, row.Password);
        bool matches = CryptographicOperations.FixedTimeEquals(lease.Username, username)
            & CryptographicOperations.FixedTimeEquals(lease.Password, password);
        if (!matches) throw new InvalidOperationException("Explicit credential confirmation did not match.");
        if (!HasBinding(c, tx, target)) Record(c, tx, target);
    }

    // A restored snapshot must not silently introduce, roll back or drop
    // an explicit receipt. Compare ciphertext only; no decrypt on restore.
    internal static void RequireEquivalentForRestore(string currentPath, string candidatePath)
    {
        using var current = DatabaseBackup.OpenRaw(currentPath, SqliteOpenMode.ReadOnly);
        using var candidate = DatabaseBackup.OpenRaw(candidatePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(current);
        DatabaseBackup.RequireIdentity(candidate);
        using var a = current.CreateCommand();
        using var b = candidate.CreateCommand();
        const string query = """
            SELECT b.RouterId,
                CASE WHEN typeof(b.Proof)='blob' AND length(b.Proof) BETWEEN 1 AND $max THEN b.Proof END,
                CASE WHEN typeof(c.UsernameEnvelope)='blob' AND length(c.UsernameEnvelope) BETWEEN 1 AND $max THEN c.UsernameEnvelope END,
                CASE WHEN typeof(c.PasswordEnvelope)='blob' AND length(c.PasswordEnvelope) BETWEEN 1 AND $max THEN c.PasswordEnvelope END
            FROM ordinary_api_credential_bindings b
            LEFT JOIN router_credentials c ON c.RouterId=b.RouterId
            ORDER BY b.RouterId COLLATE BINARY;
            """;
        a.CommandText = query;
        b.CommandText = query;
        a.Parameters.AddWithValue("$max", RouterCredentialProtector.MaxEnvelopeLength);
        b.Parameters.AddWithValue("$max", RouterCredentialProtector.MaxEnvelopeLength);
        using var left = a.ExecuteReader();
        using var right = b.ExecuteReader();
        while (true)
        {
            bool hasLeft = left.Read(), hasRight = right.Read();
            if (hasLeft != hasRight) throw RestoreConflict();
            if (!hasLeft) return;
            if (left.GetString(0) != right.GetString(0)) throw RestoreConflict();
            for (int i = 1; i <= 3; i++)
                if (left.IsDBNull(i) || right.IsDBNull(i) ||
                    !left.GetFieldValue<byte[]>(i).AsSpan().SequenceEqual(right.GetFieldValue<byte[]>(i)))
                    throw RestoreConflict();
        }
    }

    private static InvalidOperationException RestoreConflict() =>
        new("Ordinary API credential binding differs; explicit restore review required.");
}
