using System.Security.Cryptography;
using Hadramout.Infrastructure;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed class UserManager7SignedLabEvidenceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private static UserManager7LabEvidenceScope Scope() =>
        new(Guid.NewGuid(), Guid.NewGuid(), new string('A', 64), "*1", "*4",
            new string('b', 40), "isolated-lab-01", "7.21.1", "7.21.1");

    private static byte[] Trace() => "synthetic sanitized fixture only"u8.ToArray();
    private static string Hash(byte[] value) => Convert.ToHexString(SHA256.HashData(value));
    private static UserManager7LabEvidence Evidence(UserManager7LabEvidenceScope scope, byte[] trace) =>
        new(scope, "7.21.1", "7.21.1", "reviewer-01", Now.AddHours(-1), Hash(trace),
            UserManager7SignedLabEvidence.RequiredCaseMask);

    private static byte[] Sign(ECDsa key, UserManager7LabEvidence evidence) =>
        key.SignData(UserManager7SignedLabEvidence.Encode(evidence), HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

    [Theory]
    [InlineData(0)]
    [InlineData(24)]
    public void ExactSignedEvidenceWithinWindowReturnsCanonicalDigest(int ageHours)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var scope = Scope();
        var trace = Trace();
        var evidence = Evidence(scope, trace) with { CompletedAtUtc = Now.AddHours(-ageHours) };
        var publicKey = key.ExportSubjectPublicKeyInfo();
        var signature = Sign(key, evidence);
        var digest = UserManager7SignedLabEvidence.Verify(evidence, scope, "reviewer-01",
            publicKey, Hash(publicKey), trace, signature, Now);
        Assert.Equal(Hash(UserManager7SignedLabEvidence.Encode(evidence)), digest);
    }

    [Theory]
    [InlineData("router")]
    [InlineData("reservation")]
    [InlineData("router-pin")]
    [InlineData("account")]
    [InlineData("assignment")]
    [InlineData("commit")]
    [InlineData("lab")]
    [InlineData("reviewer")]
    [InlineData("stale")]
    [InlineData("future")]
    [InlineData("trace")]
    [InlineData("signature")]
    [InlineData("version-tamper")]
    [InlineData("different-signed-release")]
    [InlineData("different-expected-release")]
    [InlineData("package-tamper")]
    [InlineData("key-pin")]
    [InlineData("different-key")]
    [InlineData("trailing-key")]
    [InlineData("empty-trace")]
    [InlineData("oversize-trace")]
    [InlineData("short-signature")]
    [InlineData("incomplete-cases")]
    [InlineData("extra-cases")]
    [InlineData("non-utc-clock")]
    public void RejectsUntrustedOrIncompleteEvidence(string scenario)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var expected = Scope();
        var trace = Trace();
        var evidence = Evidence(expected, trace);
        var publicKey = key.ExportSubjectPublicKeyInfo();
        var pin = Hash(publicKey);
        string reviewer = "reviewer-01";
        DateTimeOffset clock = Now;
        // Re-sign well-formed mismatched or expired statements to prove that a
        // valid signature alone cannot bypass scope or time checks.
        evidence = scenario switch
        {
            "router" => evidence with { Scope = expected with { RouterId = Guid.NewGuid() } },
            "reservation" => evidence with { Scope = expected with { ReservationId = Guid.NewGuid() } },
            "router-pin" => evidence with { Scope = expected with { LeafSha256 = new string('B', 64) } },
            "account" => evidence with { Scope = expected with { AccountRemoteId = "*9" } },
            "assignment" => evidence with { Scope = expected with { AssignmentRemoteId = "*9" } },
            "commit" => evidence with { Scope = expected with { TestedCommit = new string('c', 40) } },
            "lab" => evidence with { Scope = expected with { LabId = "different-lab" } },
            "reviewer" => evidence with { ReviewerId = "reviewer-02" },
            "stale" => evidence with { CompletedAtUtc = Now.AddHours(-24).AddTicks(-1) },
            "future" => evidence with { CompletedAtUtc = Now.AddTicks(1) },
            _ => evidence
        };
        var signature = Sign(key, evidence);
        switch (scenario)
        {
            case "trace": trace[0] ^= 1; break;
            case "signature": signature[0] ^= 1; break;
            case "version-tamper": evidence = evidence with { RouterOsVersion = "7.22" }; break;
            case "package-tamper": evidence = evidence with { UserManagerVersion = "7.22" }; break;
            case "different-signed-release":
                evidence = evidence with { Scope = expected with { RouterOsVersion = "7.22", UserManagerVersion = "7.22" },
                    RouterOsVersion = "7.22", UserManagerVersion = "7.22" };
                signature = Sign(key, evidence);
                break;
            case "different-expected-release":
                expected = expected with { RouterOsVersion = "7.22", UserManagerVersion = "7.22" };
                break;
            case "key-pin": pin = new string('F', 64); break;
            case "different-key": publicKey = other.ExportSubjectPublicKeyInfo(); pin = Hash(publicKey); break;
            case "trailing-key": publicKey = [.. publicKey, 0]; pin = Hash(publicKey); break;
            case "empty-trace": trace = []; evidence = evidence with { TraceSha256 = Hash(trace) }; signature = Sign(key, evidence); break;
            case "oversize-trace":
                trace = new byte[UserManager7SignedLabEvidence.MaximumTraceBytes + 1];
                evidence = evidence with { TraceSha256 = Hash(trace) };
                signature = Sign(key, evidence);
                break;
            case "short-signature": signature = signature[..63]; break;
            case "incomplete-cases": evidence = evidence with { PassedCaseMask = 0x7f }; break;
            case "extra-cases": evidence = evidence with { PassedCaseMask = 0x1ff }; break;
            case "non-utc-clock": clock = Now.ToOffset(TimeSpan.FromHours(3)); break;
        }
        Assert.Throws<InvalidDataException>(() => UserManager7SignedLabEvidence.Verify(evidence,
            expected, reviewer, publicKey, pin, trace, signature, clock));
    }

    [Theory]
    [InlineData("non-utc-completion")]
    [InlineData("invalid-lab")]
    [InlineData("oversize-reviewer")]
    [InlineData("invalid-commit")]
    [InlineData("empty-reservation")]
    public void CanonicalEncodingRejectsAmbiguousInputs(string scenario)
    {
        var evidence = Evidence(Scope(), Trace());
        evidence = scenario switch
        {
            "non-utc-completion" => evidence with { CompletedAtUtc = Now.ToOffset(TimeSpan.FromHours(3)) },
            "invalid-lab" => evidence with { Scope = evidence.Scope with { LabId = "a\nb" } },
            "oversize-reviewer" => evidence with { ReviewerId = new string('r', 129) },
            "invalid-commit" => evidence with { Scope = evidence.Scope with { TestedCommit = new string('B', 40) } },
            _ => evidence with { Scope = evidence.Scope with { ReservationId = Guid.Empty } }
        };
        Assert.Throws<InvalidDataException>(() => UserManager7SignedLabEvidence.Encode(evidence));
    }

    [Theory]
    [InlineData("7.21.1", "7.21.1", true)]
    [InlineData("7.22", "7.22", true)]
    [InlineData("7.21.1", "7.21.2", false)]
    [InlineData("7.21", "7.21.0", false)]
    [InlineData("6.49.18", "6.49.18", false)]
    [InlineData("7.21.1 (stable)", "7.21.1 (stable)", false)]
    [InlineData("7.22rc1", "7.22rc1", false)]
    [InlineData("7.022", "7.022", false)]
    [InlineData("7.21.1.0", "7.21.1.0", false)]
    [InlineData("", "", false)]
    [InlineData(null, null, false)]
    public void RequiresExactNumericMatchingV7Release(string? router, string? package, bool valid)
    {
        if (valid) UserManager7SignedLabEvidence.RequireCompatibleRelease(router, package);
        else Assert.Throws<InvalidDataException>(() => UserManager7SignedLabEvidence.RequireCompatibleRelease(router, package));
    }

}
