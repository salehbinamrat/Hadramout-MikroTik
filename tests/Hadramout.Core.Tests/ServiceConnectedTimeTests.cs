using Hadramout.Core;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed class ServiceConnectedTimeTests
{
    [Theory]
    [InlineData("observed", ServiceConnectedTimeState.Observed)]
    [InlineData("zero", ServiceConnectedTimeState.Observed)]
    [InlineData("large", ServiceConnectedTimeState.Observed)]
    [InlineData("invalid-scope", ServiceConnectedTimeState.InvalidScope)]
    [InlineData("foreign-request", ServiceConnectedTimeState.ScopeMismatch)]
    [InlineData("foreign-router", ServiceConnectedTimeState.ScopeMismatch)]
    [InlineData("foreign-service", ServiceConnectedTimeState.ScopeMismatch)]
    [InlineData("missing-session", ServiceConnectedTimeState.SessionUnverified)]
    [InlineData("new-session", ServiceConnectedTimeState.SessionMismatch)]
    [InlineData("equal-instant", ServiceConnectedTimeState.Unordered)]
    [InlineData("reversed", ServiceConnectedTimeState.Unordered)]
    [InlineData("missing-lifetime", ServiceConnectedTimeState.ContinuityUnverified)]
    [InlineData("empty-lifetime", ServiceConnectedTimeState.ContinuityUnverified)]
    [InlineData("reset", ServiceConnectedTimeState.ContinuityUnverified)]
    [InlineData("missing-before", ServiceConnectedTimeState.CounterUnavailable)]
    [InlineData("missing-after", ServiceConnectedTimeState.CounterUnavailable)]
    [InlineData("decrease", ServiceConnectedTimeState.CounterDecreased)]
    public void ObservesOnlyScopedContinuousSessionTime(string scenario, ServiceConnectedTimeState expected)
    {
        var scope = new ServiceUsageScope(Guid.NewGuid(), Guid.NewGuid(), BackendKind.Hotspot, Guid.NewGuid());
        var initial = new ServiceConnectedTimeSample(scope, Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UnixEpoch, 17);
        var latest = initial with { ObservedAt = initial.ObservedAt.AddMinutes(2), ConnectedSeconds = 23 };
        latest = scenario switch
        {
            "zero" => latest with { ConnectedSeconds = 17 },
            "large" => latest with { ConnectedSeconds = ulong.MaxValue },
            "foreign-router" => latest with { Scope = scope with { RouterId = Guid.NewGuid() } },
            "foreign-service" => latest with { Scope = scope with { Kind = BackendKind.Pppoe } },
            "missing-session" => latest with { SessionId = Guid.Empty },
            "new-session" => latest with { SessionId = Guid.NewGuid() },
            "equal-instant" => latest with { ObservedAt = initial.ObservedAt.ToOffset(TimeSpan.FromHours(3)) },
            "reversed" => latest with { ObservedAt = initial.ObservedAt.AddSeconds(-1) },
            "missing-lifetime" => latest with { CounterLifetime = null },
            "reset" => latest with { CounterLifetime = Guid.NewGuid() },
            "missing-after" => latest with { ConnectedSeconds = null },
            "decrease" => latest with { ConnectedSeconds = 16 },
            _ => latest
        };
        if (scenario == "empty-lifetime")
        {
            initial = initial with { CounterLifetime = Guid.Empty };
            latest = latest with { CounterLifetime = Guid.Empty };
        }
        if (scenario == "missing-before") initial = initial with { ConnectedSeconds = null };
        if (scenario == "invalid-scope") scope = scope with { SubjectId = Guid.Empty };
        if (scenario == "foreign-request") scope = scope with { BackendId = Guid.NewGuid() };
        ulong? seconds = scenario switch
        {
            "observed" => 6UL,
            "zero" => 0UL,
            "large" => ulong.MaxValue - 17,
            _ => null
        };
        var result = ServiceConnectedTimeDelta.Compare(scope, initial, latest);
        Assert.Equal(expected, result.State);
        Assert.Equal(seconds, result.Seconds);
    }
}
