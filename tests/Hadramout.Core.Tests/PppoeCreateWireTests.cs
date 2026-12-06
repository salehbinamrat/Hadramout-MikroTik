using System.Text;
using Hadramout.Infrastructure;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed class PppoeCreateWireTests
{
    private static PppoeCreateDispatchClaim NewClaim()
    {
        var target = OrdinaryApiTargetContract.Create(Guid.NewGuid(), "192.168.1.1");
        var profile = new PppoeLocalProfile("*A2", "lab-plan", "1M", "yes", null, "");
        var intent = PppoeCreateIntent.Prepare(Guid.NewGuid(), target, "lab-user", profile.Name,
            new(PppoeCreatePreflightState.NoVisibleLocalConflict, profile, "lab-user", target));
        return PppoeCreateDispatchClaim.Claim(intent, intent, Guid.NewGuid(), []);
    }

    [Theory]
    [InlineData("bare", true, null)]
    [InlineData("id", true, "*AB")]
    [InlineData("trap", false, null)]
    [InlineData("fatal", false, null)]
    [InlineData("row", false, null)]
    [InlineData("empty", false, null)]
    [InlineData("bad-id", false, null)]
    [InlineData("extra", false, null)]
    [InlineData("duplicate", false, null)]
    [InlineData("eof", false, null)]
    [InlineData("truncated", false, null)]
    [InlineData("write-failure", false, null)]
    [InlineData("cancel-after-write", false, null)]
    public async Task DisabledCreateUsesOneFixedSentenceAndConservativeReceipt(
        string scenario, bool acknowledged, string? expectedId)
    {
        using var response = new MemoryStream();
        string[] words = scenario switch
        {
            "bare" => ["!done"],
            "id" or "truncated" => ["!done", "=ret=*AB"],
            "trap" => ["!trap", "=message=synthetic"],
            "fatal" => ["!fatal"],
            "row" => ["!re", "=.id=*AB"],
            "empty" => ["!empty"],
            "bad-id" => ["!done", "=ret=*ZZ"],
            "extra" => ["!done", "=ret=*AB", "=message=unexpected"],
            "duplicate" => ["!done", "=ret=*AB", "=ret=*AC"],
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
        var wire = new PppoeCreateWire(stream);
        var claim = NewClaim();
        byte[] password = "synthetic=secret"u8.ToArray();
        var receipt = await wire.CreateDisabledOnceAsync(claim, password, cancellation.Token);
        Assert.Equal(acknowledged ? PppoeCreateWireOutcome.Acknowledged : PppoeCreateWireOutcome.Indeterminate,
            receipt.Outcome);
        Assert.Equal(expectedId, receipt.ReturnedId);
        Assert.True(password.AsSpan().SequenceEqual("synthetic=secret"u8));
        byte[] sent = stream.ToArray();
        if (scenario != "write-failure")
        {
            using var capture = new MemoryStream(sent);
            byte[][] request = await RouterOsWireCodec.ReadSentenceAsync(capture, default);
            Assert.Equal(new[] { "/ppp/secret/add", "=name=lab-user", "=profile=lab-plan",
                "=service=pppoe", "=password=synthetic=secret", "=disabled=yes",
                "=comment=hmk-pppoe-create:" + claim.Intent.OperationId.ToString("N") + ":" + claim.ClaimId.ToString("N") },
                request.Select(word => Encoding.UTF8.GetString(word)).ToArray());
            Assert.Equal(capture.Length, capture.Position);
        }
        else Assert.NotEmpty(sent);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            wire.CreateDisabledOnceAsync(claim, password, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            wire.CreateDisabledOnceAsync(NewClaim(), password, default));
        Assert.Equal(sent, stream.ToArray());
    }

    [Theory]
    [InlineData("null-claim")]
    [InlineData("empty-password")]
    [InlineData("control-password")]
    [InlineData("cancelled")]
    [InlineData("read-only")]
    public async Task InvalidInputWritesNoBytes(string scenario)
    {
        using var duplex = new Duplex([]);
        using var readOnly = new MemoryStream([], writable: false);
        var wire = new PppoeCreateWire(scenario == "read-only" ? readOnly : duplex);
        using var cancel = new CancellationTokenSource();
        if (scenario == "cancelled") cancel.Cancel();
        var claim = scenario == "null-claim" ? null! : NewClaim();
        byte[] password = scenario == "empty-password" ? [] :
            scenario == "control-password" ? [0] : "synthetic"u8.ToArray();
        if (scenario == "cancelled")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                wire.CreateDisabledOnceAsync(claim, password, cancel.Token));
        else
            await Assert.ThrowsAnyAsync<ArgumentException>(() =>
                wire.CreateDisabledOnceAsync(claim, password, cancel.Token));
        Assert.Empty(duplex.ToArray());
        Assert.Equal(0L, readOnly.Length);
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
