using System.Text;
using Hadramout.Infrastructure;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed class PppoeDisabledReadbackTests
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
    [InlineData("match")]
    [InlineData("match-no-return")]
    [InlineData("absent")]
    [InlineData("missing-second")]
    [InlineData("appeared")]
    [InlineData("wrong-name")]
    [InlineData("wrong-id")]
    [InlineData("bad-id")]
    [InlineData("wrong-profile")]
    [InlineData("service-any")]
    [InlineData("service-other")]
    [InlineData("enabled")]
    [InlineData("missing-disabled")]
    [InlineData("wrong-operation")]
    [InlineData("wrong-claim")]
    [InlineData("missing-marker")]
    [InlineData("duplicate-field")]
    [InlineData("duplicate-row")]
    [InlineData("id-drift")]
    [InlineData("trap")]
    [InlineData("fatal")]
    [InlineData("extra-done-field")]
    [InlineData("unexpected-secret")]
    [InlineData("eof")]
    [InlineData("truncated")]
    public async Task RequiresRepeatedExactDisabledAccountObservation(string scenario)
    {
        var claim = NewClaim();
        string marker = "hmk-pppoe-create:" + claim.Intent.OperationId.ToString("N") + ":" + claim.ClaimId.ToString("N");
        string[] Row(string id = "*AB") => ["!re", "=.id=" + id, "=name=lab-user",
            "=profile=lab-plan", "=service=pppoe", "=disabled=yes", "=comment=" + marker];
        string[] first = Row(), second = Row();
        switch (scenario)
        {
            case "wrong-name": first[2] = "=name=another"; break;
            case "bad-id": first[1] = "=.id=*ZZ"; break;
            case "wrong-profile": first[3] = "=profile=other"; break;
            case "service-any": first[4] = "=service=any"; break;
            case "service-other": first[4] = "=service=l2tp"; break;
            case "enabled": first[5] = "=disabled=no"; break;
            case "missing-disabled": first = first.Where(x => !x.StartsWith("=disabled=")).ToArray(); break;
            case "wrong-operation": first[6] = "=comment=hmk-pppoe-create:" + Guid.NewGuid().ToString("N") + ":" + claim.ClaimId.ToString("N"); break;
            case "wrong-claim": first[6] = "=comment=hmk-pppoe-create:" + claim.Intent.OperationId.ToString("N") + ":" + Guid.NewGuid().ToString("N"); break;
            case "missing-marker": first = first[..^1]; break;
            case "duplicate-field": first[6] = "=name=lab-user"; break;
            case "id-drift": second = Row("*AC"); break;
            case "unexpected-secret": first[6] = "=password=synthetic"; break;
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
        else if (scenario == "fatal") await Sentence(["!fatal"]);
        else if (scenario == "extra-done-field") { await Sentence(first); await Sentence(["!done", "=ret=*AB"]); }
        else if (scenario == "eof") await Sentence(first);
        else
        {
            await ReadResult(scenario is "absent" or "appeared" ? null : first, scenario == "duplicate-row");
            await ReadResult(scenario is "absent" or "missing-second" ? null : second);
        }
        byte[] incoming = input.ToArray();
        if (scenario == "truncated") incoming = incoming[..^1];
        using var stream = new Duplex(incoming);
        var reader = new PppoeDisabledReadback(stream);
        string? returnedId = scenario is "match-no-return" or "id-drift" ? null :
            scenario == "wrong-id" ? "*CD" : "*AB";
        if (scenario is "match" or "match-no-return" or "absent")
        {
            var result = await reader.ObserveOnceAsync(claim, returnedId, default);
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
                Assert.Equal(new[] { "/ppp/secret/print",
                    "=.proplist=.id,name,profile,service,disabled,comment", "?name=lab-user" },
                    sent.Select(x => Encoding.UTF8.GetString(x)).ToArray());
            }
            Assert.Equal(capture.Length, capture.Position);
        }
        else if (scenario is "eof" or "truncated")
            await Assert.ThrowsAnyAsync<IOException>(() => reader.ObserveOnceAsync(claim, returnedId, default));
        else
            await Assert.ThrowsAsync<InvalidDataException>(() => reader.ObserveOnceAsync(claim, returnedId, default));
        byte[] sentBefore = stream.ToArray();
        await Assert.ThrowsAsync<InvalidOperationException>(() => reader.ObserveOnceAsync(claim, returnedId, default));
        Assert.Equal(sentBefore, stream.ToArray());
    }

    [Theory]
    [InlineData("null-claim")]
    [InlineData("invalid-id")]
    [InlineData("cancelled")]
    [InlineData("read-only")]
    public async Task InvalidAdmissionWritesNoBytes(string scenario)
    {
        using var duplex = new Duplex([]);
        using var readOnly = new MemoryStream([], writable: false);
        using var cancel = new CancellationTokenSource();
        if (scenario == "cancelled") cancel.Cancel();
        var reader = new PppoeDisabledReadback(scenario == "read-only" ? readOnly : duplex);
        var claim = scenario == "null-claim" ? null! : NewClaim();
        string? id = scenario == "invalid-id" ? "*ZZ" : null;
        if (scenario == "cancelled")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.ObserveOnceAsync(claim, id, cancel.Token));
        else
            await Assert.ThrowsAnyAsync<ArgumentException>(() => reader.ObserveOnceAsync(claim, id, cancel.Token));
        Assert.Empty(duplex.ToArray());
        Assert.Equal(0L, readOnly.Length);
    }

    [Theory]
    [InlineData("matches")]
    [InlineData("absent")]
    [InlineData("missing-profile")]
    [InlineData("profile-id-drift")]
    [InlineData("profile-rate-drift")]
    [InlineData("profile-null-to-empty")]
    [InlineData("first-session")]
    [InlineData("second-session")]
    [InlineData("account-id-drift")]
    [InlineData("session-trap")]
    public async Task QualificationRequiresTwoExactProfilesAndNoVisibleSessions(string scenario)
    {
        var claim = NewClaim();
        var marker = $"hmk-pppoe-create:{claim.Intent.OperationId:N}:{claim.ClaimId:N}";
        using var input = new MemoryStream();
        async Task Sentence(params string[] words) => await RouterOsWireCodec.WriteSentenceAsync(input,
            words.Select(x => (ReadOnlyMemory<byte>)Encoding.UTF8.GetBytes(x)).ToArray(), default);
        async Task Sample(bool second)
        {
            if (scenario != "absent")
                await Sentence("!re", scenario == "account-id-drift" && second ? "=.id=*AC" : "=.id=*AB",
                    "=name=lab-user", "=profile=lab-plan", "=service=pppoe", "=disabled=yes", "=comment=" + marker);
            await Sentence("!done");
            if (scenario == "absent") return;
            if (scenario != "missing-profile")
            {
                var profile = new List<string> { "!re",
                    scenario == "profile-id-drift" && second ? "=.id=*A3" : "=.id=*A2", "=name=lab-plan",
                    scenario == "profile-rate-drift" && second ? "=rate-limit=2M" : "=rate-limit=1M",
                    "=only-one=yes", "=idle-timeout=" };
                if (scenario == "profile-null-to-empty" && second) profile.Add("=session-timeout=");
                await Sentence(profile.ToArray());
            }
            await Sentence("!done");
            if ((scenario == "first-session" && !second) || (scenario == "second-session" && second))
                await Sentence("!re", "=.id=*CC", "=name=lab-user", "=service=pppoe");
            if (scenario == "session-trap") await Sentence("!trap");
            await Sentence("!done");
        }
        await Sample(false);
        await Sample(true);
        using var stream = new Duplex(input.ToArray());
        var reader = new PppoeDisabledReadback(stream);
        if (scenario is "matches" or "absent")
        {
            var result = await reader.ObserveQualifiedOnceAsync(claim, null, default);
            if (scenario == "matches")
            {
                Assert.NotNull(result);
                Assert.Equal("*AB", result.Account.RemoteId);
                Assert.Equal(claim.Intent.ExpectedProfile, result.ObservedProfile);
                using var sent = new MemoryStream(stream.ToArray());
                for (int i = 0; i < 2; i++)
                {
                    var account = await RouterOsWireCodec.ReadSentenceAsync(sent, default);
                    var profile = await RouterOsWireCodec.ReadSentenceAsync(sent, default);
                    var sessions = await RouterOsWireCodec.ReadSentenceAsync(sent, default);
                    Assert.Equal("/ppp/secret/print", Encoding.UTF8.GetString(account[0]));
                    Assert.Equal(new[] { "/ppp/profile/print",
                        "=.proplist=.id,name,rate-limit,only-one,session-timeout,idle-timeout", "?name=lab-plan" },
                        profile.Select(x => Encoding.UTF8.GetString(x)));
                    Assert.Equal(new[] { "/ppp/active/print", "=.proplist=.id,name,service,uptime",
                        "?name=lab-user", "?service=pppoe", "?#&" }, sessions.Select(x => Encoding.UTF8.GetString(x)));
                }
                Assert.Equal(sent.Length, sent.Position);
            }
            else Assert.Null(result);
        }
        else await Assert.ThrowsAsync<InvalidDataException>(() => reader.ObserveQualifiedOnceAsync(claim, null, default));
        var writes = stream.ToArray();
        await Assert.ThrowsAsync<InvalidOperationException>(() => reader.ObserveOnceAsync(claim, null, default));
        Assert.Equal(writes, stream.ToArray());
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
