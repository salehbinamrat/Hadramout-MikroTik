using Hadramout.Core;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed class ServiceSessionSetObservedTimeTests
{
    [Theory]
    [InlineData("sum", SessionSetObservedTimeState.Observed)]
    [InlineData("single", SessionSetObservedTimeState.Observed)]
    [InlineData("empty", SessionSetObservedTimeState.Observed)]
    [InlineData("zero", SessionSetObservedTimeState.Observed)]
    [InlineData("maximum", SessionSetObservedTimeState.Observed)]
    [InlineData("missing-session", SessionSetObservedTimeState.SessionEvidenceUnavailable)]
    [InlineData("no-declaration", SessionSetObservedTimeState.SessionEvidenceUnavailable)]
    [InlineData("duplicate", SessionSetObservedTimeState.SessionEvidenceUnavailable)]
    [InlineData("overlap", SessionSetObservedTimeState.Overlap)]
    [InlineData("missing-series", SessionSetObservedTimeState.CounterEvidenceUnavailable)]
    [InlineData("missing-boundary", SessionSetObservedTimeState.CounterEvidenceUnavailable)]
    [InlineData("wrong-session", SessionSetObservedTimeState.CounterEvidenceUnavailable)]
    [InlineData("reset", SessionSetObservedTimeState.CounterEvidenceUnavailable)]
    [InlineData("overflow", SessionSetObservedTimeState.Overflow)]
    public void SumsExactObservedCountersOnly(string scenario, SessionSetObservedTimeState expected)
    {
        var scope = new ServiceUsageScope(Guid.NewGuid(), Guid.NewGuid(), BackendKind.Hotspot, Guid.NewGuid());
        var t = DateTimeOffset.UnixEpoch;
        var end = t.AddHours(2);
        var a = new ServiceSessionIntervalEvidence(scope, Guid.NewGuid(), Guid.NewGuid(), t, t.AddHours(1));
        var b = new ServiceSessionIntervalEvidence(scope, Guid.NewGuid(), Guid.NewGuid(), a.End, end);
        ServiceSessionSetDeclaration? d = new(scope, t, end, Guid.NewGuid(), [a.SessionId, b.SessionId]);
        var ra = Row(a, 4, 14);
        var rb = Row(b, 6, 21);
        ServiceSessionCounterWindow?[] rows = [rb, ra];
        ulong? seconds = expected == SessionSetObservedTimeState.Observed ? 25UL : null;

        switch (scenario)
        {
            case "single": d = d with { SessionIds = [a.SessionId] }; rows = [ra]; seconds = 10; break;
            case "empty": d = d with { SessionIds = [] }; rows = []; seconds = 0; break;
            case "zero": rows = [Row(a, 4, 4), Row(b, 6, 6)]; seconds = 0; break;
            case "maximum": rows = [Row(a, 0, ulong.MaxValue), Row(b, 0, 0)]; seconds = ulong.MaxValue; break;
            case "missing-session": rows = [ra]; break;
            case "no-declaration": d = null; break;
            case "duplicate": rows = [ra, ra]; break;
            case "overlap": rows = [ra, Row(b with { Start = t.AddMinutes(59) }, 6, 21)]; break;
            case "missing-series": rows = [ra, rb with { Samples = null }]; break;
            case "missing-boundary": rows = [ra, rb with { Samples = [rb.Samples![0]] }]; break;
            case "wrong-session": rows = [ra, rb with { Samples = Row(b with { SessionId = a.SessionId }, 6, 21).Samples }]; break;
            case "reset":
                rows = [ra, rb with { Samples = [rb.Samples![0], rb.Samples[1]! with { CounterLifetime = Guid.NewGuid() }] }];
                break;
            case "overflow": rows = [Row(a, 0, ulong.MaxValue), Row(b, 0, 1)]; break;
        }

        var result = ServiceSessionSetObservedTime.Assess(scope, t, end, d, rows);
        Assert.Equal(expected, result.State);
        Assert.Equal(seconds, result.Seconds);
    }

    private static ServiceSessionCounterWindow Row(ServiceSessionIntervalEvidence interval, ulong first, ulong last)
    {
        var lifetime = Guid.NewGuid();
        return new(interval,
        [
            new(interval.Scope, interval.SessionId, lifetime, interval.Start!.Value, first),
            new(interval.Scope, interval.SessionId, lifetime, interval.End!.Value, last)
        ]);
    }
}
