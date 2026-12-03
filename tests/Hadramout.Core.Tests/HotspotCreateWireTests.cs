using System.Text;
using Hadramout.Infrastructure;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed class HotspotCreateWireTests
{
    [Theory]
    [InlineData("bare", true, false, null)]
    [InlineData("id", true, false, "*AB")]
    [InlineData("username-only", true, true, "*AB")]
    [InlineData("trap", false, false, null)]
    [InlineData("fatal", false, false, null)]
    [InlineData("row", false, false, null)]
    [InlineData("empty", false, false, null)]
    [InlineData("bad-id", false, false, null)]
    [InlineData("extra", false, false, null)]
    [InlineData("duplicate", false, false, null)]
    [InlineData("eof", false, false, null)]
    [InlineData("truncated", false, false, null)]
    [InlineData("write-failure", false, false, null)]
    [InlineData("cancel-after-write", false, false, null)]
    public async Task DisabledCreateUsesOneFixedSentenceAndConservativeReceipt(string scenario,
        bool acknowledged, bool usernameOnly, string? expectedId)
    {
        using var response = new MemoryStream();
        string[] words = scenario switch
        {
            "bare" => ["!done"],
            "id" or "username-only" => ["!done", "=ret=*AB"],
            "trap" => ["!trap", "=message=synthetic"],
            "fatal" => ["!fatal"],
            "row" => ["!re", "=.id=*AB"],
            "empty" => ["!empty"],
            "bad-id" => ["!done", "=ret=*ZZ"],
            "extra" => ["!done", "=ret=*AB", "=message=unexpected"],
            "duplicate" => ["!done", "=ret=*AB", "=ret=*AC"],
            "truncated" => ["!done", "=ret=*AB"],
            _ => []
        };
        if (words.Length != 0)
            await RouterOsWireCodec.WriteSentenceAsync(response,
                words.Select(word => (ReadOnlyMemory<byte>)Encoding.UTF8.GetBytes(word)).ToArray(), default);
        if (scenario == "trap")
            await RouterOsWireCodec.WriteSentenceAsync(response, ["!done"u8.ToArray()], default);
        byte[] incoming = response.ToArray();
        if (scenario == "truncated") incoming = incoming[..^1];
        using var cancellation = new CancellationTokenSource();
        using var stream = new Duplex(incoming, scenario == "write-failure",
            scenario == "cancel-after-write" ? cancellation : null);
        var wire = new HotspotCreateWire(stream);
        Guid id = Guid.NewGuid();
        byte[] password = usernameOnly ? [] : "synthetic=card"u8.ToArray();
        using var credential = new HotspotVoucherCredentialLease(usernameOnly, password);
        var receipt = await wire.CreateDisabledOnceAsync(id, "001", "day", "lab-server",
            credential, cancellation.Token);
        Assert.Equal(acknowledged ? HotspotCreateWireOutcome.Acknowledged : HotspotCreateWireOutcome.Indeterminate,
            receipt.Outcome);
        Assert.Equal(expectedId, receipt.ReturnedId);
        byte[] sent = stream.ToArray();
        if (scenario != "write-failure")
        {
            using var capture = new MemoryStream(sent);
            byte[][] request = await RouterOsWireCodec.ReadSentenceAsync(capture, default);
            Assert.Equal(new[] { "/ip/hotspot/user/add", "=name=001", "=profile=day",
                "=server=lab-server", usernameOnly ? "=password=" : "=password=synthetic=card",
                "=disabled=yes", "=comment=hmk-hotspot-create:" + id.ToString("N") },
                request.Select(word => Encoding.UTF8.GetString(word)).ToArray());
            Assert.Equal(capture.Length, capture.Position);
        }
        else Assert.NotEmpty(sent);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            wire.CreateDisabledOnceAsync(id, "001", "day", "lab-server", credential, default));
        Assert.Equal(sent, stream.ToArray());
    }

    [Theory]
    [InlineData("empty-id")]
    [InlineData("opaque-name")]
    [InlineData("bad-profile")]
    [InlineData("all-servers")]
    [InlineData("blank-server")]
    [InlineData("empty-password")]
    [InlineData("control-password")]
    [InlineData("cancelled")]
    public async Task InvalidInputWritesNoBytes(string scenario)
    {
        using var stream = new Duplex([]);
        var wire = new HotspotCreateWire(stream);
        using var cancellation = new CancellationTokenSource();
        if (scenario == "cancelled") cancellation.Cancel();
        Guid id = scenario == "empty-id" ? Guid.Empty : Guid.NewGuid();
        string name = scenario == "opaque-name" ? "*1" : "001";
        string profile = scenario == "bad-profile" ? "*2" : "day";
        string server = scenario == "all-servers" ? "all" : scenario == "blank-server" ? "" : "lab-server";
        byte[] password = scenario == "empty-password" ? [] :
            scenario == "control-password" ? [0] : "synthetic"u8.ToArray();
        using var credential = new HotspotVoucherCredentialLease(false, password);
        if (scenario == "cancelled")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                wire.CreateDisabledOnceAsync(id, name, profile, server, credential, cancellation.Token));
        else
            await Assert.ThrowsAnyAsync<ArgumentException>(() =>
                wire.CreateDisabledOnceAsync(id, name, profile, server, credential, cancellation.Token));
        Assert.Empty(stream.ToArray());
    }

    private sealed class Duplex(byte[] response, bool failWrite = false,
        CancellationTokenSource? cancelAfterWrite = null) : MemoryStream
    {
        private readonly MemoryStream incoming = new(response, writable: false);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            incoming.ReadAsync(buffer, cancellationToken);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (failWrite && Length != 0) throw new IOException("synthetic partial write");
            return base.WriteAsync(buffer, cancellationToken);
        }

        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            cancelAfterWrite?.Cancel();
            return Task.CompletedTask;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) incoming.Dispose();
            base.Dispose(disposing);
        }
    }
}
