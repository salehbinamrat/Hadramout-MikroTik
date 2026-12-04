using Hadramout.Infrastructure;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed class RouterReadObservationTests
{
    private sealed class Observer(Action<RouterReadPhase> report) : IProgress<RouterReadPhase>
    {
        public void Report(RouterReadPhase value) => report(value);
    }

    [Fact]
    public void NewObservationHasNoReadingOrReconnectSignals()
    {
        var observation = new RouterReadObservation();
        var metrics = observation.Snapshot();
        Assert.Equal(0, metrics.AuthenticatedReadingPhases);
        Assert.Equal(0, metrics.ReconnectSignals);
        Assert.True(metrics.ElapsedMilliseconds >= 0);
    }

    [Fact]
    public void CancelledBeforeReplacementDoesNotCountAnotherAuthenticatedReading()
    {
        var observation = new RouterReadObservation();
        observation.Report(RouterReadPhase.Connecting);
        observation.Report(RouterReadPhase.Reading);
        observation.Report(RouterReadPhase.Reconnecting);
        var metrics = observation.Snapshot();
        Assert.Equal(1, metrics.AuthenticatedReadingPhases);
        Assert.Equal(1, metrics.ReconnectSignals);
        Assert.True(observation.Snapshot().ElapsedMilliseconds >= metrics.ElapsedMilliseconds);
    }

    [Fact]
    public void CountsSynchronouslyBeforeForwardingAndDoesNotShareStateAcrossOperations()
    {
        var seen = new List<RouterReadPhase>();
        RouterReadObservation? observation = null;
        observation = new RouterReadObservation(new Observer(phase =>
        {
            seen.Add(phase);
            Assert.Equal(seen.Count(x => x == RouterReadPhase.Reading),
                observation!.Snapshot().AuthenticatedReadingPhases);
            Assert.Equal(seen.Count(x => x == RouterReadPhase.Reconnecting),
                observation!.Snapshot().ReconnectSignals);
        }));
        RouterReadPhase[] phases = [RouterReadPhase.Connecting, RouterReadPhase.Reading,
            RouterReadPhase.Reconnecting, RouterReadPhase.Reading];
        foreach (var phase in phases) observation.Report(phase);
        Assert.Equal(phases, seen);
        var metrics = observation.Snapshot();
        Assert.Equal(2, metrics.AuthenticatedReadingPhases);
        Assert.Equal(1, metrics.ReconnectSignals);
        Assert.Equal(0, new RouterReadObservation().Snapshot().ReconnectSignals);
    }
}
