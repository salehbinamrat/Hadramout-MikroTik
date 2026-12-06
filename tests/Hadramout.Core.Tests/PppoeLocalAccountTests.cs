using System.Net;
using System.Net.Sockets;
using System.Text;
using Hadramout.Infrastructure;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed class PppoeLocalAccountTests
{
    private static byte[][] Words(params string[] words) => words.Select(Encoding.UTF8.GetBytes).ToArray();

    [Theory]
    [InlineData("pppoe", "no", true, false)]
    [InlineData("any", "yes", true, true)]
    [InlineData("l2tp", "true", false, true)]
    [InlineData("sstp", "false", false, false)]
    public void ParsesExactLocalScope(string service, string disabled, bool includesPppoe, bool isDisabled)
    {
        var row = PppoeRecords.ParseAccount(Words("!re", "=.id=*A1", "=name=lab-user",
            "=profile=lab-plan", "=service=" + service, "=disabled=" + disabled), "lab-user");
        Assert.Equal("*A1", row.RemoteId);
        Assert.Equal("lab-user", row.Username);
        Assert.Equal("lab-plan", row.Profile);
        Assert.Equal(service, row.Service);
        Assert.Equal(includesPppoe, row.IncludesPppoeService);
        Assert.Equal(isDisabled, row.Disabled);
    }

    [Theory]
    [InlineData("=.id=invalid", "=name=lab-user", "=profile=lab-plan", "=service=pppoe", "=disabled=no")]
    [InlineData("=.id=*A1", "=name=other", "=profile=lab-plan", "=service=pppoe", "=disabled=no")]
    [InlineData("=.id=*A1", "=name=lab-user", "=profile=", "=service=pppoe", "=disabled=no")]
    [InlineData("=.id=*A1", "=name=lab-user", "=profile=lab-plan", "=service=unknown", "=disabled=no")]
    [InlineData("=.id=*A1", "=name=lab-user", "=profile=lab-plan", "=service=pppoe", "=disabled=unknown")]
    [InlineData("=.id=*A1", "=name=lab-user", "=profile=lab-plan", "=service=pppoe", "=comment=missing-disabled")]
    [InlineData("=.id=*A1", "=name=lab-user", "=profile=lab-plan", "=comment=missing-service", "=disabled=no")]
    public void RejectsInvalidOrIncompleteScope(string id, string name, string profile, string service, string disabled)
    {
        Assert.Throws<InvalidDataException>(() =>
            PppoeRecords.ParseAccount(Words("!re", id, name, profile, service, disabled), "lab-user"));
    }

    [Theory]
    [InlineData("6.49.23", "pppoe", false)]
    [InlineData("7.21.1", "any", false)]
    [InlineData("7.21.1", "sstp", false)]
    [InlineData("7.21.1", "", false)]
    [InlineData("7.21.1", "pppoe", true)]
    [InlineData("8.0.1", "pppoe", false)]
    public async Task ExactReadUsesOnlyNonsecretProjectionAndRequiresCompletion(
        string version, string service, bool duplicate)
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
            Assert.Equal(new[] { "/system/resource/print", "=.proplist=version" },
                (await RouterOsWireCodec.ReadSentenceAsync(stream, deadline.Token)).Select(Encoding.UTF8.GetString));
            await Send(stream, "!re", "=version=" + version);
            await Send(stream, "!done");
            if (version.StartsWith("8", StringComparison.Ordinal))
            {
                Assert.Equal(0, await stream.ReadAsync(new byte[1], deadline.Token));
                return;
            }
            Assert.Equal(new[] { "/ppp/secret/print", "=.proplist=.id,name,profile,service,disabled", "?name=lab-user" },
                (await RouterOsWireCodec.ReadSentenceAsync(stream, deadline.Token)).Select(Encoding.UTF8.GetString));
            if (service.Length > 0)
            {
                await Send(stream, "!re", "=.id=*A1", "=name=lab-user", "=profile=lab-plan",
                    "=service=" + service, "=disabled=no");
                if (duplicate)
                {
                    await Send(stream, "!re", "=.id=*A2", "=name=lab-user", "=profile=lab-plan",
                        "=service=" + service, "=disabled=no");
                    return;
                }
            }
            await Send(stream, "!done");
        }
        Task Send(Stream stream, params string[] words) =>
            RouterOsWireCodec.WriteSentenceAsync(stream, Words(words).Select(w => (ReadOnlyMemory<byte>)w).ToArray(), deadline.Token).AsTask();

        try
        {
            using var client = new TcpClient(AddressFamily.InterNetwork);
            await client.ConnectAsync(IPAddress.Loopback, port, deadline.Token);
            using var stream = client.GetStream();
            if (version.StartsWith("8", StringComparison.Ordinal))
                await Assert.ThrowsAsync<NotSupportedException>(() =>
                    RouterOsSession.ReadPppoeLocalAccountCoreAsync(stream, "lab-user", deadline.Token));
            else if (duplicate)
                await Assert.ThrowsAsync<InvalidDataException>(() =>
                    RouterOsSession.ReadPppoeLocalAccountCoreAsync(stream, "lab-user", deadline.Token));
            else
            {
                var row = await RouterOsSession.ReadPppoeLocalAccountCoreAsync(stream, "lab-user", deadline.Token);
                if (service.Length == 0) Assert.Null(row);
                else
                {
                    Assert.NotNull(row);
                    Assert.Equal(service, row.Service);
                    Assert.Equal(service is "pppoe" or "any", row.IncludesPppoeService);
                }
            }
        }
        finally { await peer; }
    }
}
