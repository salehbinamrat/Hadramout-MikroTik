using System.Security.Cryptography;
using Hadramout.Infrastructure;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed class UserManager7DualSignedReviewTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private static byte[] Sign(ECDsa key, byte[] bytes) => key.SignData(bytes, HashAlgorithmName.SHA256,
        DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

    [Theory]
    [InlineData("valid")]
    [InlineData("valid-boundary")]
    [InlineData("same-key")]
    [InlineData("same-key-alternate-encoding")]
    [InlineData("wrong-curve-key")]
    [InlineData("same-id")]
    [InlineData("case-alias")]
    [InlineData("wrong-challenge")]
    [InlineData("empty-challenge")]
    [InlineData("wrong-operator")]
    [InlineData("wrong-evidence")]
    [InlineData("wrong-reviewer-pin")]
    [InlineData("future-issued")]
    [InlineData("expired")]
    [InlineData("long-window")]
    [InlineData("before-evidence")]
    [InlineData("tampered-approval")]
    [InlineData("bad-operator-signature")]
    [InlineData("bad-reviewer-signature")]
    [InlineData("bad-operator-pin")]
    [InlineData("operator-key-substitution")]
    [InlineData("changed-trace")]
    [InlineData("wrong-scope")]
    [InlineData("stale-evidence")]
    public void RequiresIndependentValidSignaturesAndFreshBoundChallenge(string scenario)
    {
        using var reviewer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var op = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var scope = new UserManager7LabEvidenceScope(Guid.NewGuid(), Guid.NewGuid(),
            new string('A', 64), "*1", "*4", new string('b', 40), "isolated-test", "7.21.1", "7.21.1");
        var expectedScope = scope;
        byte[] trace = "synthetic lab evidence"u8.ToArray();
        var evidence = new UserManager7LabEvidence(scope, "7.21.1", "7.21.1", "reviewer-01",
            Now.AddHours(-1), Hash(trace), UserManager7SignedLabEvidence.RequiredCaseMask);
        if (scenario == "stale-evidence") evidence = evidence with { CompletedAtUtc = Now.AddHours(-25) };
        byte[] reviewerKey = reviewer.ExportSubjectPublicKeyInfo();
        string reviewerPin = Hash(reviewerKey);
        byte[] evidenceBytes = UserManager7SignedLabEvidence.Encode(evidence);
        byte[] evidenceSignature = Sign(reviewer, evidenceBytes);
        byte[] operatorKey = op.ExportSubjectPublicKeyInfo();
        string operatorPin = Hash(operatorKey);
        Guid challenge = Guid.NewGuid();
        string expectedOperator = "operator-01";
        var approval = new UserManager7OperatorReview(challenge, expectedOperator, Hash(evidenceBytes),
            reviewerPin, Now.AddMinutes(-1), Now.AddMinutes(1));

        approval = scenario switch
        {
            "valid-boundary" => approval with { IssuedAtUtc = Now, ExpiresAtUtc = Now.AddMinutes(5) },
            "same-id" => approval with { OperatorId = evidence.ReviewerId },
            "case-alias" => approval with { OperatorId = "REVIEWER-01" },
            "wrong-challenge" => approval with { ChallengeId = Guid.NewGuid() },
            "wrong-operator" => approval with { OperatorId = "other-operator" },
            "wrong-evidence" => approval with { EvidenceSha256 = new string('B', 64) },
            "wrong-reviewer-pin" => approval with { ReviewerKeySha256 = new string('B', 64) },
            "future-issued" => approval with { IssuedAtUtc = Now.AddTicks(1) },
            "expired" => approval with { ExpiresAtUtc = Now },
            "long-window" => approval with { ExpiresAtUtc = approval.IssuedAtUtc.AddMinutes(5).AddTicks(1) },
            "before-evidence" => approval with { IssuedAtUtc = evidence.CompletedAtUtc.AddTicks(-1),
                ExpiresAtUtc = evidence.CompletedAtUtc.AddMinutes(1) },
            _ => approval
        };
        if (scenario is "same-id" or "case-alias") expectedOperator = approval.OperatorId;
        byte[] signature = Sign(op, UserManager7DualSignedReview.Encode(approval));
        switch (scenario)
        {
            case "same-key":
                operatorKey = reviewerKey;
                operatorPin = reviewerPin;
                signature = Sign(reviewer, UserManager7DualSignedReview.Encode(approval));
                break;
            case "same-key-alternate-encoding":
                // Non-minimal BER length of the same DER SubjectPublicKeyInfo.
                // Whether import rejects or accepts BER, the role separation
                // cannot be bypassed by pinning another encoding of this key.
                Assert.Equal(0x30, (int)reviewerKey[0]);
                Assert.Equal(reviewerKey.Length - 2, (int)reviewerKey[1]);
                operatorKey = [0x30, 0x81, reviewerKey[1], .. reviewerKey[2..]];
                operatorPin = Hash(operatorKey);
                signature = Sign(reviewer, UserManager7DualSignedReview.Encode(approval));
                break;
            case "wrong-curve-key":
                using (var wrongCurve = ECDsa.Create(ECCurve.NamedCurves.nistP384))
                    operatorKey = wrongCurve.ExportSubjectPublicKeyInfo();
                operatorPin = Hash(operatorKey);
                break;
            case "empty-challenge": challenge = Guid.Empty; break;
            case "tampered-approval": approval = approval with { ExpiresAtUtc = Now.AddMinutes(2) }; break;
            case "bad-operator-signature": signature[0] ^= 1; break;
            case "bad-reviewer-signature": evidenceSignature[0] ^= 1; break;
            case "bad-operator-pin": operatorPin = new string('F', 64); break;
            case "operator-key-substitution": operatorKey = other.ExportSubjectPublicKeyInfo(); operatorPin = Hash(operatorKey); break;
            case "changed-trace": trace[0] ^= 1; break;
            case "wrong-scope": expectedScope = scope with { RouterId = Guid.NewGuid() }; break;
        }
        string Verify() => UserManager7DualSignedReview.Verify(evidence, expectedScope, evidence.ReviewerId,
            reviewerKey, reviewerPin, trace, evidenceSignature, approval, challenge, expectedOperator,
            operatorKey, operatorPin, signature, Now);

        if (scenario is "valid" or "valid-boundary")
            Assert.Equal(Hash(UserManager7DualSignedReview.Encode(approval)), Verify());
        else
            Assert.Throws<InvalidDataException>(() => Verify());
    }

    [Theory]
    [InlineData("empty-challenge")]
    [InlineData("invalid-id")]
    [InlineData("noncanonical-hash")]
    [InlineData("non-utc")]
    [InlineData("zero-window")]
    public void CanonicalApprovalEncodingRejectsMalformedInputs(string scenario)
    {
        var approval = new UserManager7OperatorReview(Guid.NewGuid(), "operator-01",
            new string('A', 64), new string('B', 64), Now, Now.AddMinutes(1));
        approval = scenario switch
        {
            "empty-challenge" => approval with { ChallengeId = Guid.Empty },
            "invalid-id" => approval with { OperatorId = "operator\n01" },
            "noncanonical-hash" => approval with { EvidenceSha256 = new string('a', 64) },
            "non-utc" => approval with { IssuedAtUtc = Now.ToOffset(TimeSpan.FromHours(3)) },
            _ => approval with { ExpiresAtUtc = Now }
        };
        Assert.Throws<InvalidDataException>(() => UserManager7DualSignedReview.Encode(approval));
    }
}
