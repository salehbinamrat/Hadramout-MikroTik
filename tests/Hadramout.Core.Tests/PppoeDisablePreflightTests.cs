using System.Net;
using System.Net.Sockets;
using System.Text;
using Hadramout.Infrastructure;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed class PppoeDisablePreflightTests
{
    [Theory]
    [InlineData("6.49.23", "clear", false)]
    [InlineData("6.49.23", "clear", true)]
    [InlineData("7.21.1", "clear", false)]
    [InlineData("7.21.1", "clear", true)]
    [InlineData("7.21.1", "absent", false)]
    [InlineData("7.21.1", "absent", true)]
    [InlineData("7.21.1", "wrong-id", false)]
    [InlineData("7.21.1", "wrong-id", true)]
    [InlineData("7.21.1", "any-service", false)]
    [InlineData("7.21.1", "any-service", true)]
    [InlineData("7.21.1", "other-service", false)]
    [InlineData("7.21.1", "other-service", true)]
    [InlineData("7.21.1", "disabled", false)]
    [InlineData("7.21.1", "disabled", true)]
    [InlineData("7.21.1", "early-session", false)]
    [InlineData("7.21.1", "early-session", true)]
    [InlineData("7.21.1", "late-session", false)]
    [InlineData("7.21.1", "late-session", true)]
    [InlineData("7.21.1", "recreated", false)]
    [InlineData("7.21.1", "recreated", true)]
    [InlineData("7.21.1", "disappears", false)]
    [InlineData("7.21.1", "disappears", true)]
    [InlineData("7.21.1", "service-drift", false)]
    [InlineData("7.21.1", "service-drift", true)]
    [InlineData("7.21.1", "profile-drift", false)]
    [InlineData("7.21.1", "profile-drift", true)]
    [InlineData("7.21.1", "disabled-drift", false)]
    [InlineData("7.21.1", "disabled-drift", true)]
    [InlineData("7.21.1", "session-trap", false)]
    [InlineData("7.21.1", "session-trap", true)]
    [InlineData("8.0.1", "unsupported", false)]
    [InlineData("8.0.1", "unsupported", true)]
    public async Task DisablePreflightRefusesDriftAndCrossServiceScope(string version, string scenario, bool ordinaryApi)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task peer = Serve();

        Task Send(Stream stream, params string[] words) =>
            RouterOsWireCodec.WriteSentenceAsync(stream,
                words.Select(w => (ReadOnlyMemory<byte>)Encoding.UTF8.GetBytes(w)).ToArray(),
                deadline.Token).AsTask();

        async Task Expect(Stream stream, params string[] words) =>
            Assert.Equal(words, (await RouterOsWireCodec.ReadSentenceAsync(stream, deadline.Token))
                .Select(Encoding.UTF8.GetString));

        async Task Account(Stream stream, bool second)
        {
            await Expect(stream, "/ppp/secret/print", "=.proplist=.id,name,profile,service,disabled", "?name=lab-user");
            if (scenario != "absent" && !(second && scenario == "disappears"))
                await Send(stream, "!re",
                    scenario == "wrong-id" || (second && scenario == "recreated") ? "=.id=*B1" : "=.id=*A1",
                    "=name=lab-user", second && scenario == "profile-drift" ? "=profile=other-plan" : "=profile=lab-plan",
                    scenario == "any-service" || (second && scenario == "service-drift") ? "=service=any" :
                        scenario == "other-service" ? "=service=sstp" : "=service=pppoe",
                    scenario == "disabled" || (second && scenario == "disabled-drift") ? "=disabled=yes" : "=disabled=no");
            await Send(stream, "!done");
        }

        async Task Sessions(Stream stream, bool second)
        {
            await Expect(stream, "/ppp/active/print", "=.proplist=.id,name,service,uptime",
                "?name=lab-user", "?service=pppoe", "?#&");
            if ((!second && scenario == "early-session") || (second && scenario == "late-session"))
                await Send(stream, "!re", "=.id=*A3", "=name=lab-user", "=service=pppoe", "=uptime=1m");
            if (scenario == "session-trap") await Send(stream, "!trap", "=category=1");
            else await Send(stream, "!done");
        }

        async Task Serve()
        {
            using var client = await listener.AcceptTcpClientAsync(deadline.Token);
            using var stream = client.GetStream();
            if (ordinaryApi)
            {
                await Expect(stream, "/login", "=name=synthetic-user", "=password=synthetic-password");
                await Send(stream, "!done");
            }
            await Expect(stream, "/system/resource/print", "=.proplist=version");
            await Send(stream, "!re", "=version=" + version);
            await Send(stream, "!done");
            if (scenario != "unsupported")
            {
                await Account(stream, false);
                if (scenario is not ("absent" or "wrong-id" or "any-service" or "other-service" or "disabled"))
                {
                    await Sessions(stream, false);
                    if (scenario is not ("early-session" or "session-trap"))
                    {
                        await Account(stream, true);
                        if (scenario is not ("recreated" or "disappears" or "service-drift" or "profile-drift" or "disabled-drift"))
                            await Sessions(stream, true);
                    }
                }
            }
            Assert.Equal(0, await stream.ReadAsync(new byte[1], deadline.Token));
        }

        try
        {
            using var client = ordinaryApi ? null : new TcpClient(AddressFamily.InterNetwork);
            if (client is not null) await client.ConnectAsync(IPAddress.Loopback, port, deadline.Token);
            using var stream = client?.GetStream();
            Task<PppoeDisablePreflight> Read() => ordinaryApi
                ? RouterLocalApiCheck.ReviewPppoeDisableAsync("127.0.0.1", port,
                    "synthetic-user"u8.ToArray(), "synthetic-password"u8.ToArray(),
                    "lab-user", "*A1", deadline.Token)
                : RouterOsSession.ReviewPppoeDisableCoreAsync(stream!, "lab-user", "*A1", deadline.Token);
            if (scenario == "unsupported") await Assert.ThrowsAsync<NotSupportedException>(Read);
            else if (scenario is "wrong-id" or "recreated" or "disappears" or "service-drift" or
                "profile-drift" or "disabled-drift" or "session-trap")
                await Assert.ThrowsAsync<InvalidDataException>(Read);
            else
            {
                var result = await Read();
                var expected = scenario switch
                {
                    "absent" => PppoeDisablePreflightState.LocalAccountNotVisible,
                    "any-service" or "other-service" => PppoeDisablePreflightState.ServiceScopeConflict,
                    "disabled" => PppoeDisablePreflightState.AlreadyDisabled,
                    "early-session" or "late-session" => PppoeDisablePreflightState.VisibleSessionConflict,
                    _ => PppoeDisablePreflightState.NoVisibleSessionConflict
                };
                Assert.Equal(expected, result.State);
                if (scenario == "absent") Assert.Null(result.Account);
                else Assert.Equal("*A1", result.Account?.RemoteId);
            }
        }
        finally { await peer; }
        Assert.False(deadline.IsCancellationRequested);
        Assert.False(listener.Pending());
        using var released = RouterOsReadRecovery.AcquireEndpoint("127.0.0.1", port, deadline.Token);
    }

    [Theory]
    [InlineData("lab-user", "bad-id")]
    [InlineData("*A1", "*A1")]
    public async Task InvalidTargetRejectedBeforeAnyStreamRead(string name, string id)
    {
        using var stream = new MemoryStream();
        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            RouterOsSession.ReviewPppoeDisableCoreAsync(stream, name, id, CancellationToken.None));
        Assert.Equal(0, stream.Position);
        Assert.Equal(0, stream.Length);
    }
}
