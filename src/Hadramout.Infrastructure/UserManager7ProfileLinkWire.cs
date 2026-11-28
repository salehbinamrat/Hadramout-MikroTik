using System.Security.Cryptography;
using System.Text;

namespace Hadramout.Infrastructure;

internal enum UserManager7ProfileLinkWireOutcome { Acknowledged, Indeterminate }
internal sealed record UserManager7ProfileLinkWireReceipt(UserManager7ProfileLinkWireOutcome Outcome, string? ReturnedId);

// Qualification-only fixed assignment exchange. The caller supplies a committed
// durable claim, fresh same-session review, authenticated pinned v7 stream and
// exclusive ownership. No production dispatcher, retry, activation or enable.
// The caller must close the stream on uncertainty or an exception.
internal sealed class UserManager7ProfileLinkWire(Stream stream)
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private int started;

    internal async Task<UserManager7ProfileLinkWireReceipt> LinkOnceAsync(
        UserManager7ProfileLinkReview review, UserManager7ProfileLinkClaim claim,
        CancellationToken cancellationToken)
    {
        UserManager7ProfileLinkJournal.ValidateReview(review);
        ArgumentNullException.ThrowIfNull(claim);
        if (claim.State != UserManager7ProfileLinkClaimState.DispatchStarted ||
            claim.AccountRemoteId != review.Scope.RemoteId ||
            claim.ProfileRemoteId != review.Evidence.Profile!.RemoteId ||
            claim.GroupRemoteId != review.Evidence.Group!.RemoteId)
            throw new ArgumentException("Matching retained UM7 profile link claim required.", nameof(claim));
        cancellationToken.ThrowIfCancellationRequested();
        if (!stream.CanRead || !stream.CanWrite)
            throw new ArgumentException("A duplex RouterOS stream is required.");
        if (Interlocked.CompareExchange(ref started, 1, 0) != 0)
            throw new InvalidOperationException("This profile link exchange cannot be repeated.");

        try
        {
            await RouterOsWireCodec.WriteSentenceAsync(stream,
                ["/user-manager/user-profile/add"u8.ToArray(),
                    Utf8.GetBytes("=user=" + review.Scope.Intent.Username),
                    Utf8.GetBytes("=profile=" + review.Scope.Intent.ProfileName)],
                cancellationToken).ConfigureAwait(false);
            byte[][] words = await RouterOsWireCodec.ReadSentenceAsync(stream, cancellationToken).ConfigureAwait(false);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var completion = UserManagerCreateExchange.ParseCompletion(words);
                return new(completion.Acknowledged ? UserManager7ProfileLinkWireOutcome.Acknowledged :
                    UserManager7ProfileLinkWireOutcome.Indeterminate, completion.ReturnedId);
            }
            finally
            {
                foreach (byte[] word in words) CryptographicOperations.ZeroMemory(word);
            }
        }
        catch (Exception error) when (UserManagerCreateExchange.IsUncertainTransportFailure(error))
        {
            return new(UserManager7ProfileLinkWireOutcome.Indeterminate, null);
        }
    }
}
