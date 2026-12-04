using System.Net;
using System.Net.Sockets;

namespace Hadramout.Infrastructure;

// Explicit ordinary API, private IPv4 only, read-only version check.
// No TLS downgrade, DNS, saved target, or mutation authorization.
public static class RouterLocalApiCheck
{
    internal static IPAddress ValidateEndpoint(string host, int port)
    {
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        if (!IPAddress.TryParse(host, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork ||
            !string.Equals(host, ip.ToString(), StringComparison.Ordinal))
            throw new ArgumentException("A canonical private IPv4 address is required.", nameof(host));
        byte[] octets = ip.GetAddressBytes();
        if (!(octets[0] == 10 || (octets[0] == 172 && octets[1] is >= 16 and <= 31) ||
            (octets[0] == 192 && octets[1] == 168) || IPAddress.IsLoopback(ip)))
            throw new ArgumentException("Ordinary API is restricted to private IPv4 or local loopback.", nameof(host));
        return ip;
    }

    public static async Task<RouterConnectionResult> CheckAsync(string host, int port,
        ReadOnlyMemory<byte> username, ReadOnlyMemory<byte> password,
        CancellationToken cancellationToken = default, IProgress<RouterReadPhase>? progress = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        IPAddress ip = ValidateEndpoint(host, port);
        if (username.Length is < 1 or > 4096 || password.Length > 4096)
            throw new ArgumentException("RouterOS credential length is invalid.");
        using var admission = RouterOsReadRecovery.AcquireEndpoint(host, port, cancellationToken);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            progress?.Report(RouterReadPhase.Connecting);
            deadline.Token.ThrowIfCancellationRequested();
            using var client = new TcpClient(AddressFamily.InterNetwork);
            await client.ConnectAsync(ip, port, deadline.Token).ConfigureAwait(false);
            client.NoDelay = true;
            using var stream = client.GetStream();
            await RouterOsSession.AuthenticateAsync(stream, username, password, deadline.Token).ConfigureAwait(false);
            progress?.Report(RouterReadPhase.Reading);
            string version = await RouterOsSession.ReadVersionCoreAsync(stream, deadline.Token).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
            return new RouterConnectionResult(version,
                RouterOsInventory.ClassifyVersion(version) != RouterOsFamily.Unsupported);
        }
        catch (Exception ex) when (deadline.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException("Local RouterOS API read deadline exceeded.", ex);
        }
    }
}
