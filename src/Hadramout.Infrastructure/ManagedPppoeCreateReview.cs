namespace Hadramout.Infrastructure;

// Qualification only. The caller transfers a separately authenticated,
// exclusively owned isolated lab stream; this class does not authenticate it.
// No production connection factory, write command, activation or retry.
internal sealed class ManagedPppoeCreateReview(ManagedDatabaseSession session)
{
    internal async Task<PppoeDisabledQualification?> ReviewAsync(Guid generation,
        PppoeCreateDispatchClaim expected, Stream ownedStream, TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ownedStream);
        IDisposable? lease = null;
        try
        {
            ArgumentNullException.ThrowIfNull(expected);
            if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromMinutes(2))
                throw new ArgumentOutOfRangeException(nameof(timeout));
            cancellationToken.ThrowIfCancellationRequested();
            lease = session.AcquireQualificationOperation(generation);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(timeout);
            var token = deadline.Token;
            var store = new PppoeCreateAcknowledgementStore(session.DatabasePath);
            var before = store.ReadReviewState(expected);
            try
            {
                token.ThrowIfCancellationRequested();
                string version = await RouterOsSession.ReadVersionCoreAsync(ownedStream, token).ConfigureAwait(false);
                if (RouterOsInventory.ClassifyVersion(version) is not (RouterOsFamily.V6 or RouterOsFamily.V7))
                    throw new NotSupportedException("Unsupported RouterOS family for PPPoE qualification.");
                var observed = await new PppoeDisabledReadback(ownedStream)
                    .ObserveQualifiedOnceAsync(expected, before?.Acknowledgement?.ReturnedId, token)
                    .ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                // Reject even a bare acknowledgement appearing during the read.
                // A positive result rechecks the same state in its write transaction.
                if (observed is not null)
                    return store.RecordObservationIfUnchanged(observed, before, token);
                if (store.ReadReviewState(expected) != before)
                    throw new InvalidOperationException("PPPoE evidence changed during review.");
                token.ThrowIfCancellationRequested();
                return null;
            }
            catch (OperationCanceledException ex) when (deadline.IsCancellationRequested &&
                !cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("PPPoE qualification deadline exceeded.", ex);
            }
        }
        finally
        {
            try { ownedStream.Dispose(); }
            finally { lease?.Dispose(); }
        }
    }
}
