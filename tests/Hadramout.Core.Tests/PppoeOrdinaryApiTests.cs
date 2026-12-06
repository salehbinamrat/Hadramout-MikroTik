using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using Hadramout.Infrastructure;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed class PppoeOrdinaryApiTests
{
    [Theory]
    [InlineData("6.49.23", "success")]
    [InlineData("7.21.1", "success")]
    [InlineData("7.21.1", "absent")]
    [InlineData("7.21.1", "login-rejected")]
    [InlineData("7.21.1", "incomplete")]
    [InlineData("7.21.1", "trap")]
    [InlineData("7.21.1", "cancel")]
    [InlineData("8.0.1", "unsupported")]
    public async Task OrdinaryApiAuthenticatesAndRunsOnlyFixedPppoeReads(string version, string scenario)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        Task peer = Serve();

        Task Send(Stream stream, params string[] words) =>
            RouterOsWireCodec.WriteSentenceAsync(stream,
                words.Select(w => (ReadOnlyMemory<byte>)Encoding.UTF8.GetBytes(w)).ToArray(),
                deadline.Token).AsTask();

        async Task Expect(Stream stream, params string[] words) =>
            Assert.Equal(words, (await RouterOsWireCodec.ReadSentenceAsync(stream, deadline.Token))
                .Select(Encoding.UTF8.GetString));

        async Task Account(Stream stream)
        {
            await Expect(stream, "/ppp/secret/print", "=.proplist=.id,name,profile,service,disabled", "?name=lab-user");
            await Send(stream, "!re", "=.id=*A1", "=name=lab-user", "=profile=lab-plan",
                "=service=pppoe", "=disabled=no");
            await Send(stream, "!done");
        }

        async Task Profile(Stream stream)
        {
            await Expect(stream, "/ppp/profile/print",
                "=.proplist=.id,name,rate-limit,only-one,session-timeout,idle-timeout", "?name=lab-plan");
            await Send(stream, "!re", "=.id=*A2", "=name=lab-plan", "=rate-limit=1M");
            await Send(stream, "!done");
        }

        async Task Serve()
        {
            using var client = await listener.AcceptTcpClientAsync(deadline.Token);
            using var stream = client.GetStream();
            await Expect(stream, "/login", "=name=synthetic-user", "=password=synthetic-password");
            if (scenario == "login-rejected")
                await Send(stream, "!trap");
            else
            {
                await Send(stream, "!done");
                await Expect(stream, "/system/resource/print", "=.proplist=version");
                await Send(stream, "!re", "=version=" + version);
                await Send(stream, "!done");
                if (scenario != "unsupported")
                {
                    if (scenario == "absent")
                    {
                        await Expect(stream, "/ppp/secret/print", "=.proplist=.id,name,profile,service,disabled", "?name=lab-user");
                        await Send(stream, "!done");
                    }
                    else
                    {
                        await Account(stream);
                        await Profile(stream);
                        await Expect(stream, "/ppp/active/print", "=.proplist=.id,name,service,uptime",
                            "?name=lab-user", "?service=pppoe", "?#&");
                        if (scenario == "cancel")
                            cancel.Cancel();
                        else if (scenario == "trap")
                            await Send(stream, "!trap", "=category=1");
                        else
                        {
                            await Send(stream, "!re", "=.id=*A3", "=name=lab-user", "=service=pppoe", "=uptime=1m");
                            if (scenario == "incomplete") return;
                            await Send(stream, "!done");
                            await Profile(stream);
                            await Account(stream);
                        }
                    }
                }
            }
            Assert.Equal(0, await stream.ReadAsync(new byte[1], deadline.Token));
        }

        try
        {
            Task<PppoeLocalReview?> Read() => RouterLocalApiCheck.ReviewPppoeLocalAccountAsync(
                "127.0.0.1", port, "synthetic-user"u8.ToArray(), "synthetic-password"u8.ToArray(),
                "lab-user", cancel.Token);
            if (scenario == "login-rejected") await Assert.ThrowsAsync<AuthenticationException>(Read);
            else if (scenario == "unsupported") await Assert.ThrowsAsync<NotSupportedException>(Read);
            else if (scenario == "cancel") await Assert.ThrowsAnyAsync<OperationCanceledException>(Read);
            else if (scenario == "trap") await Assert.ThrowsAsync<InvalidDataException>(Read);
            else if (scenario == "incomplete")
            {
                var error = await Record.ExceptionAsync(Read);
                Assert.True(error is EndOfStreamException or InvalidDataException, error?.GetType().Name);
            }
            else
            {
                var result = await Read();
                if (scenario == "absent") Assert.Null(result);
                else
                {
                    Assert.NotNull(result);
                    Assert.Equal("*A1", result.Account.RemoteId);
                    Assert.Equal("*A2", result.Profile.RemoteId);
                    Assert.Equal("*A3", Assert.Single(result.VisibleNameMatches).RemoteId);
                }
            }
        }
        finally { await peer; }
        Assert.False(deadline.IsCancellationRequested);
        Assert.False(listener.Pending());
        using var released = RouterOsReadRecovery.AcquireEndpoint("127.0.0.1", port, deadline.Token);
    }

    [Theory]
    [InlineData("8.8.8.8", "lab-user")]
    [InlineData("127.0.0.1", "*A1")]
    public async Task InvalidScopeRejectedBeforeNetwork(string host, string account)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        await Assert.ThrowsAsync<ArgumentException>(() => RouterLocalApiCheck.ReviewPppoeLocalAccountAsync(
            host, port, "synthetic-user"u8.ToArray(), "synthetic-password"u8.ToArray(), account));
        Assert.False(listener.Pending());
    }

    [Theory]
    [InlineData(true, "*A1", "lab-plan")]
    [InlineData(true, "lab-user", "*A1")]
    [InlineData(false, "*A1", "*A1")]
    [InlineData(false, "lab-user", "invalid-id")]
    public async Task PreflightInvalidTargetRejectedBeforeConnecting(bool create, string name, string target)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Task Read() => create
            ? RouterLocalApiCheck.ReviewPppoeCreateAsync("127.0.0.1", port,
                "synthetic-user"u8.ToArray(), "synthetic-password"u8.ToArray(), name, target)
            : RouterLocalApiCheck.ReviewPppoeDisableAsync("127.0.0.1", port,
                "synthetic-user"u8.ToArray(), "synthetic-password"u8.ToArray(), name, target);
        await Assert.ThrowsAnyAsync<ArgumentException>(Read);
        Assert.False(listener.Pending());
    }
}
