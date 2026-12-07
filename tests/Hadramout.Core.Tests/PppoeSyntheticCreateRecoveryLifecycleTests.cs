using System.Runtime.Versioning;
using System.Text;
using Hadramout.Infrastructure;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed partial class DatabaseDurabilityTests
{
    // Separate synthetic streams model an already authenticated creation
    // exchange and a later independent review. No TLS or physical router claim.
    [Theory]
    [InlineData("v6", "id")]
    [InlineData("v7", "bare")]
    [InlineData("v6", "lost-receipt")]
    [InlineData("v7", "receipt-storage-failure")]
    [InlineData("v6", "observation-storage-failure")]
    [InlineData("v7", "interrupted-review")]
    [SupportedOSPlatform("windows")]
    public async Task PppoeSyntheticCreateAndRecoveryPreserveConsumedHistory(string family, string scenario)
    {
        using var file = new TestFile();
        using var session = ManagedDatabase.OpenSession(Path.GetDirectoryName(file.Path)!);
        string path = session.DatabasePath;
        var target = OrdinaryApiTargetContract.Create(SeedPppoeJournalRouter(path), "192.168.1.1");
        Assert.True(new OrdinaryApiTargetStore(path).Enroll(target));
        var intent = new PppoeCreateIntentStore(path).Prepare(CreatePppoeIntent(target));
        var claims = new PppoeCreateClaimStore(path);
        var evidence = new PppoeCreateAcknowledgementStore(path);
        Guid id = Guid.NewGuid();
        var envelope = PppoeSubscriberCredential.Protect(session.Generation, intent, "synthetic=secret"u8);
        string version = family == "v6" ? "6.49.23" : "7.20.1";
        async Task Sentence(MemoryStream buffer, params string[] words) =>
            await RouterOsWireCodec.WriteSentenceAsync(buffer,
                words.Select(x => (ReadOnlyMemory<byte>)Encoding.UTF8.GetBytes(x)).ToArray(), default);
        async Task Version(MemoryStream buffer)
        {
            await Sentence(buffer, "!re", "=version=" + version);
            await Sentence(buffer, "!done");
        }
        async Task Profile(MemoryStream buffer)
        {
            var p = intent.ExpectedProfile;
            var fields = new List<string> { "!re", "=.id=" + p.RemoteId, "=name=" + p.Name };
            if (p.RateLimitRaw is not null) fields.Add("=rate-limit=" + p.RateLimitRaw);
            if (p.OnlyOneRaw is not null) fields.Add("=only-one=" + p.OnlyOneRaw);
            if (p.SessionTimeoutRaw is not null) fields.Add("=session-timeout=" + p.SessionTimeoutRaw);
            if (p.IdleTimeoutRaw is not null) fields.Add("=idle-timeout=" + p.IdleTimeoutRaw);
            await Sentence(buffer, fields.ToArray());
            await Sentence(buffer, "!done");
        }
        void SetFault(string table)
        {
            using var c = DatabaseStore.OpenExisting(path);
            Execute(c, $"CREATE TRIGGER synthetic_lifecycle_failure BEFORE INSERT ON {table} BEGIN SELECT RAISE(ABORT,'synthetic'); END;");
        }
        void ClearFault()
        {
            using var c = DatabaseStore.OpenExisting(path);
            Execute(c, "DROP TRIGGER synthetic_lifecycle_failure;");
        }
        using var createResponse = new MemoryStream();
        await Version(createResponse);
        await Sentence(createResponse, "!done");
        await Profile(createResponse);
        await Sentence(createResponse, "!done");
        await Profile(createResponse);
        await Sentence(createResponse, "!done");
        await Sentence(createResponse, "!done");
        if (scenario == "bare") await Sentence(createResponse, "!done");
        else if (scenario != "lost-receipt") await Sentence(createResponse, "!done", "=ret=*A1");
        if (scenario == "receipt-storage-failure") SetFault("pppoe_create_acknowledgements");
        var createStream = new PppoeCreateQualificationStream(createResponse.ToArray(), count =>
        {
            if (count == 8)
            {
                Assert.Equal(id, claims.Read(intent.OperationId)?.ClaimId);
                Assert.Null(evidence.Read(intent.OperationId));
            }
        });
        var creator = new ManagedPppoeCreateQualification(session);
        Task<PppoeCreateWireReceipt> Create(Stream stream) =>
            creator.CreateAsync(session.Generation, intent, id, envelope, stream, TimeSpan.FromSeconds(15));
        bool receiptExpected = scenario is not ("lost-receipt" or "receipt-storage-failure");
        if (scenario == "receipt-storage-failure")
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => Create(createStream));
            ClearFault();
        }
        else
        {
            var result = await Create(createStream);
            Assert.Equal(receiptExpected ? PppoeCreateWireOutcome.Acknowledged :
                PppoeCreateWireOutcome.Indeterminate, result.Outcome);
        }
        Assert.True(createStream.Closed);
        Assert.Equal(8, createStream.Sentences);
        var claim = Assert.IsType<PppoeCreateDispatchClaim>(claims.Read(intent.OperationId));
        Assert.Equal(id, claim.ClaimId);
        var originalReceipt = evidence.Read(intent.OperationId);
        Assert.Equal(receiptExpected, originalReceipt is not null);
        Assert.Null(evidence.ReadEvidence(intent.OperationId)?.Observation);
        async Task RejectReplay()
        {
            var replay = new PppoeCreateQualificationStream([], _ => throw new InvalidOperationException("Unexpected wire access."));
            await Assert.ThrowsAsync<InvalidOperationException>(() => Create(replay));
            Assert.True(replay.Closed);
            Assert.Equal(0, replay.Sentences);
            Assert.Equal(claim, claims.Read(intent.OperationId));
        }
        await RejectReplay();
        async Task<PppoeCreateQualificationStream> ReadStream(bool absent = false, bool interrupted = false)
        {
            using var buffer = new MemoryStream();
            await Version(buffer);
            for (int i = 0; i < 2; i++)
            {
                if (!absent)
                    await Sentence(buffer, "!re", "=.id=*A1", "=name=" + intent.Username,
                        "=profile=" + intent.ExpectedProfile.Name, "=service=pppoe", "=disabled=yes",
                        "=comment=" + PppoeCreateWire.CorrelationMarker(claim));
                await Sentence(buffer, "!done");
                if (absent) continue;
                await Profile(buffer);
                await Sentence(buffer, "!done");
            }
            var bytes = buffer.ToArray();
            if (interrupted) bytes = bytes[..^1];
            return new PppoeCreateQualificationStream(bytes, _ => { });
        }
        var reviewer = new ManagedPppoeCreateReview(session);
        Task<PppoeDisabledQualification?> Review(Stream stream) =>
            reviewer.ReviewAsync(session.Generation, claim, stream, TimeSpan.FromSeconds(15));
        var missing = await ReadStream(absent: true);
        Assert.Null(await Review(missing));
        Assert.True(missing.Closed);
        Assert.Equal(3, missing.Sentences);
        Assert.Null(evidence.ReadEvidence(intent.OperationId)?.Observation);
        await RejectReplay();
        if (scenario == "observation-storage-failure" || scenario == "interrupted-review")
        {
            bool fault = scenario == "observation-storage-failure";
            if (fault) SetFault("pppoe_create_observations");
            var failed = await ReadStream(interrupted: !fault);
            if (fault) await Assert.ThrowsAsync<InvalidOperationException>(() => Review(failed));
            else await Assert.ThrowsAnyAsync<IOException>(() => Review(failed));
            Assert.True(failed.Closed);
            if (fault) ClearFault();
            Assert.Equal(originalReceipt, evidence.Read(intent.OperationId));
            Assert.Null(evidence.ReadEvidence(intent.OperationId)?.Observation);
            await RejectReplay();
        }
        var positive = await ReadStream();
        var observed = Assert.IsType<PppoeDisabledQualification>(await Review(positive));
        Assert.True(positive.Closed);
        Assert.Equal(7, positive.Sentences);
        Assert.Equal("*A1", observed.Account.RemoteId);
        Assert.Equal(originalReceipt?.ReturnedId is not null, observed.Account.ReturnedIdMatched);
        var repeated = await ReadStream();
        Assert.Equal(observed, await Review(repeated));
        Assert.True(repeated.Closed);
        var stored = Assert.IsType<PppoeCreateEvidence>(
            new PppoeCreateAcknowledgementStore(path).ReadEvidence(intent.OperationId));
        Assert.Equal(originalReceipt, stored.Acknowledgement);
        Assert.Equal(observed, stored.Observation);
        if (!receiptExpected)
            Assert.Throws<InvalidOperationException>(() =>
                evidence.Record(new(claim, PppoeCreateWireOutcome.Acknowledged, "*A1")));
        await RejectReplay();
        using var released = session.AcquireQualificationOperation(session.Generation);
    }
}
