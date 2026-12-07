using Hadramout.Core;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed class ServiceSessionIntervalTests
{
    [Theory]
    [InlineData("overlap", ServiceSessionIntervalRelation.Overlap)]
    [InlineData("reversed", ServiceSessionIntervalRelation.Overlap)]
    [InlineData("contained", ServiceSessionIntervalRelation.Overlap)]
    [InlineData("equal", ServiceSessionIntervalRelation.Overlap)]
    [InlineData("touching", ServiceSessionIntervalRelation.Disjoint)]
    [InlineData("gap", ServiceSessionIntervalRelation.Disjoint)]
    [InlineData("offset", ServiceSessionIntervalRelation.Disjoint)]
    [InlineData("foreign", ServiceSessionIntervalRelation.ScopeMismatch)]
    [InlineData("foreign-first", ServiceSessionIntervalRelation.ScopeMismatch)]
    [InlineData("empty-session", ServiceSessionIntervalRelation.MembershipUnverified)]
    [InlineData("missing-proof", ServiceSessionIntervalRelation.MembershipUnverified)]
    [InlineData("empty-proof", ServiceSessionIntervalRelation.MembershipUnverified)]
    [InlineData("same-session", ServiceSessionIntervalRelation.SameSession)]
    [InlineData("missing-start", ServiceSessionIntervalRelation.IntervalUnavailable)]
    [InlineData("missing-end", ServiceSessionIntervalRelation.IntervalUnavailable)]
    [InlineData("zero", ServiceSessionIntervalRelation.IntervalUnavailable)]
    [InlineData("inverted", ServiceSessionIntervalRelation.IntervalUnavailable)]
    [InlineData("outside", ServiceSessionIntervalRelation.IntervalUnavailable)]
    [InlineData("bad-scope", ServiceSessionIntervalRelation.InvalidRequest)]
    [InlineData("bad-window", ServiceSessionIntervalRelation.InvalidRequest)]
    [InlineData("missing-session", ServiceSessionIntervalRelation.MembershipUnverified)]
    public void ClassifiesOnlyTwoExplicitIntervals(string scenario, ServiceSessionIntervalRelation expected)
    {
        var scope = new ServiceUsageScope(Guid.NewGuid(), Guid.NewGuid(), BackendKind.Hotspot, Guid.NewGuid());
        var t = DateTimeOffset.UnixEpoch;
        var start = t;
        var end = t.AddHours(4);
        var a = new ServiceSessionIntervalEvidence(scope, Guid.NewGuid(), Guid.NewGuid(), t, t.AddHours(2));
        var b = new ServiceSessionIntervalEvidence(scope, Guid.NewGuid(), Guid.NewGuid(), t.AddHours(1), t.AddHours(3));

        switch (scenario)
        {
            case "reversed": (a, b) = (b, a); break;
            case "contained": b = b with { End = t.AddMinutes(90) }; break;
            case "equal": b = b with { Start = a.Start, End = a.End }; break;
            case "touching": b = b with { Start = t.AddHours(2) }; break;
            case "gap": b = b with { Start = t.AddMinutes(150) }; break;
            case "offset": b = b with { Start = t.AddHours(2).ToOffset(TimeSpan.FromHours(3)), End = end }; break;
            case "foreign": b = b with { Scope = scope with { SubjectId = Guid.NewGuid() } }; break;
            case "foreign-first": a = a with { Scope = scope with { BackendId = Guid.NewGuid() } }; break;
            case "empty-session": b = b with { SessionId = Guid.Empty }; break;
            case "missing-proof": b = b with { MembershipEvidenceId = null }; break;
            case "empty-proof": a = a with { MembershipEvidenceId = Guid.Empty }; break;
            case "same-session": b = b with { SessionId = a.SessionId }; break;
            case "missing-start": b = b with { Start = null }; break;
            case "missing-end": b = b with { End = null }; break;
            case "zero": b = b with { End = b.Start }; break;
            case "inverted": b = b with { End = t }; break;
            case "outside": a = a with { Start = t.AddTicks(-1) }; break;
            case "bad-scope": scope = scope with { RouterId = Guid.Empty }; break;
            case "bad-window": end = start; break;
        }

        Assert.Equal(expected, ServiceSessionInterval.Compare(scope, start, end, scenario == "missing-session" ? null : a, b));
    }
}
