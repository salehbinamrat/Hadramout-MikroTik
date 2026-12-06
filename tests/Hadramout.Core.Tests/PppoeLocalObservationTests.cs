using System.Net;
using System.Net.Sockets;
using System.Text;
using Hadramout.Infrastructure;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed class PppoeLocalObservationTests
{
    private static byte[][] Words(params string[] words) => words.Select(Encoding.UTF8.GetBytes).ToArray();

    [Theory]
    [InlineData("yes", "512k/1M")]
    [InlineData("no", "")]
    [InlineData("default", "2M/4M")]
    public void PreservesConfiguredProfileFields(string onlyOne, string rate)
    {
        var profile = PppoeRecords.ParseProfile(Words("!re", "=.id=*A1", "=name=lab-plan",
            "=rate-limit=" + rate, "=only-one=" + onlyOne, "=session-timeout=1h", "=idle-timeout=5m"), "lab-plan");
        Assert.Equal("*A1", profile.RemoteId);
        Assert.Equal("lab-plan", profile.Name);
        Assert.Equal(rate, profile.RateLimitRaw);
        Assert.Equal(onlyOne, profile.OnlyOneRaw);
        Assert.Equal("1h", profile.SessionTimeoutRaw);
        Assert.Equal("5m", profile.IdleTimeoutRaw);
    }

    [Fact]
    public void MissingOptionalProfileValuesRemainUnknown()
    {
        var profile = PppoeRecords.ParseProfile(Words("!re", "=.id=*A1", "=name=lab-plan"), "lab-plan");
        Assert.Null(profile.RateLimitRaw);
        Assert.Null(profile.OnlyOneRaw);
        Assert.Null(profile.SessionTimeoutRaw);
        Assert.Null(profile.IdleTimeoutRaw);
    }

    [Theory]
    [InlineData("=.id=invalid", "=name=lab-plan", "=only-one=yes")]
    [InlineData("=.id=*A1", "=name=other", "=only-one=yes")]
    [InlineData("=.id=*A1", "=name=lab-plan", "=only-one=unknown")]
    public void RejectsInvalidProfile(string id, string name, string flag) =>
        Assert.Throws<InvalidDataException>(() => PppoeRecords.ParseProfile(Words("!re", id, name, flag), "lab-plan"));

    [Theory]
    [InlineData("=.id=invalid", "=name=lab-user", "=service=pppoe")]
    [InlineData("=.id=*A1", "=name=other", "=service=pppoe")]
    [InlineData("=.id=*A1", "=name=lab-user", "=service=sstp")]
    [InlineData("=.id=*A1", "=name=lab-user", "=service=any")]
    [InlineData("=.id=*A1", "=name=lab-user", "=comment=missing-service")]
    public void RejectsWrongActiveScope(string id, string name, string service) =>
        Assert.Throws<InvalidDataException>(() => PppoeRecords.ParseActiveSession(Words("!re", id, name, service), "lab-user"));

    [Theory]
    [InlineData(true, "6.49.23", "success")]
    [InlineData(true, "7.21.1", "empty")]
    [InlineData(true, "7.21.1", "duplicate")]
    [InlineData(true, "7.21.1", "trap")]
    [InlineData(true, "8.0.1", "unsupported")]
    [InlineData(false, "6.49.23", "success")]
    [InlineData(false, "7.21.1", "empty")]
    [InlineData(false, "7.21.1", "duplicate")]
    [InlineData(false, "7.21.1", "trap")]
    [InlineData(false, "8.0.1", "unsupported")]
    public async Task FixedProjectionRequiresCompletedExactRead(bool profile, string version, string scenario)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task peer = Serve();

        Task Send(Stream stream, params string[] words) =>
            RouterOsWireCodec.WriteSentenceAsync(stream, Words(words).Select(w => (ReadOnlyMemory<byte>)w).ToArray(),
                deadline.Token).AsTask();

        async Task Serve()
        {
            using var client = await listener.AcceptTcpClientAsync(deadline.Token);
            using var stream = client.GetStream();
            Assert.Equal(new[] { "/system/resource/print", "=.proplist=version" },
                (await RouterOsWireCodec.ReadSentenceAsync(stream, deadline.Token)).Select(Encoding.UTF8.GetString));
            await Send(stream, "!re", "=version=" + version);
            await Send(stream, "!done");
            if (scenario == "unsupported")
            {
                Assert.Equal(0, await stream.ReadAsync(new byte[1], deadline.Token));
                return;
            }
            string[] command = profile
                ? ["/ppp/profile/print", "=.proplist=.id,name,rate-limit,only-one,session-timeout,idle-timeout", "?name=lab-plan"]
                : ["/ppp/active/print", "=.proplist=.id,name,service,uptime", "?name=lab-user", "?service=pppoe", "?#&"];
            Assert.Equal(command,
                (await RouterOsWireCodec.ReadSentenceAsync(stream, deadline.Token)).Select(Encoding.UTF8.GetString));
            string[] row = profile
                ? ["!re", "=.id=*A1", "=name=lab-plan", "=rate-limit=1M", "=only-one=default"]
                : ["!re", "=.id=*A1", "=name=lab-user", "=service=pppoe", "=uptime=1m"];
            if (scenario != "empty") await Send(stream, row);
            if (scenario == "duplicate")
            {
                await Send(stream, row);
                if (profile) return;
            }
            if (scenario == "trap")
            {
                await Send(stream, "!trap", "=category=1");
                return;
            }
            await Send(stream, "!done");
        }

        try
        {
            using var client = new TcpClient(AddressFamily.InterNetwork);
            await client.ConnectAsync(IPAddress.Loopback, port, deadline.Token);
            using var stream = client.GetStream();
            async Task Read()
            {
                if (profile) await RouterOsSession.ReadPppoeProfileCoreAsync(stream, "lab-plan", deadline.Token);
                else await RouterOsSession.ReadPppoeActiveSessionsCoreAsync(stream, "lab-user", deadline.Token);
            }
            if (scenario == "unsupported") await Assert.ThrowsAsync<NotSupportedException>(Read);
            else if (scenario is "duplicate" or "trap") await Assert.ThrowsAsync<InvalidDataException>(Read);
            else if (profile)
            {
                var value = await RouterOsSession.ReadPppoeProfileCoreAsync(stream, "lab-plan", deadline.Token);
                if (scenario == "empty") Assert.Null(value);
                else
                {
                    Assert.NotNull(value);
                    Assert.Equal("1M", value.RateLimitRaw);
                }
            }
            else
            {
                var rows = await RouterOsSession.ReadPppoeActiveSessionsCoreAsync(stream, "lab-user", deadline.Token);
                if (scenario == "empty") Assert.Empty(rows);
                else
                {
                    var session = Assert.Single(rows);
                    Assert.Equal("*A1", session.RemoteId);
                    Assert.Equal("lab-user", session.Username);
                    Assert.Equal("1m", session.UptimeRaw);
                }
            }
        }
        finally { await peer; }
    }
}
