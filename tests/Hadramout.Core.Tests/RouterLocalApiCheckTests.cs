using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using Hadramout.Infrastructure;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed class RouterLocalApiCheckTests
{
    [Theory]
    [InlineData("192.168.220.1")]
    [InlineData("10.1.2.3")]
    [InlineData("172.31.0.1")]
    [InlineData("127.0.0.1")]
    public void AllowsPrivateLiteral(string host) =>
        Assert.Equal(host, RouterLocalApiCheck.ValidateEndpoint(host, 8728).ToString());

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("172.32.0.1")]
    [InlineData("router.example")]
    [InlineData("::ffff:192.168.1.1")]
    [InlineData("192.168.001.1")]
    [InlineData("0.0.0.0")]
    public async Task RejectsNonPrivateOrAmbiguousBeforeNetwork(string host) =>
        await Assert.ThrowsAsync<ArgumentException>(() => RouterLocalApiCheck.CheckAsync(host, 8728,
            "synthetic-user"u8.ToArray(), "synthetic-password"u8.ToArray()));

    [Theory]
    [InlineData("6.49.23 (stable)", true)]
    [InlineData("7.21.1 (stable)", true)]
    [InlineData("8.0.1", false)]
    public async Task PlainReadSendsOnlyLoginAndVersion(string version, bool supported)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task peer = Serve();
        async Task Serve()
        {
            using var client = await listener.AcceptTcpClientAsync(deadline.Token);
            using var stream = client.GetStream();
            await VerifyLogin(stream, deadline.Token);
            await RouterOsWireCodec.WriteSentenceAsync(stream, ["!done"u8.ToArray()], deadline.Token);
            Assert.Equal(new[] { "/system/resource/print", "=.proplist=version" },
                (await RouterOsWireCodec.ReadSentenceAsync(stream, deadline.Token)).Select(x => Encoding.ASCII.GetString(x)));
            await RouterOsWireCodec.WriteSentenceAsync(stream,
                ["!re"u8.ToArray(), Encoding.ASCII.GetBytes("=version=" + version)], deadline.Token);
            await RouterOsWireCodec.WriteSentenceAsync(stream, ["!done"u8.ToArray()], deadline.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], deadline.Token));
        }
        try
        {
            var result = await RouterLocalApiCheck.CheckAsync("127.0.0.1", port,
                "synthetic-user"u8.ToArray(), "synthetic-password"u8.ToArray(), deadline.Token);
            Assert.Equal(version, result.Version);
            Assert.Equal(supported, result.SupportedFamily);
        }
        finally { await peer; }
        Assert.False(listener.Pending());
    }

    [Fact]
    public async Task RejectedLoginNeverReadsOrRetries()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task peer = Serve();
        async Task Serve()
        {
            using var client = await listener.AcceptTcpClientAsync(deadline.Token);
            using var stream = client.GetStream();
            await VerifyLogin(stream, deadline.Token);
            await RouterOsWireCodec.WriteSentenceAsync(stream, ["!trap"u8.ToArray()], deadline.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], deadline.Token));
        }
        try
        {
            await Assert.ThrowsAsync<AuthenticationException>(() => RouterLocalApiCheck.CheckAsync(
                "127.0.0.1", port, "synthetic-user"u8.ToArray(), "synthetic-password"u8.ToArray(), deadline.Token));
        }
        finally { await peer; }
        Assert.False(listener.Pending());
    }

    [Fact]
    public async Task CancelledBeforeConnectNeverOpensSocket()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RouterLocalApiCheck.CheckAsync(
            "127.0.0.1", port, "synthetic-user"u8.ToArray(), "synthetic-password"u8.ToArray(), cancelled.Token));
        Assert.False(listener.Pending());
    }

    [Fact]
    public async Task IncompleteVersionNeverReturnsPartialResultOrRetries()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task peer = Serve();
        async Task Serve()
        {
            using var client = await listener.AcceptTcpClientAsync(deadline.Token);
            using var stream = client.GetStream();
            await VerifyVersionRequest(stream, deadline.Token);
            await RouterOsWireCodec.WriteSentenceAsync(stream,
                ["!re"u8.ToArray(), "=version=6.49.23"u8.ToArray()], deadline.Token);
            // Close before !done: a row alone is not a completed observation.
        }
        try
        {
            var error = await Record.ExceptionAsync(() => RouterLocalApiCheck.CheckAsync("127.0.0.1", port,
                "synthetic-user"u8.ToArray(), "synthetic-password"u8.ToArray(), deadline.Token));
            Assert.True(error is EndOfStreamException or InvalidDataException, error?.GetType().Name);
        }
        finally { await peer; }
        Assert.False(listener.Pending());
    }

    [Fact]
    public async Task CancelDuringVersionReadReleasesEndpointForExplicitNewCheck()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        Task peer = Serve();
        async Task Serve()
        {
            using var client = await listener.AcceptTcpClientAsync(deadline.Token);
            using var stream = client.GetStream();
            await VerifyVersionRequest(stream, deadline.Token);
            // Cancel once the full version request has arrived, without sending a reply.
            cancelled.Cancel();
            Assert.Equal(0, await stream.ReadAsync(new byte[1], deadline.Token));
        }
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RouterLocalApiCheck.CheckAsync(
                "127.0.0.1", port, "synthetic-user"u8.ToArray(), "synthetic-password"u8.ToArray(), cancelled.Token));
        }
        finally { await peer; }
        Assert.False(deadline.IsCancellationRequested);
        Assert.False(listener.Pending());

        Task nextPeer = ServeNext();
        async Task ServeNext()
        {
            using var client = await listener.AcceptTcpClientAsync(deadline.Token);
            using var stream = client.GetStream();
            await VerifyVersionRequest(stream, deadline.Token);
            await RouterOsWireCodec.WriteSentenceAsync(stream,
                ["!re"u8.ToArray(), "=version=7.21.1"u8.ToArray()], deadline.Token);
            await RouterOsWireCodec.WriteSentenceAsync(stream, ["!done"u8.ToArray()], deadline.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], deadline.Token));
        }
        try
        {
            var result = await RouterLocalApiCheck.CheckAsync("127.0.0.1", port,
                "synthetic-user"u8.ToArray(), "synthetic-password"u8.ToArray(), deadline.Token);
            Assert.Equal("7.21.1", result.Version);
        }
        finally { await nextPeer; }
        Assert.False(listener.Pending());
    }

    [Fact]
    public async Task ActiveOrdinaryReadRejectsConcurrentOrdinaryAndTlsReadsOnSameEndpoint()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var requestReceived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowReply = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task peer = Serve();
        async Task Serve()
        {
            using var client = await listener.AcceptTcpClientAsync(deadline.Token);
            using var stream = client.GetStream();
            await VerifyVersionRequest(stream, deadline.Token);
            requestReceived.SetResult(true);
            await allowReply.Task.WaitAsync(deadline.Token);
            await RouterOsWireCodec.WriteSentenceAsync(stream,
                ["!re"u8.ToArray(), "=version=6.49.23"u8.ToArray()], deadline.Token);
            await RouterOsWireCodec.WriteSentenceAsync(stream, ["!done"u8.ToArray()], deadline.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], deadline.Token));
        }

        Task<RouterConnectionResult> first = RouterLocalApiCheck.CheckAsync("127.0.0.1", port,
            "synthetic-user"u8.ToArray(), "synthetic-password"u8.ToArray(), deadline.Token);
        try
        {
            await requestReceived.Task.WaitAsync(deadline.Token);
            var ordinary = await Assert.ThrowsAsync<RouterOsReadBusyException>(() =>
                RouterLocalApiCheck.CheckAsync("127.0.0.1", port,
                    "synthetic-user"u8.ToArray(), "synthetic-password"u8.ToArray(), deadline.Token));
            Assert.Equal(RouterOsReadBusyReason.EndpointBusy, ordinary.Reason);
            Assert.Equal(RouterLocalApiFailure.BusyOrInvalidState, RouterLocalApiCheck.ClassifyFailure(ordinary));

            var tls = await Assert.ThrowsAsync<RouterOsReadBusyException>(() =>
                RouterOsReadRecovery.ReadVersionAsync("127.0.0.1", "localhost",
                    "synthetic-user"u8.ToArray(), "synthetic-password"u8.ToArray(), port,
                    cancellationToken: deadline.Token));
            Assert.Equal(RouterOsReadBusyReason.EndpointBusy, tls.Reason);
            Assert.False(listener.Pending());
            Assert.False(first.IsCompleted);
        }
        finally
        {
            allowReply.TrySetResult(true);
            await Task.WhenAll(first, peer);
        }

        Assert.Equal("6.49.23", (await first).Version);
        Assert.False(listener.Pending());
        // A new lease can be acquired after the completed operation, without
        // queueing or a second socket being opened by either rejected caller.
        using var released = RouterOsReadRecovery.AcquireEndpoint("127.0.0.1", port, deadline.Token);
    }

    [Theory]
    [InlineData(SocketError.ConnectionRefused, RouterLocalApiFailure.ConnectionRefused)]
    [InlineData(SocketError.NetworkUnreachable, RouterLocalApiFailure.Unreachable)]
    [InlineData(SocketError.HostUnreachable, RouterLocalApiFailure.Unreachable)]
    [InlineData(SocketError.TimedOut, RouterLocalApiFailure.Timeout)]
    [InlineData(SocketError.ConnectionReset, RouterLocalApiFailure.Interrupted)]
    [InlineData(SocketError.ConnectionAborted, RouterLocalApiFailure.Interrupted)]
    [InlineData(SocketError.AccessDenied, RouterLocalApiFailure.Other)]
    public void ClassifiesSocketFailuresIncludingWrappedErrors(SocketError code, RouterLocalApiFailure expected)
    {
        var error = new SocketException((int)code);
        Assert.Equal(expected, RouterLocalApiCheck.ClassifyFailure(error));
        Assert.Equal(expected, RouterLocalApiCheck.ClassifyFailure(new IOException("synthetic", error)));
    }

    [Fact]
    public void ClassifiesNonSocketFailuresWithoutUsingMessage()
    {
        Assert.Equal(RouterLocalApiFailure.Cancelled, RouterLocalApiCheck.ClassifyFailure(new OperationCanceledException()));
        Assert.Equal(RouterLocalApiFailure.Timeout, RouterLocalApiCheck.ClassifyFailure(new TimeoutException()));
        Assert.Equal(RouterLocalApiFailure.InvalidInput, RouterLocalApiCheck.ClassifyFailure(new ArgumentException()));
        Assert.Equal(RouterLocalApiFailure.AuthenticationRejected, RouterLocalApiCheck.ClassifyFailure(new AuthenticationException()));
        Assert.Equal(RouterLocalApiFailure.Interrupted, RouterLocalApiCheck.ClassifyFailure(new EndOfStreamException()));
        Assert.Equal(RouterLocalApiFailure.InvalidReply, RouterLocalApiCheck.ClassifyFailure(new InvalidDataException()));
        Assert.Equal(RouterLocalApiFailure.Interrupted, RouterLocalApiCheck.ClassifyFailure(new IOException()));
        Assert.Equal(RouterLocalApiFailure.BusyOrInvalidState, RouterLocalApiCheck.ClassifyFailure(new InvalidOperationException()));
        Assert.Equal(RouterLocalApiFailure.Other, RouterLocalApiCheck.ClassifyFailure(new Exception("synthetic secret")));
    }

    private static async Task VerifyVersionRequest(Stream stream, CancellationToken token)
    {
        await VerifyLogin(stream, token);
        await RouterOsWireCodec.WriteSentenceAsync(stream, ["!done"u8.ToArray()], token);
        Assert.Equal(new[] { "/system/resource/print", "=.proplist=version" },
            (await RouterOsWireCodec.ReadSentenceAsync(stream, token)).Select(x => Encoding.ASCII.GetString(x)));
    }

    private static async Task VerifyLogin(Stream stream, CancellationToken token) =>
        Assert.Equal(new[] { "/login", "=name=synthetic-user", "=password=synthetic-password" },
            (await RouterOsWireCodec.ReadSentenceAsync(stream, token)).Select(x => Encoding.ASCII.GetString(x)));
}
