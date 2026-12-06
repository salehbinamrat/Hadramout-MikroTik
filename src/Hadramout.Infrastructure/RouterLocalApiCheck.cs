using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;

namespace Hadramout.Infrastructure;

// Safe diagnostic categories; never return raw exception messages or endpoint data.
public enum RouterLocalApiFailure
{
    Cancelled, Timeout, InvalidInput, AuthenticationRejected, ConnectionRefused,
    Unreachable, Interrupted, InvalidReply, BusyOrInvalidState, Other
}

// Explicit ordinary API, private IPv4 only, fixed read-only operations.
// No TLS downgrade, DNS, saved target, or mutation authorization.
public static class RouterLocalApiCheck
{
    public static RouterLocalApiFailure ClassifyFailure(Exception error) => error switch
    {
        OperationCanceledException => RouterLocalApiFailure.Cancelled,
        TimeoutException => RouterLocalApiFailure.Timeout,
        ArgumentException => RouterLocalApiFailure.InvalidInput,
        AuthenticationException => RouterLocalApiFailure.AuthenticationRejected,
        SocketException { SocketErrorCode: SocketError.ConnectionRefused } => RouterLocalApiFailure.ConnectionRefused,
        SocketException { SocketErrorCode: SocketError.NetworkUnreachable or SocketError.HostUnreachable or
            SocketError.NetworkDown or SocketError.HostDown } => RouterLocalApiFailure.Unreachable,
        SocketException { SocketErrorCode: SocketError.TimedOut } => RouterLocalApiFailure.Timeout,
        SocketException { SocketErrorCode: SocketError.ConnectionReset or SocketError.ConnectionAborted or
            SocketError.NetworkReset or SocketError.Shutdown } => RouterLocalApiFailure.Interrupted,
        EndOfStreamException => RouterLocalApiFailure.Interrupted,
        InvalidDataException => RouterLocalApiFailure.InvalidReply,
        IOException { InnerException: SocketException socket } => ClassifyFailure(socket),
        IOException => RouterLocalApiFailure.Interrupted,
        InvalidOperationException => RouterLocalApiFailure.BusyOrInvalidState,
        _ => RouterLocalApiFailure.Other
    };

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

    public static Task<RouterConnectionResult> CheckAsync(string host, int port,
        ReadOnlyMemory<byte> username, ReadOnlyMemory<byte> password,
        CancellationToken cancellationToken = default, IProgress<RouterReadPhase>? progress = null) =>
        ReadAsync(host, port, username, password, async (stream, token) =>
        {
            string version = await RouterOsSession.ReadVersionCoreAsync(stream, token).ConfigureAwait(false);
            return new RouterConnectionResult(version,
                RouterOsInventory.ClassifyVersion(version) != RouterOsFamily.Unsupported);
        }, cancellationToken, progress);

    // Explicit ordinary API only; fixed read-only service entry, no saved
    // credentials, generic command execution, TLS downgrade or mutation.
    internal static async Task<PppoeLocalReview?> ReviewPppoeLocalAccountAsync(string host, int port,
        ReadOnlyMemory<byte> username, ReadOnlyMemory<byte> password, string accountName,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        PppoeRecords.ValidateName(accountName, nameof(accountName));
        return await ReadAsync(host, port, username, password,
            (stream, token) => RouterOsSession.ReviewPppoeLocalAccountCoreAsync(stream, accountName, token),
            cancellationToken, null).ConfigureAwait(false);
    }

    internal static async Task<PppoeCreatePreflight> ReviewPppoeCreateAsync(string host, int port,
        ReadOnlyMemory<byte> username, ReadOnlyMemory<byte> password, string accountName, string profileName,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        PppoeRecords.ValidateName(accountName, nameof(accountName));
        PppoeRecords.ValidateName(profileName, nameof(profileName));
        return await ReadAsync(host, port, username, password,
            (stream, token) => RouterOsSession.ReviewPppoeCreateCoreAsync(stream, accountName, profileName, token),
            cancellationToken, null).ConfigureAwait(false);
    }

    internal static async Task<PppoeDisablePreflight> ReviewPppoeDisableAsync(string host, int port,
        ReadOnlyMemory<byte> username, ReadOnlyMemory<byte> password, string accountName, string expectedRemoteId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        PppoeRecords.ValidateName(accountName, nameof(accountName));
        if (!UserManager6Records.IsOpaqueRemoteId(expectedRemoteId))
            throw new ArgumentException("Exact previously observed PPP account identity required.", nameof(expectedRemoteId));
        return await ReadAsync(host, port, username, password,
            (stream, token) => RouterOsSession.ReviewPppoeDisableCoreAsync(stream, accountName, expectedRemoteId, token),
            cancellationToken, null).ConfigureAwait(false);
    }

    // The endpoint is taken only from the immutable local intent; callers
    // cannot supply a different endpoint or a generic command to read back.
    internal static async Task<PppoeDisableReviewObservation> ReadPppoeDisableObservationAsync(
        PppoeDisableIntent intent, ReadOnlyMemory<byte> username, ReadOnlyMemory<byte> password,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(intent);
        cancellationToken.ThrowIfCancellationRequested();
        return await ReadAsync(intent.Host, intent.Port, username, password,
            (stream, token) => RouterOsSession.ReadPppoeDisableObservationCoreAsync(stream, intent, token),
            cancellationToken, null).ConfigureAwait(false);
    }

    // Private fixed-operation dispatcher: one authenticated socket, one shared
    // deadline and admission lease; never reconnect or replay on failure.
    private static async Task<T> ReadAsync<T>(string host, int port,
        ReadOnlyMemory<byte> username, ReadOnlyMemory<byte> password,
        Func<Stream, CancellationToken, Task<T>> read,
        CancellationToken cancellationToken, IProgress<RouterReadPhase>? progress)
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
            T result = await read(stream, deadline.Token).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch (Exception ex) when (deadline.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException("Local RouterOS API read deadline exceeded.", ex);
        }
    }
}
