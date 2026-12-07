using System.Security.Cryptography;
using System.Text;

namespace Hadramout.Infrastructure;

internal sealed record PppoeDisabledObservation(string RemoteId, bool ReturnedIdMatched);

internal sealed record PppoeDisabledQualification(PppoeCreateDispatchClaim Claim,
    PppoeDisabledObservation Account,
    PppoeLocalProfile ObservedProfile);

// Isolated read-only protocol qualification. The caller supplies a separate,
// exclusive authenticated lab stream and the exact retained claim. No automatic
// connection, write, retry, activation or durable receipt here. Observations
// do not establish physical router identity, authorship or effective policy.
internal sealed class PppoeDisabledReadback(Stream stream)
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly string[] Fields = [".id", "name", "profile", "service", "disabled", "comment"];
    private int started;

    internal async Task<PppoeDisabledObservation?> ObserveOnceAsync(PppoeCreateDispatchClaim claim,
        string? returnedId, CancellationToken cancellationToken)
    {
        Begin(claim, returnedId, cancellationToken);
        var first = await ReadAsync(claim, returnedId, cancellationToken).ConfigureAwait(false);
        var second = await ReadAsync(claim, returnedId, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (first != second) throw Conflict();
        return second;
    }

    // Each sample independently checks the account, exact configured profile
    // and absence of visible name-matched PPPoE sessions. Never grants dispatch,
    // activation, or proof of effective policy or an atomic router snapshot.
    internal async Task<PppoeDisabledQualification?> ObserveQualifiedOnceAsync(
        PppoeCreateDispatchClaim claim, string? returnedId, CancellationToken cancellationToken)
    {
        Begin(claim, returnedId, cancellationToken);
        var first = await ReadQualificationAsync(claim, returnedId, cancellationToken).ConfigureAwait(false);
        var second = await ReadQualificationAsync(claim, returnedId, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (first != second) throw Conflict();
        return second;
    }

    private async Task<PppoeDisabledQualification?> ReadQualificationAsync(
        PppoeCreateDispatchClaim claim, string? returnedId, CancellationToken cancellationToken)
    {
        var account = await ReadAsync(claim, returnedId, cancellationToken).ConfigureAwait(false);
        if (account is null) return null;
        var expected = claim.Intent.ExpectedProfile;
        var profile = await RouterOsSession.ReadPppoeProfileRowsAsync(stream, expected.Name,
            cancellationToken).ConfigureAwait(false);
        if (profile is null || profile != expected) throw Conflict();
        var sessions = await RouterOsSession.ReadPppoeActiveSessionsRowsAsync(stream, claim.Intent.Username,
            cancellationToken).ConfigureAwait(false);
        if (sessions.Count != 0) throw Conflict();
        return new(claim, account, profile);
    }

    private void Begin(PppoeCreateDispatchClaim claim, string? returnedId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(claim);
        if (claim.ClaimId == Guid.Empty || claim.Intent.OperationId == Guid.Empty)
            throw new ArgumentException("Exact claim identity required.", nameof(claim));
        PppoeRecords.ValidateName(claim.Intent.Username, nameof(claim));
        PppoeRecords.ValidateName(claim.Intent.ExpectedProfile.Name, nameof(claim));
        if (returnedId is not null && !UserManager6Records.IsOpaqueRemoteId(returnedId))
            throw new ArgumentException("Invalid returned PPPoE identity.", nameof(returnedId));
        cancellationToken.ThrowIfCancellationRequested();
        if (!stream.CanRead || !stream.CanWrite)
            throw new ArgumentException("A duplex RouterOS stream is required.");
        if (Interlocked.CompareExchange(ref started, 1, 0) != 0)
            throw new InvalidOperationException("This PPPoE readback cannot be repeated.");

    }

    private async Task<PppoeDisabledObservation?> ReadAsync(PppoeCreateDispatchClaim claim,
        string? returnedId, CancellationToken cancellationToken)
    {
        await RouterOsWireCodec.WriteSentenceAsync(stream,
            ["/ppp/secret/print"u8.ToArray(),
             "=.proplist=.id,name,profile,service,disabled,comment"u8.ToArray(),
             Utf8.GetBytes("?name=" + claim.Intent.Username)], cancellationToken).ConfigureAwait(false);
        PppoeDisabledObservation? observation = null;
        // Require a bare completion and at most one exact row. Do not filter
        // by service: another service using the same name is a conflict.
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
                    if (!Fields.Any(field => word.AsSpan().StartsWith(Encoding.ASCII.GetBytes("=" + field + "="))))
                        throw Conflict();
                }
                var account = PppoeRecords.ParseAccount(words, claim.Intent.Username);
                if ((returnedId is not null && account.RemoteId != returnedId) ||
                    account.Profile != claim.Intent.ExpectedProfile.Name ||
                    account.Service != "pppoe" || !account.Disabled ||
                    UserManager6Records.ReadText(words, "comment", 128) != PppoeCreateWire.CorrelationMarker(claim))
                    throw Conflict();
                observation = new(account.RemoteId, returnedId is not null);
            }
            finally
            {
                foreach (byte[] word in words) CryptographicOperations.ZeroMemory(word);
            }
        }
        throw Conflict();
    }

    private static InvalidDataException Conflict() =>
        new("PPPoE disabled creation observation is incomplete or conflicting.");
}
