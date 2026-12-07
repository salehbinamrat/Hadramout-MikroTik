using System.Runtime.Versioning;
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
    [InlineData("recovery")]
    [InlineData("absent")]
    [InlineData("late-receipt")]
    [InlineData("late-receipt-absent")]
    [InlineData("wrong-claim")]
    [InlineData("wrong-generation")]
    [InlineData("busy")]
    [InlineData("cancel-before")]
    [InlineData("cancel-during")]
    [InlineData("unsupported")]
    [InlineData("eof")]
    [InlineData("storage-failure")]
    [InlineData("invalid-timeout")]
    [SupportedOSPlatform("windows")]
    public async Task ManagedPppoeReviewPreservesExactEvidenceAndClosesStream(string scenario)
    {
        using var file = new TestFile();
        using var session = ManagedDatabase.OpenSession(Path.GetDirectoryName(file.Path)!);
        string path = session.DatabasePath;
        var claim = SeedPppoeAcknowledgementClaim(path);
        var store = new PppoeCreateAcknowledgementStore(path);
        var receipt = new PppoeCreateWireReceipt(claim, PppoeCreateWireOutcome.Acknowledged,
            scenario == "bare" || scenario.StartsWith("late-receipt") ? null : "*A1");
        bool hasReceipt = scenario is "v6" or "v7" or "bare" or "storage-failure";
        if (hasReceipt) store.Record(receipt);
        if (scenario == "storage-failure")
        {
            using var c = DatabaseStore.OpenExisting(path);
            Execute(c, "CREATE TRIGGER synthetic_review_failure BEFORE INSERT ON pppoe_create_observations BEGIN SELECT RAISE(ABORT,'synthetic'); END;");
        }
        using var response = new MemoryStream();
        async Task Sentence(params string[] words) => await RouterOsWireCodec.WriteSentenceAsync(response,
            words.Select(x => (ReadOnlyMemory<byte>)Encoding.UTF8.GetBytes(x)).ToArray(), default);
        string version = scenario switch { "v7" => "7.20.1", "unsupported" => "5.26", _ => "6.49.23" };
        await Sentence("!re", "=version=" + version);
        await Sentence("!done");
        bool absent = scenario is "absent" or "late-receipt-absent";
        for (int sample = 0; sample < 2; sample++)
        {
            if (!absent)
                await Sentence("!re", "=.id=*A1", "=name=" + claim.Intent.Username,
                    "=profile=" + claim.Intent.ExpectedProfile.Name, "=service=pppoe",
                    "=disabled=yes", "=comment=" + PppoeCreateWire.CorrelationMarker(claim));
            await Sentence("!done");
            if (absent) continue;
            var p = claim.Intent.ExpectedProfile;
            var fields = new List<string> { "!re", "=.id=" + p.RemoteId, "=name=" + p.Name };
            if (p.RateLimitRaw is not null) fields.Add("=rate-limit=" + p.RateLimitRaw);
            if (p.OnlyOneRaw is not null) fields.Add("=only-one=" + p.OnlyOneRaw);
            if (p.SessionTimeoutRaw is not null) fields.Add("=session-timeout=" + p.SessionTimeoutRaw);
            if (p.IdleTimeoutRaw is not null) fields.Add("=idle-timeout=" + p.IdleTimeoutRaw);
            await Sentence(fields.ToArray());
            await Sentence("!done");
            await Sentence("!done");
        }
        var incoming = response.ToArray();
        if (scenario == "eof") incoming = incoming[..^1];
        using var cancel = new CancellationTokenSource();
        if (scenario == "cancel-before") cancel.Cancel();
        int started = 0;
        var stream = new PppoeReviewTestStream(incoming, () =>
        {
            started++;
            Assert.Throws<InvalidOperationException>(() => session.AcquireQualificationOperation(session.Generation));
            if (scenario.StartsWith("late-receipt")) store.Record(receipt);
            if (scenario == "cancel-during") cancel.Cancel();
        });
        var selected = scenario == "wrong-claim"
            ? PppoeCreateDispatchClaim.Claim(claim.Intent, claim.Intent, Guid.NewGuid(), []) : claim;
        var generation = scenario == "wrong-generation" ? Guid.NewGuid() : session.Generation;
        var service = new ManagedPppoeCreateReview(session);
        Task<PppoeDisabledQualification?> Review() => service.ReviewAsync(generation, selected,
            stream, scenario == "invalid-timeout" ? TimeSpan.Zero : TimeSpan.FromSeconds(15), cancel.Token);
        PppoeDisabledQualification? observed = null;
        if (scenario is "v6" or "v7" or "bare" or "recovery" or "absent")
        {
            observed = await Review();
            if (absent) Assert.Null(observed);
            else
            {
                Assert.NotNull(observed);
                Assert.Equal("*A1", observed.Account.RemoteId);
                Assert.Equal(hasReceipt && receipt.ReturnedId is not null, observed.Account.ReturnedIdMatched);
            }
        }
        else if (scenario == "busy")
        {
            using var lease = session.AcquireQualificationOperation(generation);
            await Assert.ThrowsAsync<InvalidOperationException>(Review);
        }
        else if (scenario is "cancel-before" or "cancel-during")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(Review);
        else if (scenario == "eof") await Assert.ThrowsAnyAsync<IOException>(Review);
        else if (scenario == "unsupported") await Assert.ThrowsAsync<NotSupportedException>(Review);
        else if (scenario == "invalid-timeout") await Assert.ThrowsAsync<ArgumentOutOfRangeException>(Review);
        else await Assert.ThrowsAsync<InvalidOperationException>(Review);
        Assert.True(stream.Closed);
        bool rejectedBeforeWire = scenario is "wrong-claim" or "wrong-generation" or "busy" or "cancel-before" or "invalid-timeout";
        Assert.Equal(rejectedBeforeWire ? 0 : 1, started);
        var evidence = store.ReadReviewState(claim);
        Assert.Equal(hasReceipt || scenario.StartsWith("late-receipt") ? receipt : null, evidence?.Acknowledgement);
        Assert.Equal(observed, evidence?.Observation);
        Assert.Equal(claim, new PppoeCreateClaimStore(path).Read(claim.Intent.OperationId));
        Assert.Throws<InvalidOperationException>(() => new PppoeCreateClaimStore(path).Claim(claim.Intent, Guid.NewGuid()));
        using var released = session.AcquireQualificationOperation(session.Generation);
    }

    private sealed class PppoeReviewTestStream(byte[] input, Action onFirstWrite) : MemoryStream
    {
        private readonly MemoryStream incoming = new(input, writable: false);
        private bool started;
        internal bool Closed { get; private set; }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) =>
            incoming.ReadAsync(buffer, token);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
        {
            if (!started) { started = true; onFirstWrite(); }
            return base.WriteAsync(buffer, token);
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) { Closed = true; incoming.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
