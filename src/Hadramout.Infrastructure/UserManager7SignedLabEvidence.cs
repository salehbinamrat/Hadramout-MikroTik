using System.Security.Cryptography;
using System.Text;

namespace Hadramout.Infrastructure;

internal sealed record UserManager7LabEvidenceScope(Guid RouterId, Guid ReservationId,
    string LeafSha256, string AccountRemoteId, string AssignmentRemoteId, string TestedCommit, string LabId,
    string RouterOsVersion, string UserManagerVersion);

internal sealed record UserManager7LabEvidence(UserManager7LabEvidenceScope Scope,
    string RouterOsVersion, string UserManagerVersion, string ReviewerId,
    DateTimeOffset CompletedAtUtc, string TraceSha256, int PassedCaseMask);

// This is an offline evidence verifier, not an authorization or dispatch capability.
// Trust in the reviewer key, scope, wall clock, isolated lab and actual observations
// must be established separately. Never trust a key carried in the evidence itself.
internal static class UserManager7SignedLabEvidence
{
    // Disabled identity, ready assignment, enable/readback semantics, interrupted
    // receipt, concurrent drift, already enabled, missing accounting, stale visibility.
    internal const int RequiredCaseMask = 0xff;
    internal const int MaximumTraceBytes = 1024 * 1024;
    private static readonly TimeSpan MaxAge = TimeSpan.FromHours(24);

    internal static string Verify(UserManager7LabEvidence evidence, UserManager7LabEvidenceScope expected,
        string expectedReviewer, ReadOnlySpan<byte> trustedPublicKey, string trustedKeySha256,
        ReadOnlySpan<byte> sanitizedTrace, ReadOnlySpan<byte> signature, DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        ValidateScope(expected);
        ValidateToken(expectedReviewer);
        if (evidence.Scope != expected || evidence.ReviewerId != expectedReviewer)
            throw new InvalidDataException("UM7 lab evidence scope or reviewer mismatch.");
        if (nowUtc.Offset != TimeSpan.Zero || evidence.CompletedAtUtc.Offset != TimeSpan.Zero ||
            evidence.CompletedAtUtc > nowUtc || nowUtc - evidence.CompletedAtUtc > MaxAge)
            throw new InvalidDataException("UM7 lab evidence timestamp is not within the supported UTC window.");
        if (sanitizedTrace.Length is < 1 or > MaximumTraceBytes ||
            !IsHex(evidence.TraceSha256, 64, upper: true) ||
            Convert.ToHexString(SHA256.HashData(sanitizedTrace)) != evidence.TraceSha256)
            throw new InvalidDataException("UM7 sanitized trace digest mismatch.");
        byte[] canonical = Encode(evidence);
        VerifyPinnedSignature(canonical, trustedPublicKey, trustedKeySha256, signature);
        // A hash of the signed canonical statement, not a live permission token.
        return Convert.ToHexString(SHA256.HashData(canonical));
    }

