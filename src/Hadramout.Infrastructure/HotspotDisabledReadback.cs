using System.Security.Cryptography;
using System.Text;

namespace Hadramout.Infrastructure;

internal sealed record HotspotDisabledObservation(string RemoteId, bool ReturnedIdMatched);

// Independent read-only qualification on a caller-owned authenticated exclusive
// lab stream. No retry, persistence, password projection or activation. The caller
// must verify the exact durable intent and server scope and close on any error.
// Two matching reads are observations, not an atomic snapshot or proof of authorship.
internal sealed class HotspotDisabledReadback(Stream stream)
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly string[] Fields = [".id", "name", "profile", "server", "disabled", "comment"];
    private int started;

    internal async Task<HotspotDisabledObservation?> ObserveOnceAsync(Guid reservationId,
        string username, string profile, string labServer, string? returnedId, CancellationToken cancellationToken)
    {
        if (reservationId == Guid.Empty)
            throw new ArgumentException("Reservation identity required.", nameof(reservationId));
        HotspotRecords.ValidateName(username, nameof(username));
        HotspotRecords.ValidateName(profile, nameof(profile));
        HotspotRecords.ValidateName(labServer, nameof(labServer));
        if (string.Equals(labServer, "all", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("An explicit isolated Hotspot server is required.", nameof(labServer));
        if (returnedId is not null && !UserManager6Records.IsOpaqueRemoteId(returnedId))
            throw new ArgumentException("Invalid returned Hotspot identity.", nameof(returnedId));
        cancellationToken.ThrowIfCancellationRequested();
        if (!stream.CanRead || !stream.CanWrite)
            throw new ArgumentException("A duplex RouterOS stream is required.");
        if (Interlocked.CompareExchange(ref started, 1, 0) != 0)
            throw new InvalidOperationException("This Hotspot readback cannot be repeated.");

        string marker = "hmk-hotspot-create:" + reservationId.ToString("N");
        var first = await ReadAsync(username, profile, labServer, marker, returnedId, cancellationToken).ConfigureAwait(false);
        var second = await ReadAsync(username, profile, labServer, marker, returnedId, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (first != second) throw Conflict();
        return second;
    }

    private async Task<HotspotDisabledObservation?> ReadAsync(string username, string profile,
        string server, string marker, string? returnedId, CancellationToken cancellationToken)
    {
        await RouterOsWireCodec.WriteSentenceAsync(stream,
            ["/ip/hotspot/user/print"u8.ToArray(),
             "=.proplist=.id,name,profile,server,disabled,comment"u8.ToArray(),
             Utf8.GetBytes("?name=" + username)], cancellationToken).ConfigureAwait(false);
        HotspotDisabledObservation? observation = null;
        // Accept at most one exact row followed by a bare completion.
        // A duplicate, extra field, trap or malformed sentence fails closed.
        for (int i = 0; i < 2; i++)
        {
            byte[][] words = await RouterOsWireCodec.ReadSentenceAsync(stream, cancellationToken).ConfigureAwait(false);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (words.Length == 1 && words[0].AsSpan().SequenceEqual("!done"u8))
                    return observation;
                if (i != 0 || words.Length != Fields.Length + 1 ||
                    !words[0].AsSpan().SequenceEqual("!re"u8)) throw Conflict();
                foreach (byte[] word in words.Skip(1))
                {
                    bool known = false;
                    foreach (string field in Fields)
                        if (word.AsSpan().StartsWith(Encoding.ASCII.GetBytes("=" + field + "=")))
                        {
                            known = true;
                            break;
                        }
                    if (!known) throw Conflict();
                }
                string? id = UserManager6Records.ReadText(words, ".id", 33);
                if (!UserManager6Records.IsOpaqueRemoteId(id) ||
                    (returnedId is not null && id != returnedId) ||
                    UserManager6Records.ReadText(words, "name", 128) != username ||
                    UserManager6Records.ReadText(words, "profile", 128) != profile ||
                    UserManager6Records.ReadText(words, "server", 128) != server ||
                    UserManager6Records.ReadText(words, "disabled", 8) is not ("yes" or "true") ||
                    UserManager6Records.ReadText(words, "comment", 128) != marker)
                    throw Conflict();
                observation = new(id!, returnedId is not null);
            }
            finally
            {
                foreach (byte[] word in words) CryptographicOperations.ZeroMemory(word);
            }
        }
        throw Conflict();
    }

    private static InvalidDataException Conflict() => new("Hotspot disabled creation observation is incomplete or conflicting.");
}
