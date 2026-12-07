using Hadramout.Core;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed class ServiceSessionEvidenceCompletenessTests
{
    [Theory]
    [InlineData("exact", SessionEvidenceCompleteness.MatchesDeclaration)]
    [InlineData("reordered", SessionEvidenceCompleteness.MatchesDeclaration)]
    [InlineData("explicit-empty", SessionEvidenceCompleteness.MatchesDeclaration)]
    [InlineData("overlap", SessionEvidenceCompleteness.MatchesDeclaration)]
    [InlineData("no-declaration", SessionEvidenceCompleteness.DeclarationUnavailable)]
    [InlineData("no-proof", SessionEvidenceCompleteness.DeclarationUnavailable)]
    [InlineData("foreign-declaration", SessionEvidenceCompleteness.DeclarationUnavailable)]
    [InlineData("wrong-window", SessionEvidenceCompleteness.DeclarationUnavailable)]
    [InlineData("duplicate-expected", SessionEvidenceCompleteness.DeclarationUnavailable)]
    [InlineData("empty-expected-id", SessionEvidenceCompleteness.DeclarationUnavailable)]
    [InlineData("missing", SessionEvidenceCompleteness.ObservationMismatch)]
    [InlineData("unexpected", SessionEvidenceCompleteness.ObservationMismatch)]
    [InlineData("duplicate-observation", SessionEvidenceCompleteness.ObservationMismatch)]
    [InlineData("no-observations", SessionEvidenceCompleteness.ObservationMismatch)]
    [InlineData("foreign-observation", SessionEvidenceCompleteness.ObservationMismatch)]
    [InlineData("unverified", SessionEvidenceCompleteness.ObservationMismatch)]
    [InlineData("outside", SessionEvidenceCompleteness.ObservationMismatch)]
    [InlineData("missing-end", SessionEvidenceCompleteness.ObservationMismatch)]
    [InlineData("invalid-window", SessionEvidenceCompleteness.InvalidRequest)]
    public void ComparesObservationsAgainstIndependentMembership(string scenario, SessionEvidenceCompleteness expected)
    {
        var scope = new ServiceUsageScope(Guid.NewGuid(), Guid.NewGuid(), BackendKind.Hotspot, Guid.NewGuid());
        var foreign = scope with { SubjectId = Guid.NewGuid() };
        var start = DateTimeOffset.UnixEpoch;
        var end = start.AddHours(4);
        var a = new ServiceSessionIntervalEvidence(scope, Guid.NewGuid(), Guid.NewGuid(), start, start.AddHours(2));
        var b = new ServiceSessionIntervalEvidence(scope, Guid.NewGuid(), Guid.NewGuid(), a.End, end);
        ServiceSessionSetDeclaration? declaration = new(scope, start, end, Guid.NewGuid(), [a.SessionId, b.SessionId]);
        ServiceSessionIntervalEvidence?[]? observed = [a, b];

        switch (scenario)
        {
            case "reordered": observed = [b, a]; break;
            case "explicit-empty": declaration = declaration with { SessionIds = [] }; observed = []; break;
            case "overlap": observed = [a, b with { Start = start.AddHours(1) }]; break;
            case "no-declaration": declaration = null; observed = []; break;
            case "no-proof": declaration = declaration with { EvidenceId = Guid.Empty }; break;
            case "foreign-declaration": declaration = declaration with { Scope = foreign }; break;
            case "wrong-window": declaration = declaration with { End = end.AddMinutes(-1) }; break;
            case "duplicate-expected": declaration = declaration with { SessionIds = [a.SessionId, a.SessionId] }; break;
            case "empty-expected-id": declaration = declaration with { SessionIds = [a.SessionId, Guid.Empty] }; break;
            case "missing": observed = [a]; break;
            case "unexpected": observed = [a, b with { SessionId = Guid.NewGuid() }]; break;
            case "duplicate-observation": observed = [a, a]; break;
            case "no-observations": observed = null; break;
            case "foreign-observation": observed = [a, b with { Scope = foreign }]; break;
            case "unverified": observed = [a, b with { MembershipEvidenceId = null }]; break;
            case "outside": observed = [a, b with { End = end.AddTicks(1) }]; break;
            case "missing-end": observed = [a, b with { End = null }]; break;
            case "invalid-window": end = start; break;
        }

        Assert.Equal(expected, ServiceSessionEvidenceCompleteness.Assess(scope, start, end, declaration, observed));
    }
}