    // Require canonical SPKI as exported by the platform. This also prevents
    // encoding aliases of a single EC key from bypassing role separation.
    internal static void VerifyPinnedSignature(ReadOnlySpan<byte> canonical,
        ReadOnlySpan<byte> trustedPublicKey, string trustedKeySha256, ReadOnlySpan<byte> signature)
    {
        if (trustedPublicKey.Length is < 1 or > 512 || signature.Length != 64 ||
            !IsHex(trustedKeySha256, 64, upper: true) ||
            Convert.ToHexString(SHA256.HashData(trustedPublicKey)) != trustedKeySha256)
            throw new InvalidDataException("UM7 signer key pin or signature size mismatch.");

        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(trustedPublicKey, out int consumed);
            if (consumed != trustedPublicKey.Length || key.KeySize != 256 ||
                key.ExportParameters(false).Curve.Oid.Value != "1.2.840.10045.3.1.7" ||
                !trustedPublicKey.SequenceEqual(key.ExportSubjectPublicKeyInfo()) ||
                !key.VerifyData(canonical, signature, HashAlgorithmName.SHA256,
                    DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
                throw new InvalidDataException("UM7 signed statement rejected.");
        }
        catch (CryptographicException ex)
        {
            throw new InvalidDataException("UM7 signer key or signature invalid.", ex);
        }
    }

    // Versioned binary encoding: BinaryWriter little-endian numbers and
    // length-prefixed strict UTF-8 strings in fixed order, no culture or JSON ambiguity.
    internal static byte[] Encode(UserManager7LabEvidence evidence)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        ValidateScope(evidence.Scope);
        // The same version fields are already signed by the v1 encoding.
        // They must now also match the independently expected scope.
        if (evidence.RouterOsVersion != evidence.Scope.RouterOsVersion ||
            evidence.UserManagerVersion != evidence.Scope.UserManagerVersion)
            throw new InvalidDataException("UM7 lab evidence release differs from expected scope.");
        ValidateToken(evidence.ReviewerId);
        if (evidence.CompletedAtUtc.Offset != TimeSpan.Zero ||
            !IsHex(evidence.TraceSha256, 64, upper: true) ||
            evidence.PassedCaseMask != RequiredCaseMask)
            throw new InvalidDataException("UM7 lab evidence is incomplete or noncanonical.");
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, new UTF8Encoding(false, true), leaveOpen: true);
        writer.Write("Hadramout/UM7/isolated-lab-evidence/v1");
        var scope = evidence.Scope;
        writer.Write(scope.RouterId.ToString("N"));
        writer.Write(scope.ReservationId.ToString("N"));
        writer.Write(scope.LeafSha256);
        writer.Write(scope.AccountRemoteId);
        writer.Write(scope.AssignmentRemoteId);
        writer.Write(scope.TestedCommit);
        writer.Write(scope.LabId);
        writer.Write(evidence.RouterOsVersion);
        writer.Write(evidence.UserManagerVersion);
        writer.Write(evidence.ReviewerId);
        writer.Write(evidence.CompletedAtUtc.UtcDateTime.Ticks);
        writer.Write(evidence.TraceSha256);
        writer.Write(evidence.PassedCaseMask);
        writer.Flush();
        return stream.ToArray();
    }

    private static void ValidateScope(UserManager7LabEvidenceScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (scope.RouterId == Guid.Empty || scope.ReservationId == Guid.Empty ||
            !IsHex(scope.LeafSha256, 64, upper: true) ||
            !IsHex(scope.TestedCommit, 40, upper: false) ||
            !UserManager6Records.IsOpaqueRemoteId(scope.AccountRemoteId) ||
            !UserManager6Records.IsOpaqueRemoteId(scope.AssignmentRemoteId))
            throw new InvalidDataException("UM7 lab evidence scope invalid.");
        ValidateToken(scope.LabId);
        RequireCompatibleRelease(scope.RouterOsVersion, scope.UserManagerVersion);
    }

    // Deliberately accept only the exact same stable numeric v7 release
    // for the system and package. Channel suffixes are not signed release IDs.
    internal static void RequireCompatibleRelease(string? routerOs, string? userManager)
    {
        if (routerOs is null || userManager is null || routerOs != userManager ||
            routerOs.Contains(' ') || RouterOsInventory.ClassifyVersion(routerOs) != RouterOsFamily.V7)
            throw new InvalidDataException("Explicit matching numeric RouterOS v7 and User Manager releases required.");
    }

    internal static void ValidateToken(string? value)
    {
        if (value is null || value.Length is < 1 or > 128 ||
            !value.All(c => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9')
                or '.' or '_' or '-'))
            throw new InvalidDataException("UM7 lab evidence identifier invalid.");
    }

    internal static bool IsHex(string? value, int length, bool upper) =>
        value is not null && value.Length == length && value.Any(c => c != '0') &&
        value.All(c => c is >= '0' and <= '9' || (upper ? c is >= 'A' and <= 'F' : c is >= 'a' and <= 'f'));
}
