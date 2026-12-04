using System.Diagnostics;

namespace Hadramout.Infrastructure;

// Per-operation, in-memory observation. No target, credentials, result payload,
// network actions or persistence. A reconnect signal is not a new socket or login.
public sealed record RouterReadMetrics(long ElapsedMilliseconds,
    int AuthenticatedReadingPhases, int ReconnectSignals);

public sealed class RouterReadObservation(IProgress<RouterReadPhase>? presentation = null)
    : IProgress<RouterReadPhase>
{
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private int readingPhases;
    private int reconnectSignals;

    public void Report(RouterReadPhase value)
    {
        // Count synchronously before forwarding to an asynchronous UI dispatcher.
        if (value == RouterReadPhase.Reading) Interlocked.Increment(ref readingPhases);
        else if (value == RouterReadPhase.Reconnecting) Interlocked.Increment(ref reconnectSignals);
        presentation?.Report(value);
    }

    // Caller takes the final snapshot after its read operation has settled.
    public RouterReadMetrics Snapshot() => new(clock.ElapsedMilliseconds,
        Volatile.Read(ref readingPhases), Volatile.Read(ref reconnectSignals));
}
