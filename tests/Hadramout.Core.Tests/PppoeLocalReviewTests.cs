using System.Net;
using System.Net.Sockets;
using System.Text;
using Hadramout.Infrastructure;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed class PppoeLocalReviewTests
{
    [Theory]
    [InlineData("6.49.23", "success")]
    [InlineData("7.21.1", "success")]
    [InlineData("7.21.1", "any-disabled")]
    [InlineData("7.21.1", "no-sessions")]
    [InlineData("7.21.1", "absent")]
    [InlineData("7.21.1", "other-service")]
    [InlineData("7.21.1", "missing-profile")]
    [InlineData("7.21.1", "profile-drift")]
    [InlineData("7.21.1", "account-drift")]
    [InlineData("7.21.1", "account-recreated")]
    [InlineData("7.21.1", "account-disappears")]
    [InlineData("7.21.1", "session-trap")]
    [InlineData("7.21.1", "profile-disappears")]
    [InlineData("8.0.1", "unsupported")]
    public async Task ReviewBracketsSessionObservationWithStableAccountAndProfile(
        string version, string scenario)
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
            if (scenario != "absent" && !(second && scenario == "account-disappears"))
                await Send(stream, "!re", second && scenario == "account-recreated" ? "=.id=*B1" : "=.id=*A1",
                    "=name=lab-user", "=profile=lab-plan",
                    "=service=" + (scenario == "other-service" ? "sstp" : scenario == "any-disabled" ? "any" : "pppoe"),
                    "=disabled=" + (scenario == "any-disabled" || second && scenario == "account-drift" ? "yes" : "no"));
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

        async Task Serve()
        {
            using var client = await listener.AcceptTcpClientAsync(deadline.Token);
            using var stream = client.GetStream();
            await Expect(stream, "/system/resource/print", "=.proplist=version");
            await Send(stream, "!re", "=version=" + version);
            await Send(stream, "!done");
            if (scenario != "unsupported")
            {
                await Account(stream, false);
                if (scenario is not ("absent" or "other-service"))
                {
                    await Profile(stream, false);
                    if (scenario != "missing-profile")
                    {
                        await Expect(stream, "/ppp/active/print", "=.proplist=.id,name,service,uptime",
                            "?name=lab-user", "?service=pppoe", "?#&");
                        if (scenario != "no-sessions")
                            await Send(stream, "!re", "=.id=*A3", "=name=lab-user", "=service=pppoe", "=uptime=1m");
                        if (scenario == "session-trap") await Send(stream, "!trap", "=category=1");
                        else
                        {
                            await Send(stream, "!done");
                            await Profile(stream, true);
                            if (scenario is not ("profile-drift" or "profile-disappears"))
                                await Account(stream, true);
                        }
                    }
                }
            }
            Assert.Equal(0, await stream.ReadAsync(new byte[1], deadline.Token));
        }

        try
        {
            using var client = new TcpClient(AddressFamily.InterNetwork);
            await client.ConnectAsync(IPAddress.Loopback, port, deadline.Token);
            using var stream = client.GetStream();
            Task<PppoeLocalReview?> Read() =>
                RouterOsSession.ReviewPppoeLocalAccountCoreAsync(stream, "lab-user", deadline.Token);
            if (scenario == "unsupported") await Assert.ThrowsAsync<NotSupportedException>(Read);
            else if (scenario == "other-service") await Assert.ThrowsAsync<InvalidOperationException>(Read);
            else if (scenario is "success" or "any-disabled" or "no-sessions" or "absent")
            {
                var value = await Read();
                if (scenario == "absent") Assert.Null(value);
                else
                {
                    Assert.NotNull(value);
                    Assert.Equal("*A1", value.Account.RemoteId);
                    Assert.Equal("lab-plan", value.Profile.Name);
                    Assert.Equal("1M", value.Profile.RateLimitRaw);
                    Assert.Equal(scenario == "any-disabled", value.Account.Disabled);
                    Assert.Equal(scenario == "any-disabled" ? "any" : "pppoe", value.Account.Service);
                    if (scenario == "no-sessions") Assert.Empty(value.VisibleNameMatches);
                    else Assert.Equal("*A3", Assert.Single(value.VisibleNameMatches).RemoteId);
                }
            }
            else await Assert.ThrowsAsync<InvalidDataException>(Read);
        }
        finally { await peer; }
    }
}
