using System.Security.Cryptography.X509Certificates;

namespace Hadramout.Infrastructure;

// Narrow read-only desktop entry point; no session, mutation, trust discovery or persistence.
// Caller owns the buffers and must keep them stable until the awaited operation ends.
// Transient presentation evidence only; no active session or authorization is implied.
public enum RouterReadPhase { Connecting, Reading, Reconnecting }

public sealed record RouterConnectionResult(string Version, bool SupportedFamily);

public static class RouterConnectionCheck
{
    public static async Task<RouterConnectionResult> CheckAsync(string host, int port,
        string certificateName, string leafSha256, ReadOnlyMemory<byte> trustedRootDer,
        ReadOnlyMemory<byte> username, ReadOnlyMemory<byte> password,
        CancellationToken cancellationToken = default, IProgress<RouterReadPhase>? progress = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        host = RouterOsReadAdmission.NormalizeHost(host);
        certificateName = RouterOsReadAdmission.NormalizeHost(certificateName);
        if (host.Length is < 1 or > 253 || certificateName.Length is < 1 or > 253)
            throw new ArgumentException("Invalid endpoint or certificate name length.");
        byte[] pin = RouterOsTlsTransport.ParseLeafPin(leafSha256);
        if (pin.All(value => value == 0))
            throw new ArgumentException("A nonzero independently verified fingerprint is required.", nameof(leafSha256));
        if (trustedRootDer.Length is < 1 or > 65536)
            throw new ArgumentException("Explicit private CA DER required.", nameof(trustedRootDer));
        using (var root = X509CertificateLoader.LoadCertificate(trustedRootDer.Span))
        {
            if (!root.RawData.AsSpan().SequenceEqual(trustedRootDer.Span) ||
                !root.Extensions.OfType<X509BasicConstraintsExtension>().Any(x => x.CertificateAuthority))
                throw new ArgumentException("An exact DER CA certificate is required.", nameof(trustedRootDer));
        }
        if (username.Length is < 1 or > 4096 || password.Length > 4096)
            throw new ArgumentException("RouterOS credential length is invalid.");

        string version = await RouterOsReadRecovery.ReadPinnedVersionAsync(host, certificateName,
            Convert.ToHexString(pin), username, password, port, trustedRootDer, cancellationToken, progress)
            .ConfigureAwait(false);
        return new RouterConnectionResult(version,
            RouterOsInventory.ClassifyVersion(version) != RouterOsFamily.Unsupported);
    }
}
