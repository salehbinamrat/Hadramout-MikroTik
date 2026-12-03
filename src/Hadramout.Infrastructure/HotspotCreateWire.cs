using System.Security.Cryptography;
using System.Text;

namespace Hadramout.Infrastructure;

internal enum HotspotCreateWireOutcome { Acknowledged, Indeterminate }
internal sealed record HotspotCreateWireReceipt(HotspotCreateWireOutcome Outcome, string? ReturnedId);

// Isolated qualification primitive only. Caller must provide an exclusively
// owned authenticated lab stream, committed durable claim and explicit lab
// server. This does not verify any of those prerequisites or authorize a write.
// No production dispatcher, enable, retry or subsequent command. Close the
// stream after uncertainty; a receipt is not independent creation evidence.
internal sealed class HotspotCreateWire(Stream stream)
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private int started;

    internal async Task<HotspotCreateWireReceipt> CreateDisabledOnceAsync(Guid reservationId,
        string username, string profile, string labServer, HotspotVoucherCredentialLease credential,
        CancellationToken cancellationToken)
    {
        if (reservationId == Guid.Empty)
            throw new ArgumentException("Reservation identity required.", nameof(reservationId));
        HotspotRecords.ValidateName(username, nameof(username));
        HotspotRecords.ValidateName(profile, nameof(profile));
        HotspotRecords.ValidateName(labServer, nameof(labServer));
        if (string.Equals(labServer, "all", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("An explicit isolated Hotspot server is required.", nameof(labServer));
        ArgumentNullException.ThrowIfNull(credential);
        var password = credential.Password;
        if (!credential.UsernameOnly && password.IsEmpty)
            throw new ArgumentException("Nonempty password required for password mode.", nameof(credential));
        UserManager6CreateWire.ValidatePassword(password.Span);
        cancellationToken.ThrowIfCancellationRequested();
        if (!stream.CanRead || !stream.CanWrite)
            throw new ArgumentException("A duplex RouterOS stream is required.");
        if (Interlocked.CompareExchange(ref started, 1, 0) != 0)
            throw new InvalidOperationException("This Hotspot creation exchange cannot be repeated.");

        byte[] passwordWord = new byte[10 + password.Length];
        try
        {
            "=password="u8.CopyTo(passwordWord);
            password.Span.CopyTo(passwordWord.AsSpan(10));
            await RouterOsWireCodec.WriteSentenceAsync(stream,
                ["/ip/hotspot/user/add"u8.ToArray(), Utf8.GetBytes("=name=" + username),
                 Utf8.GetBytes("=profile=" + profile), Utf8.GetBytes("=server=" + labServer),
                 passwordWord, "=disabled=yes"u8.ToArray(),
                 Utf8.GetBytes("=comment=hmk-hotspot-create:" + reservationId.ToString("N"))],
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (UserManagerCreateExchange.IsUncertainTransportFailure(ex))
        {
            return Uncertain();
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
                    ? new(HotspotCreateWireOutcome.Acknowledged, completion.ReturnedId)
                    : Uncertain();
            }
            finally
            {
                foreach (byte[] word in words) CryptographicOperations.ZeroMemory(word);
            }
        }
        catch (Exception ex) when (UserManagerCreateExchange.IsUncertainTransportFailure(ex))
        {
            return Uncertain();
        }
    }

    private static HotspotCreateWireReceipt Uncertain() => new(HotspotCreateWireOutcome.Indeterminate, null);
}
