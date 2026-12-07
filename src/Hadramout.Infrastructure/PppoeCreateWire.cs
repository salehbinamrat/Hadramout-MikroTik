using System.Security.Cryptography;
using System.Text;

namespace Hadramout.Infrastructure;

internal enum PppoeCreateWireOutcome { Acknowledged, Indeterminate }
internal sealed record PppoeCreateWireReceipt(PppoeCreateDispatchClaim Claim,
    PppoeCreateWireOutcome Outcome, string? ReturnedId);

// Isolated qualification primitive, not a production dispatcher. The caller
// must own a dedicated authenticated lab stream and a committed durable claim.
// A claim object or a returned ID alone is not proof of a committed claim,
// router identity or completed creation. Close the stream after this exchange.
internal sealed class PppoeCreateWire(Stream stream)
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private int started;

    internal async Task<PppoeCreateWireReceipt> CreateDisabledOnceAsync(
        PppoeCreateDispatchClaim claim, ReadOnlyMemory<byte> subscriberPassword,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(claim);
        if (claim.ClaimId == Guid.Empty || claim.Intent.OperationId == Guid.Empty)
            throw new ArgumentException("Exact claim identity required.", nameof(claim));
        string username = claim.Intent.Username;
        string profile = claim.Intent.ExpectedProfile.Name;
        PppoeRecords.ValidateName(username, nameof(username));
        PppoeRecords.ValidateName(profile, nameof(profile));
        // Password mode only for this qualification slice. No implicit blank secret.
        if (subscriberPassword.IsEmpty)
            throw new ArgumentException("Explicit nonempty subscriber password required.", nameof(subscriberPassword));
        UserManager6CreateWire.ValidatePassword(subscriberPassword.Span);
        cancellationToken.ThrowIfCancellationRequested();
        if (!stream.CanRead || !stream.CanWrite)
            throw new ArgumentException("A duplex RouterOS stream is required.");
        if (Interlocked.CompareExchange(ref started, 1, 0) != 0)
            throw new InvalidOperationException("This PPPoE creation exchange cannot be repeated.");

        byte[] passwordWord = new byte[10 + subscriberPassword.Length];
        try
        {
            "=password="u8.CopyTo(passwordWord);
            subscriberPassword.Span.CopyTo(passwordWord.AsSpan(10));
            await RouterOsWireCodec.WriteSentenceAsync(stream,
                ["/ppp/secret/add"u8.ToArray(), Utf8.GetBytes("=name=" + username),
                 Utf8.GetBytes("=profile=" + profile), "=service=pppoe"u8.ToArray(),
                 passwordWord, "=disabled=yes"u8.ToArray(),
                 Utf8.GetBytes("=comment=" + CorrelationMarker(claim))],
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (UserManagerCreateExchange.IsUncertainTransportFailure(ex))
        {
            return Uncertain(claim);
        }
        finally { CryptographicOperations.ZeroMemory(passwordWord); }

        try
        {
            byte[][] words = await RouterOsWireCodec.ReadSentenceAsync(stream, cancellationToken).ConfigureAwait(false);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var completion = UserManagerCreateExchange.ParseCompletion(words);
                return completion.Acknowledged
                    ? new(claim, PppoeCreateWireOutcome.Acknowledged, completion.ReturnedId)
                    : Uncertain(claim);
            }
            finally
            {
                foreach (byte[] word in words) CryptographicOperations.ZeroMemory(word);
            }
        }
        catch (Exception ex) when (UserManagerCreateExchange.IsUncertainTransportFailure(ex))
        {
            return Uncertain(claim);
        }
    }

    internal static string CorrelationMarker(PppoeCreateDispatchClaim claim) =>
        "hmk-pppoe-create:" + claim.Intent.OperationId.ToString("N") + ":" + claim.ClaimId.ToString("N");

    private static PppoeCreateWireReceipt Uncertain(PppoeCreateDispatchClaim claim) =>
        new(claim, PppoeCreateWireOutcome.Indeterminate, null);
}
