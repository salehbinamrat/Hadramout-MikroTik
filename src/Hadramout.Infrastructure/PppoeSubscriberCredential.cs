using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;

namespace Hadramout.Infrastructure;

// An operation-bound envelope for the laboratory qualification path only.
// This component does not persist a secret, claim a dispatch or open a stream.
[SupportedOSPlatform("windows")]
internal static class PppoeSubscriberCredential
{
    internal static byte[] Protect(Guid generation, PppoeCreateIntent expected, ReadOnlySpan<byte> password)
    {
        var purpose = Purpose(generation, expected);
        if (password.IsEmpty || password.Length > RouterCredentialProtector.MaxSecretLength)
            throw new ArgumentException("An explicit supported PPPoE subscriber password is required.", nameof(password));
        byte[] owned = password.ToArray();
        try
        {
            UserManager6CreateWire.ValidatePassword(owned);
            return RouterCredentialProtector.Protect(expected.OperationId, purpose, owned);
        }
        finally { CryptographicOperations.ZeroMemory(owned); }
    }

    internal static PppoeSubscriberCredentialLease Open(Guid generation, PppoeCreateIntent expected, byte[] envelope)
    {
        var purpose = Purpose(generation, expected);
        ArgumentNullException.ThrowIfNull(envelope);
        if (envelope.Length is < 1 or > RouterCredentialProtector.MaxEnvelopeLength) throw Failure();

        byte[]? clear = null;
        try
        {
            clear = RouterCredentialProtector.Unprotect(expected.OperationId, purpose, envelope);
            if (clear.Length == 0) throw Failure();
            UserManager6CreateWire.ValidatePassword(clear);
            var lease = new PppoeSubscriberCredentialLease(clear);
            clear = null;
            return lease;
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException) { throw Failure(); }
        finally { if (clear is not null) CryptographicOperations.ZeroMemory(clear); }
    }

    private static string Purpose(Guid generation, PppoeCreateIntent expected)
    {
        if (generation == Guid.Empty) throw new ArgumentException("Generation identity required.", nameof(generation));
        ArgumentNullException.ThrowIfNull(expected);
        var target = expected.Target;
        var profile = expected.ExpectedProfile;
        // The array has a fixed order and distinguishes null from empty.
        // Never serialize the password in the authenticated contextual data.
        string?[] fields =
        [
            generation.ToString("D"), target.RouterId.ToString("D"), target.Host,
            target.Port.ToString(CultureInfo.InvariantCulture), expected.Username,
            profile.RemoteId, profile.Name, profile.RateLimitRaw, profile.OnlyOneRaw,
            profile.SessionTimeoutRaw, profile.IdleTimeoutRaw
        ];
        return "pppoe-subscriber-qualification/v1/" + JsonSerializer.Serialize(fields);
    }

    private static CryptographicException Failure() => new("PPPoE subscriber credential is unavailable or invalid.");
}

internal sealed class PppoeSubscriberCredentialLease(byte[] clear) : IDisposable
{
    private byte[]? value = clear;

    internal ReadOnlyMemory<byte> Password =>
        value ?? throw new ObjectDisposedException(nameof(PppoeSubscriberCredentialLease));

    public void Dispose()
    {
        var bytes = Interlocked.Exchange(ref value, null);
        if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
    }
}
