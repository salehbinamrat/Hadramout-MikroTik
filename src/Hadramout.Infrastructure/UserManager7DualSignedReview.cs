using System.Security.Cryptography;
using System.Text;

namespace Hadramout.Infrastructure;

internal sealed record UserManager7OperatorReview(Guid ChallengeId, string OperatorId,
    string EvidenceSha256, string ReviewerKeySha256, DateTimeOffset IssuedAtUtc,
    DateTimeOffset ExpiresAtUtc);

// Offline verification only. Independent trust provisioning, challenge generation,
// durable consumption and real lab approval are still separate requirements.
// Neither digest nor return value authorizes or dispatches a router mutation.
internal static class UserManager7DualSignedReview
{
    private static readonly TimeSpan MaxApprovalWindow = TimeSpan.FromMinutes(5);

    internal static string Verify(UserManager7LabEvidence evidence, UserManager7LabEvidenceScope expectedScope,
        string expectedReviewer, ReadOnlySpan<byte> reviewerKey, string reviewerPin,
        ReadOnlySpan<byte> trace, ReadOnlySpan<byte> evidenceSignature,
        UserManager7OperatorReview approval, Guid expectedChallenge, string expectedOperator,
        ReadOnlySpan<byte> operatorKey, string operatorPin, ReadOnlySpan<byte> approvalSignature,
        DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(approval);
        UserManager7SignedLabEvidence.ValidateToken(expectedOperator);
        string evidenceDigest = UserManager7SignedLabEvidence.Verify(evidence, expectedScope,
            expectedReviewer, reviewerKey, reviewerPin, trace, evidenceSignature, nowUtc);
        if (expectedChallenge == Guid.Empty || approval.ChallengeId != expectedChallenge ||
            approval.OperatorId != expectedOperator ||
            string.Equals(expectedReviewer, expectedOperator, StringComparison.OrdinalIgnoreCase) ||
            reviewerPin == operatorPin ||
            approval.EvidenceSha256 != evidenceDigest || approval.ReviewerKeySha256 != reviewerPin)
            throw new InvalidDataException("UM7 independent operator review does not match the verified evidence or challenge.");

        byte[] statement = Encode(approval);
        if (approval.IssuedAtUtc < evidence.CompletedAtUtc ||
            approval.IssuedAtUtc > nowUtc || approval.ExpiresAtUtc <= nowUtc ||
            approval.ExpiresAtUtc - approval.IssuedAtUtc > MaxApprovalWindow)
            throw new InvalidDataException("UM7 operator review timestamp is outside the supported window.");

        UserManager7SignedLabEvidence.VerifyPinnedSignature(statement, operatorKey, operatorPin, approvalSignature);
        return Convert.ToHexString(SHA256.HashData(statement));
    }

    internal static byte[] Encode(UserManager7OperatorReview approval)
    {
        ArgumentNullException.ThrowIfNull(approval);
        UserManager7SignedLabEvidence.ValidateToken(approval.OperatorId);
        if (approval.ChallengeId == Guid.Empty ||
            !UserManager7SignedLabEvidence.IsHex(approval.EvidenceSha256, 64, upper: true) ||
            !UserManager7SignedLabEvidence.IsHex(approval.ReviewerKeySha256, 64, upper: true) ||
            approval.IssuedAtUtc.Offset != TimeSpan.Zero || approval.ExpiresAtUtc.Offset != TimeSpan.Zero ||
            approval.ExpiresAtUtc <= approval.IssuedAtUtc)
            throw new InvalidDataException("UM7 operator review is incomplete or noncanonical.");

        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, new UTF8Encoding(false, true), leaveOpen: true);
        writer.Write("Hadramout/UM7/isolated-lab-operator-review/v1");
        writer.Write(approval.ChallengeId.ToString("N"));
        writer.Write(approval.OperatorId);
        writer.Write(approval.EvidenceSha256);
        writer.Write(approval.ReviewerKeySha256);
        writer.Write(approval.IssuedAtUtc.UtcDateTime.Ticks);
        writer.Write(approval.ExpiresAtUtc.UtcDateTime.Ticks);
        writer.Flush();
        return stream.ToArray();
    }
}
