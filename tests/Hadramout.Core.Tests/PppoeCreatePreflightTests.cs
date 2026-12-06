using System.Net;
using System.Net.Sockets;
using System.Text;
using Hadramout.Infrastructure;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed class PppoeCreatePreflightTests
{
    [Theory]
    [InlineData("6.49.23", "clear", false)]
    [InlineData("6.49.23", "clear", true)]
    [InlineData("7.21.1", "clear", false)]
    [InlineData("7.21.1", "clear", true)]
    [InlineData("7.21.1", "existing", false)]
    [InlineData("7.21.1", "existing", true)]
    [InlineData("7.21.1", "other-service", false)]
    [InlineData("7.21.1", "other-service", true)]
    [InlineData("7.21.1", "missing-profile", false)]
    [InlineData("7.21.1", "missing-profile", true)]
    [InlineData("7.21.1", "initial-session", false)]
    [InlineData("7.21.1", "initial-session", true)]
    [InlineData("7.21.1", "late-session", false)]
    [InlineData("7.21.1", "late-session", true)]
    [InlineData("7.21.1", "late-account", false)]
    [InlineData("7.21.1", "late-account", true)]
    [InlineData("7.21.1", "profile-drift", false)]
    [InlineData("7.21.1", "profile-drift", true)]
    [InlineData("7.21.1", "profile-disappears", false)]
    [InlineData("7.21.1", "profile-disappears", true)]
    [InlineData("7.21.1", "session-trap", false)]
    [InlineData("7.21.1", "session-trap", true)]
    [InlineData("8.0.1", "unsupported", false)]
    [InlineData("8.0.1", "unsupported", true)]
    public async Task CreateReviewRemainsReadOnlyAndRejectsVisibleConflicts(string version, string scenario, bool ordinaryApi)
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
            if ((!second && scenario is ("existing" or "other-service")) || (second && scenario == "late-account"))
                await Send(stream, "!re", "=.id=*A1", "=name=lab-user", "=profile=lab-plan",
                    scenario == "other-service" ? "=service=sstp" : "=service=pppoe", "=disabled=no");
            await Send(stream, "!done");
        }

        async Task Profile(Stream stream, bool second)
        {
            await Expect(stream, "/ppp/profile/print",
                "=.proplist=.id,name,rate-limit,only-one,session-timeout,idle-timeout", "?name=lab-plan");
            if (scenario != "missing-profile" && !(second && scenario == "profile-disappears"))
                await Send(stream, "!re", "=.id=*A2", "=name=lab-plan",
                    second && scenario == "profile-drift" ? "=rate-limit=2M" : "=rate-limit=1M");
            await Send(stream, "!done");
        }

        async Task Sessions(Stream stream, bool second)
        {
            await Expect(stream, "/ppp/active/print", "=.proplist=.id,name,service,uptime",
                "?name=lab-user", "?service=pppoe", "?#&");
            if ((!second && scenario == "initial-session") || (second && scenario == "late-session"))
                await Send(stream, "!re", "=.id=*A3", "=name=lab-user", "=service=pppoe", "=uptime=1m");
            if (scenario == "session-trap")
                await Send(stream, "!trap", "=category=1");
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
                if (scenario is not ("existing" or "other-service"))
                {
                    await Profile(stream, false);
                    if (scenario != "missing-profile")
                    {
                        await Sessions(stream, false);
                        if (scenario is not ("initial-session" or "session-trap"))
                        {
                            await Profile(stream, true);
                            if (scenario is not ("profile-drift" or "profile-disappears"))
                            {
                                await Account(stream, true);
                                if (scenario != "late-account") await Sessions(stream, true);
                            }
                        }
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
            Task<PppoeCreatePreflight> Read() => ordinaryApi
                ? RouterLocalApiCheck.ReviewPppoeCreateAsync("127.0.0.1", port,
                    "synthetic-user"u8.ToArray(), "synthetic-password"u8.ToArray(),
                    "lab-user", "lab-plan", deadline.Token)
                : RouterOsSession.ReviewPppoeCreateCoreAsync(stream!, "lab-user", "lab-plan", deadline.Token);
            if (scenario == "unsupported") await Assert.ThrowsAsync<NotSupportedException>(Read);
            else if (scenario is "profile-drift" or "profile-disappears" or "session-trap")
                await Assert.ThrowsAsync<InvalidDataException>(Read);
            else
            {
                var result = await Read();
                var expected = scenario switch
                {
                    "existing" or "other-service" or "late-account" => PppoeCreatePreflightState.LocalNameVisible,
                    "missing-profile" => PppoeCreatePreflightState.ProfileNotVisible,
                    "initial-session" or "late-session" => PppoeCreatePreflightState.VisibleSessionConflict,
                    _ => PppoeCreatePreflightState.NoVisibleLocalConflict
                };
                Assert.Equal(expected, result.State);
                if (expected == PppoeCreatePreflightState.NoVisibleLocalConflict)
                    Assert.Equal("lab-user", result.ObservedUsername);
                if (scenario is "existing" or "other-service" or "missing-profile") Assert.Null(result.Profile);
                else Assert.Equal("*A2", result.Profile?.RemoteId);
            }
        }
        finally { await peer; }
        Assert.False(deadline.IsCancellationRequested);
        Assert.False(listener.Pending());
        using var released = RouterOsReadRecovery.AcquireEndpoint("127.0.0.1", port, deadline.Token);
    }
}
