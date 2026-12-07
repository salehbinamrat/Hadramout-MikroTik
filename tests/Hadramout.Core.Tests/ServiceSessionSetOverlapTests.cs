using Hadramout.Core;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed class ServiceSessionSetOverlapTests
{
    [Theory]
    [InlineData("empty", SessionSetOverlap.Empty)]
    [InlineData("single", SessionSetOverlap.SingleSession)]
    [InlineData("touching", SessionSetOverlap.PairwiseDisjoint)]
    [InlineData("unordered", SessionSetOverlap.PairwiseDisjoint)]
    [InlineData("equivalent-offsets", SessionSetOverlap.PairwiseDisjoint)]
    [InlineData("last-pair-overlaps", SessionSetOverlap.Overlap)]
    [InlineData("contained", SessionSetOverlap.Overlap)]
    [InlineData("same-start", SessionSetOverlap.Overlap)]
    [InlineData("missing-even-with-overlap", SessionSetOverlap.EvidenceUnavailable)]
    [InlineData("no-declaration", SessionSetOverlap.EvidenceUnavailable)]
    [InlineData("missing-observations", SessionSetOverlap.EvidenceUnavailable)]
    [InlineData("foreign", SessionSetOverlap.EvidenceUnavailable)]
    [InlineData("invalid-boundary", SessionSetOverlap.EvidenceUnavailable)]
    public void ClassifiesOnlyACompleteDeclaredSet(string scenario, SessionSetOverlap expected)
    {
        var scope = new ServiceUsageScope(Guid.NewGuid(), Guid.NewGuid(), BackendKind.Hotspot, Guid.NewGuid());
        var t = DateTimeOffset.UnixEpoch;
        var end = t.AddHours(6);
        var a = new ServiceSessionIntervalEvidence(scope, Guid.NewGuid(), Guid.NewGuid(), t, t.AddHours(1));
        var b = new ServiceSessionIntervalEvidence(scope, Guid.NewGuid(), Guid.NewGuid(), a.End, t.AddHours(3));
        var c = new ServiceSessionIntervalEvidence(scope, Guid.NewGuid(), Guid.NewGuid(), b.End, end);
        ServiceSessionSetDeclaration? declaration = new(scope, t, end, Guid.NewGuid(), [a.SessionId, b.SessionId, c.SessionId]);
        ServiceSessionIntervalEvidence?[]? observations = [a, b, c];

        switch (scenario)
        {
            case "empty": declaration = declaration with { SessionIds = [] }; observations = []; break;
            case "single": declaration = declaration with { SessionIds = [a.SessionId] }; observations = [a]; break;
            case "unordered": observations = [c, a, b]; break;
            case "equivalent-offsets":
                observations = [c with { Start = c.Start!.Value.ToOffset(TimeSpan.FromHours(3)) }, a, b]; break;
            case "last-pair-overlaps": observations = [a, b, c with { Start = t.AddHours(2) }]; break;
            case "contained": observations = [c, b, a with { End = end }]; break;
            case "same-start": observations = [a, b with { Start = t }, c]; break;
            case "missing-even-with-overlap": observations = [a, b with { Start = t }]; break;
            case "no-declaration": declaration = null; observations = []; break;
            case "missing-observations": observations = null; break;
            case "foreign": observations = [a, b, c with { Scope = scope with { SubjectId = Guid.NewGuid() } }]; break;
            case "invalid-boundary": observations = [a, b, c with { End = null }]; break;
        }

        Assert.Equal(expected, ServiceSessionSetOverlap.Assess(scope, t, end, declaration, observations));
    }
}
