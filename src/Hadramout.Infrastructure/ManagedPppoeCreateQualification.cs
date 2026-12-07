using System.Security.Cryptography;

namespace Hadramout.Infrastructure;

// Isolated qualification only. Caller supplies an exclusive authenticated lab
// stream, independently verified against the intended endpoint. This entry
// does not authenticate a stream, authorize production access or enable users.
internal sealed class ManagedPppoeCreateQualification(ManagedDatabaseSession session)
{
    internal async Task<PppoeCreateWireReceipt> CreateAsync(Guid generation,
        PppoeCreateIntent expected, Guid claimId, ReadOnlyMemory<byte> subscriberPassword,
        Stream ownedStream, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ownedStream);
        IDisposable? lease = null;
        byte[]? secret = null;
        try
        {
            ArgumentNullException.ThrowIfNull(expected);
            if (claimId == Guid.Empty) throw new ArgumentException("Claim identity required.", nameof(claimId));
            if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromMinutes(2))
                throw new ArgumentOutOfRangeException(nameof(timeout));
            if (subscriberPassword.IsEmpty)
                throw new ArgumentException("Explicit nonempty subscriber password required.", nameof(subscriberPassword));
            UserManager6CreateWire.ValidatePassword(subscriberPassword.Span);
            cancellationToken.ThrowIfCancellationRequested();
            if (!ownedStream.CanRead || !ownedStream.CanWrite)
                throw new ArgumentException("A duplex RouterOS stream is required.");
            lease = session.AcquireQualificationOperation(generation);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(timeout);
            var token = deadline.Token;
            var intents = new PppoeCreateIntentStore(session.DatabasePath);
            var claims = new PppoeCreateClaimStore(session.DatabasePath);
            if (intents.Read(expected.OperationId) != expected || claims.Read(expected.OperationId) is not null)
                throw Conflict();
            secret = subscriberPassword.ToArray();
            UserManager6CreateWire.ValidatePassword(secret);
            PppoeCreateDispatchClaim? committed = null;
            try
            {
                token.ThrowIfCancellationRequested();
                var observation = await RouterOsSession.ReviewPppoeCreateCoreAsync(ownedStream,
                    expected.Username, expected.ExpectedProfile.Name, token).ConfigureAwait(false);
                var fresh = PppoeCreateIntent.Prepare(expected.OperationId, expected.Target, expected.Username,
                    expected.ExpectedProfile.Name, observation with { ObservedTarget = expected.Target });
                if (fresh != expected) throw Conflict();
                token.ThrowIfCancellationRequested();
                // The immediate transaction independently checks retained scope
                // and history. No database transaction spans network I/O.
                committed = claims.Claim(fresh, claimId, token);
                // Never rearm a committed claim, even if no command bytes leave.
                if (token.IsCancellationRequested)
                    return new(committed, PppoeCreateWireOutcome.Indeterminate, null);
                var receipt = await new PppoeCreateWire(ownedStream)
                    .CreateDisabledOnceAsync(committed, secret, token).ConfigureAwait(false);
                if (receipt.Outcome == PppoeCreateWireOutcome.Indeterminate)
                    return receipt;
                return new PppoeCreateAcknowledgementStore(session.DatabasePath).Record(receipt, token);
            }
            catch (OperationCanceledException) when (committed is not null)
            {
                return new(committed, PppoeCreateWireOutcome.Indeterminate, null);
            }
            catch (OperationCanceledException ex) when (deadline.IsCancellationRequested &&
                !cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("PPPoE creation preflight deadline exceeded.", ex);
            }
            // A failed evidence write propagates; the irreversible claim remains
            // consumed. A separate readback can recover, never dispatch again.
        }
        finally
        {
            try
            {
                if (secret is not null) CryptographicOperations.ZeroMemory(secret);
                ownedStream.Dispose();
            }
            finally { lease?.Dispose(); }
        }
    }

    private static InvalidOperationException Conflict() =>
        new("Exact prepared, unclaimed PPPoE creation required; explicit review required.");
}
