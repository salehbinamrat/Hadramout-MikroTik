using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using Hadramout.Infrastructure;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed partial class DatabaseDurabilityTests
{
    [Theory]
    [InlineData("v6")]
    [InlineData("v7")]
    [InlineData("bare")]
    [InlineData("trap")]
    [InlineData("eof-after-add")]
    [InlineData("cancel-after-add")]
    [InlineData("ack-storage-failure")]
    [InlineData("claim-storage-failure")]
    [InlineData("profile-drift")]
    [InlineData("name-conflict")]
    [InlineData("repeat")]
    [InlineData("wrong-generation")]
    [InlineData("cancel-before")]
    [InlineData("cancel-preflight")]
    [InlineData("malformed-envelope")]
    [InlineData("tampered-envelope")]
    [InlineData("wrong-envelope-operation")]
    [InlineData("unsupported")]
    [InlineData("concurrent-claim")]
    [SupportedOSPlatform("windows")]
    public async Task ManagedPppoeCreateQualificationConsumesClaimBeforeSingleAdd(string scenario)
    {
        using var file = new TestFile();
        using var session = ManagedDatabase.OpenSession(Path.GetDirectoryName(file.Path)!);
        string path = session.DatabasePath;
        var target = OrdinaryApiTargetContract.Create(SeedPppoeJournalRouter(path), "192.168.1.1");
        Assert.True(new OrdinaryApiTargetStore(path).Enroll(target));
        var intent = new PppoeCreateIntentStore(path).Prepare(CreatePppoeIntent(target));
        var claims = new PppoeCreateClaimStore(path);
        var evidence = new PppoeCreateAcknowledgementStore(path);
        Guid claimId = Guid.NewGuid();
        PppoeCreateDispatchClaim? competing = null;
        if (scenario == "repeat") competing = claims.Claim(intent, Guid.NewGuid());
        if (scenario is "ack-storage-failure" or "claim-storage-failure")
        {
            using var c = DatabaseStore.OpenExisting(path);
            string table = scenario == "ack-storage-failure" ? "pppoe_create_acknowledgements" : "pppoe_create_claims";
            Execute(c, $"CREATE TRIGGER synthetic_qualification_failure BEFORE INSERT ON {table} BEGIN SELECT RAISE(ABORT,'synthetic'); END;");
        }
        using var response = new MemoryStream();
        async Task Sentence(params string[] words) => await RouterOsWireCodec.WriteSentenceAsync(response,
            words.Select(x => (ReadOnlyMemory<byte>)Encoding.UTF8.GetBytes(x)).ToArray(), default);
        await Sentence("!re", "=version=" + (scenario == "v7" ? "7.20.1" :
            scenario == "unsupported" ? "5.26" : "6.49.23"));
        await Sentence("!done");
        if (scenario == "name-conflict")
            await Sentence("!re", "=.id=*A1", "=name=" + intent.Username,
                "=profile=" + intent.ExpectedProfile.Name, "=service=pppoe", "=disabled=yes");
        await Sentence("!done");
        async Task Profile()
        {
            var p = intent.ExpectedProfile;
            var fields = new List<string> { "!re", "=.id=" + p.RemoteId, "=name=" + p.Name };
            if (scenario == "profile-drift") fields.Add("=rate-limit=999M");
            else if (p.RateLimitRaw is not null) fields.Add("=rate-limit=" + p.RateLimitRaw);
            if (p.OnlyOneRaw is not null) fields.Add("=only-one=" + p.OnlyOneRaw);
            if (p.SessionTimeoutRaw is not null) fields.Add("=session-timeout=" + p.SessionTimeoutRaw);
            if (p.IdleTimeoutRaw is not null) fields.Add("=idle-timeout=" + p.IdleTimeoutRaw);
            await Sentence(fields.ToArray());
            await Sentence("!done");
        }
        await Profile();
        await Sentence("!done");
        await Profile();
        await Sentence("!done");
        await Sentence("!done");
        if (scenario == "trap") await Sentence("!trap", "=message=synthetic");
        else if (scenario == "bare") await Sentence("!done");
        else if (scenario != "eof-after-add") await Sentence("!done", "=ret=*A1");
        using var cancel = new CancellationTokenSource();
        if (scenario == "cancel-before") cancel.Cancel();
        var stream = new PppoeCreateQualificationStream(response.ToArray(), count =>
        {
            Assert.Throws<InvalidOperationException>(() => session.AcquireQualificationOperation(session.Generation));
            if (count == 1 && scenario == "cancel-preflight") cancel.Cancel();
            if (count == 7 && scenario == "concurrent-claim") competing = claims.Claim(intent, Guid.NewGuid());
            if (count == 8)
            {
                Assert.Equal(claimId, claims.Read(intent.OperationId)?.ClaimId);
                Assert.Null(evidence.Read(intent.OperationId));
                if (scenario == "cancel-after-add") cancel.Cancel();
            }
        });
        byte[] protectedCredential = scenario == "malformed-envelope" ? [0xff] :
            PppoeSubscriberCredential.Protect(session.Generation,
                scenario == "wrong-envelope-operation" ? CreatePppoeIntent(target) : intent, "synthetic=secret"u8);
        if (scenario == "tampered-envelope") protectedCredential[^1] ^= 1;
        var inputCopy = protectedCredential.ToArray();
        var service = new ManagedPppoeCreateQualification(session);
        Task<PppoeCreateWireReceipt> Create() => service.CreateAsync(
            scenario == "wrong-generation" ? Guid.NewGuid() : session.Generation,
            intent, claimId, protectedCredential, stream, TimeSpan.FromSeconds(15), cancel.Token);
        bool acknowledged = scenario is "v6" or "v7" or "bare";
        bool uncertain = scenario is "trap" or "eof-after-add" or "cancel-after-add";
        PppoeCreateWireReceipt? result = null;
        if (acknowledged || uncertain)
        {
            result = await Create();
            Assert.Equal(acknowledged ? PppoeCreateWireOutcome.Acknowledged : PppoeCreateWireOutcome.Indeterminate, result.Outcome);
            Assert.Equal(claimId, result.Claim.ClaimId);
        }
        else if (scenario is "cancel-before" or "cancel-preflight")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(Create);
        else if (scenario is "malformed-envelope" or "tampered-envelope" or "wrong-envelope-operation")
            await Assert.ThrowsAsync<CryptographicException>(Create);
        else if (scenario == "name-conflict") await Assert.ThrowsAnyAsync<ArgumentException>(Create);
        else if (scenario == "unsupported") await Assert.ThrowsAsync<NotSupportedException>(Create);
        else await Assert.ThrowsAsync<InvalidOperationException>(Create);
        Assert.True(stream.Closed);
        bool addExpected = acknowledged || uncertain || scenario == "ack-storage-failure";
        Assert.Equal(addExpected ? 8 : scenario is "profile-drift" or "claim-storage-failure" or "concurrent-claim" ? 7 :
            scenario == "name-conflict" ? 2 : scenario is "cancel-preflight" or "unsupported" ? 1 : 0, stream.Sentences);
        var retained = claims.Read(intent.OperationId);
        Assert.Equal(addExpected ? claimId : competing?.ClaimId, retained?.ClaimId);
        Assert.Equal(acknowledged ? result : null, evidence.Read(intent.OperationId));
        Assert.Null(evidence.ReadEvidence(intent.OperationId)?.Observation);
        Assert.True(protectedCredential.AsSpan().SequenceEqual(inputCopy));
        if (retained is not null)
        {
            var replay = new PppoeCreateQualificationStream([], _ => throw new InvalidOperationException("Unexpected wire access."));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateAsync(session.Generation,
                intent, Guid.NewGuid(), protectedCredential, replay, TimeSpan.FromSeconds(15)));
            Assert.True(replay.Closed);
            Assert.Equal(0, replay.Sentences);
            Assert.Equal(retained, claims.Read(intent.OperationId));
        }
        using var released = session.AcquireQualificationOperation(session.Generation);
    }

    private sealed class PppoeCreateQualificationStream(byte[] response, Action<int> afterSentence) : MemoryStream
    {
        private readonly MemoryStream incoming = new(response, writable: false);
        internal bool Closed { get; private set; }
        internal int Sentences { get; private set; }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) =>
            incoming.ReadAsync(buffer, token);
        public override Task FlushAsync(CancellationToken token)
        {
            afterSentence(++Sentences);
            return Task.CompletedTask;
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) { Closed = true; incoming.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
