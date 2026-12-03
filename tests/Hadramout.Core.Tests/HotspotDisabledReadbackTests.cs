using System.Text;
using Hadramout.Infrastructure;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed class HotspotDisabledReadbackTests
{
    [Theory]
    [InlineData("match")]
    [InlineData("match-no-return")]
    [InlineData("absent")]
    [InlineData("missing-second")]
    [InlineData("appeared")]
    [InlineData("wrong-name")]
    [InlineData("wrong-id")]
    [InlineData("wrong-profile")]
    [InlineData("wrong-server")]
    [InlineData("enabled")]
    [InlineData("missing-disabled")]
    [InlineData("wrong-marker")]
    [InlineData("missing-marker")]
    [InlineData("duplicate-field")]
    [InlineData("duplicate-row")]
    [InlineData("id-drift")]
    [InlineData("trap")]
    [InlineData("extra-done-field")]
    [InlineData("unexpected-secret")]
    [InlineData("eof")]
    public async Task ExactRepeatedDisabledReadback(string scenario)
    {
        Guid reservation = Guid.NewGuid();
        string marker = "hmk-hotspot-create:" + reservation.ToString("N");
        string[] Row(string id = "*AB") => ["!re", "=.id=" + id, "=name=001",
            "=profile=day", "=server=lab-server", "=disabled=yes", "=comment=" + marker];
        string[] first = Row(), second = Row();
        switch (scenario)
        {
            case "wrong-name": first[2] = "=name=002"; break;
            case "wrong-profile": first[3] = "=profile=other"; break;
            case "wrong-server": first[4] = "=server=all"; break;
            case "enabled": first[5] = "=disabled=no"; break;
            case "missing-disabled": first = first.Where(x => !x.StartsWith("=disabled=")).ToArray(); break;
            case "wrong-marker": first[6] += "-other"; break;
            case "missing-marker": first = first[..^1]; break;
            case "duplicate-field": first = [.. first, "=name=001"]; break;
            case "id-drift": second = Row("*AC"); break;
            case "unexpected-secret": first = [.. first, "=password=synthetic"]; break;
        }
        using var input = new MemoryStream();
        async Task Sentence(string[] words) => await RouterOsWireCodec.WriteSentenceAsync(input,
            words.Select(x => (ReadOnlyMemory<byte>)Encoding.UTF8.GetBytes(x)).ToArray(), default);
        async Task ReadResult(string[]? row, bool duplicate = false)
        {
            if (row is not null) await Sentence(row);
            if (duplicate) await Sentence(row!);
            await Sentence(["!done"]);
        }
        if (scenario == "trap") { await Sentence(["!trap"]); await Sentence(["!done"]); }
        else if (scenario == "extra-done-field") { await Sentence(first); await Sentence(["!done", "=ret=*AB"]); }
        else if (scenario == "eof") await Sentence(first);
        else
        {
            await ReadResult(scenario is "absent" or "appeared" ? null : first, scenario == "duplicate-row");
            await ReadResult(scenario is "absent" or "missing-second" ? null : second);
        }
        using var stream = new Duplex(input.ToArray());
        var reader = new HotspotDisabledReadback(stream);
        string? returnedId = scenario is "match-no-return" or "id-drift" ? null :
            scenario == "wrong-id" ? "*CD" : "*AB";
        if (scenario is "match" or "match-no-return" or "absent")
        {
            var result = await reader.ObserveOnceAsync(reservation, "001", "day", "lab-server", returnedId, default);
            if (scenario == "absent") Assert.Null(result);
            else
            {
                Assert.NotNull(result);
                Assert.Equal("*AB", result.RemoteId);
                Assert.Equal(returnedId is not null, result.ReturnedIdMatched);
            }
            using var capture = new MemoryStream(stream.ToArray());
            for (int i = 0; i < 2; i++)
            {
                var sent = await RouterOsWireCodec.ReadSentenceAsync(capture, default);
                Assert.Equal(new[] { "/ip/hotspot/user/print",
                    "=.proplist=.id,name,profile,server,disabled,comment", "?name=001" },
                    sent.Select(x => Encoding.UTF8.GetString(x)).ToArray());
            }
            Assert.Equal(capture.Length, capture.Position);
        }
        else
        {
            if (scenario == "eof")
                await Assert.ThrowsAnyAsync<IOException>(() => reader.ObserveOnceAsync(reservation, "001", "day", "lab-server", returnedId, default));
            else
                await Assert.ThrowsAsync<InvalidDataException>(() => reader.ObserveOnceAsync(reservation, "001", "day", "lab-server", returnedId, default));
        }
        byte[] sentBefore = stream.ToArray();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            reader.ObserveOnceAsync(reservation, "001", "day", "lab-server", returnedId, default));
        Assert.Equal(sentBefore, stream.ToArray());
    }

    [Theory]
    [InlineData("all")]
    [InlineData("*1")]
    [InlineData("")]
    public async Task InvalidServerWritesNothing(string server)
    {
        using var stream = new Duplex([]);
        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            new HotspotDisabledReadback(stream).ObserveOnceAsync(Guid.NewGuid(), "001", "day", server, null, default));
        Assert.Empty(stream.ToArray());
    }

    private sealed class Duplex(byte[] response) : MemoryStream
    {
        private readonly MemoryStream incoming = new(response, writable: false);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            incoming.ReadAsync(buffer, cancellationToken);
        protected override void Dispose(bool disposing)
        {
            if (disposing) incoming.Dispose();
            base.Dispose(disposing);
        }
    }
}
