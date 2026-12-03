using System.Runtime.Versioning;

namespace Hadramout.Infrastructure;

// Managed qualification boundary only. The caller still supplies a stream
// authenticated to the exact enrolled isolated lab router and is responsible
// for explicit lab authorization. No live connection factory or production
// dispatcher. Admission is exclusive for cooperating qualification callers.
[SupportedOSPlatform("windows")]
internal sealed class ManagedHotspotQualification(ManagedDatabaseSession session)
{
    internal Task<HotspotQualificationCreateOutcome> CreateOnceAsync(
        Guid expectedGeneration, HotspotCreateIntent expected, string serverName,
        Stream ownedStream, TimeSpan timeout, CancellationToken cancellationToken = default) =>
        RunAsync(expectedGeneration, ownedStream, timeout, cancellationToken,
            (path, stream, token) => new HotspotQualificationCreate(path)
                .CreateOnceAsync(expected, serverName, stream, token));

    internal Task<HotspotReviewOutcome> ReviewOnceAsync(
        Guid expectedGeneration, HotspotReviewScope expected, Stream ownedStream,
        TimeSpan timeout, CancellationToken cancellationToken = default) =>
        RunAsync(expectedGeneration, ownedStream, timeout, cancellationToken,
            (path, stream, token) => new HotspotQualificationReview(path)
                .ReviewOnceAsync(expected, stream, token));

    private async Task<T> RunAsync<T>(Guid expectedGeneration, Stream ownedStream,
        TimeSpan timeout, CancellationToken cancellationToken,
        Func<string, Stream, CancellationToken, Task<T>> operation)
    {
        ArgumentNullException.ThrowIfNull(ownedStream);
        bool transferred = false;
        try
        {
            ArgumentNullException.ThrowIfNull(session);
            if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromMinutes(2))
                throw new ArgumentOutOfRangeException(nameof(timeout));
            cancellationToken.ThrowIfCancellationRequested();
            using var lease = session.AcquireQualificationOperation(expectedGeneration);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(timeout);
            deadline.Token.ThrowIfCancellationRequested();
            // Both qualification primitives own and close the transferred stream.
            // Keep the lease until their cleanup has finished. Cancellation is
            // cooperative; never abandon a running task or interrupt a DB commit.
            transferred = true;
            return await operation(session.DatabasePath, ownedStream, deadline.Token).ConfigureAwait(false);
        }
        finally
        {
            if (!transferred) ownedStream.Dispose();
        }
    }
}
