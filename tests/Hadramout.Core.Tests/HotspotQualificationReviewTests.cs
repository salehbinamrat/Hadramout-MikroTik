using System.Runtime.Versioning;
using System.Text;
using Hadramout.Core;
using Hadramout.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed partial class DatabaseDurabilityTests
{
    [Theory]
    [InlineData("ack-id")]
    [InlineData("ack-bare")]
    [InlineData("uncertain")]
    [InlineData("started")]
    [InlineData("absent")]
    [InlineData("wrong-id")]
    [InlineData("wrong-marker")]
    [InlineData("duplicate")]
    [InlineData("trap")]
    [InlineData("stale-before")]
    [InlineData("stale-during")]
    [InlineData("ack-during")]
    [InlineData("cancel-before")]
    [InlineData("cancel-during")]
    [InlineData("repeat")]
    [InlineData("recovery-conflict")]
    [InlineData("absence-after-positive")]
    [InlineData("absent-stale-during")]
    [InlineData("state-during")]
    [InlineData("eof")]
    [SupportedOSPlatform("windows")]
    public async Task HotspotQualificationReviewUsesOnlyExactReadbackAndPersistsSafeEvidence(string scenario)
    {
        using var file = new TestFile();
        Guid id = SeedReservation(file.Path, BackendKind.Hotspot);
        Guid router;
        using (var c = DatabaseStore.OpenExisting(file.Path))
        using (var db = Context(c)) router = db.Routers.Single().Id;
        EnrollIntentTarget(file.Path, router);
        var intent = new HotspotCreateIntentStore(file.Path).Prepare(id, "day");
        new HotspotVoucherCredentialStore(file.Path).SaveUsernameOnly(id);
        var journal = new HotspotCreateClaimStore(file.Path);
        using (var lease = journal.TryClaimForQualification(intent, "lab-server")) Assert.NotNull(lease);
        var scope = journal.ReadBoundScope(id);
        bool ack = scenario is "ack-id" or "ack-bare" or "wrong-id" or "repeat" or "absence-after-positive";
        string? returned = scenario == "ack-bare" ? null : "*AB";
        if (ack) Assert.True(journal.TryRecordAcknowledgement(scope, new(HotspotCreateWireOutcome.Acknowledged, returned)));
        if (scenario == "uncertain") Assert.True(journal.TryMarkIndeterminate(id));
        var expected = journal.ReadReviewScope(id);
        using var cancellation = new CancellationTokenSource();
        if (scenario == "cancel-before") cancellation.Cancel();
        if (scenario == "stale-before")
        {
            using var c = DatabaseStore.OpenExisting(file.Path);
            Execute(c, "UPDATE plans SET Name='changed';");
        }
        async Task<byte[]> Reply(bool absent, string remote = "*AB", string? marker = null, bool duplicate = false, bool trap = false)
        {
            using var output = new MemoryStream();
            async Task Sentence(string[] words) => await RouterOsWireCodec.WriteSentenceAsync(output,
                words.Select(x => (ReadOnlyMemory<byte>)Encoding.UTF8.GetBytes(x)).ToArray(), default);
            if (trap) await Sentence(["!trap"]);
            else for (int i = 0; i < 2; i++)
            {
                if (!absent)
                {
                    string[] row = ["!re", "=.id=" + remote, "=name=" + intent.Username, "=profile=day",
                        "=server=lab-server", "=disabled=yes", "=comment=" + (marker ?? "hmk-hotspot-create:" + id.ToString("N"))];
                    await Sentence(row);
                    if (duplicate) await Sentence(row);
                }
                await Sentence(["!done"]);
            }
            return output.ToArray();
        }

        var review = new HotspotQualificationReview(file.Path);
        Action? onRead = scenario switch
        {
            "stale-during" or "absent-stale-during" => () => { using var c = DatabaseStore.OpenExisting(file.Path); Execute(c, "UPDATE plans SET Name='changed';"); },
            "ack-during" => () => { Assert.True(journal.TryRecordAcknowledgement(scope, new(HotspotCreateWireOutcome.Acknowledged, "*AB"))); },
            "cancel-during" => cancellation.Cancel,
            "state-during" => () => { Assert.True(journal.TryMarkIndeterminate(id)); },
            _ => null
        };
        using var stream = new ReviewDuplex(scenario == "eof" ? [] : await Reply(scenario is "absent" or "absent-stale-during",
            scenario == "wrong-id" ? "*CD" : "*AB", scenario == "wrong-marker" ? "other" : null,
            scenario == "duplicate", scenario == "trap"), onRead);
        if (scenario is "stale-before" or "stale-during" or "ack-during" or "absent-stale-during" or "state-during")
            await Assert.ThrowsAsync<InvalidOperationException>(() => review.ReviewOnceAsync(expected, stream, cancellation.Token));
        else if (scenario is "wrong-id" or "wrong-marker" or "duplicate" or "trap")
            await Assert.ThrowsAsync<InvalidDataException>(() => review.ReviewOnceAsync(expected, stream, cancellation.Token));
        else if (scenario == "eof")
            await Assert.ThrowsAnyAsync<IOException>(() => review.ReviewOnceAsync(expected, stream, cancellation.Token));
        else if (scenario is "cancel-before" or "cancel-during")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => review.ReviewOnceAsync(expected, stream, cancellation.Token));
        else
        {
            var result = await review.ReviewOnceAsync(expected, stream, cancellation.Token);
            Assert.Equal(scenario == "absent" ? HotspotReviewOutcome.NoVisibleMatch :
                ack ? HotspotReviewOutcome.ObservationRecorded : HotspotReviewOutcome.RecoveryRecorded, result);
            if (scenario != "absent")
            {
                Assert.Equal(ack ? "*AB" : null, journal.ReadDisabledObservationId(id));
                Assert.Equal(ack ? null : "*AB", journal.ReadCreationRecovery(id)?.RemoteId);
            }
            using var capture = new MemoryStream(stream.ToArray());
            for (int i = 0; i < 2; i++)
            {
                var sent = await RouterOsWireCodec.ReadSentenceAsync(capture, default);
                Assert.Equal(new[] { "/ip/hotspot/user/print",
                    "=.proplist=.id,name,profile,server,disabled,comment", "?name=" + intent.Username },
                    sent.Select(x => Encoding.UTF8.GetString(x)).ToArray());
            }
            Assert.Equal(capture.Length, capture.Position);
            if (scenario is "repeat" or "absence-after-positive" or "recovery-conflict")
            {
                using var another = new ReviewDuplex(await Reply(scenario == "absence-after-positive",
                    scenario == "recovery-conflict" ? "*CD" : "*AB"));
                if (scenario == "recovery-conflict")
                    await Assert.ThrowsAsync<InvalidOperationException>(() => review.ReviewOnceAsync(expected, another, default));
                else
                    Assert.Equal(scenario == "repeat" ? HotspotReviewOutcome.ExistingObservationMatched :
                        HotspotReviewOutcome.NoVisibleMatch, await review.ReviewOnceAsync(expected, another, default));
                Assert.True(another.Closed);
                Assert.Equal(ack ? "*AB" : null, journal.ReadDisabledObservationId(id));
                Assert.Equal(ack ? null : "*AB", journal.ReadCreationRecovery(id)?.RemoteId);
            }
        }
        Assert.True(stream.Closed);
        if (scenario is "stale-before" or "cancel-before") Assert.Empty(stream.ToArray());
        if (scenario is "absent" or "wrong-id" or "wrong-marker" or "duplicate" or "trap" or
            "stale-before" or "stale-during" or "ack-during" or "cancel-before" or "cancel-during" or
            "absent-stale-during" or "state-during" or "eof")
        {
            Assert.Null(journal.ReadDisabledObservationId(id));
            Assert.Null(journal.ReadCreationRecovery(id));
        }
        Assert.NotNull(journal.Read(id));
        Assert.Null(journal.TryClaimForQualification(intent, "lab-server"));
        if (!ack && scenario != "ack-during") Assert.Null(journal.ReadAcknowledgement(id));
    }

    private sealed class ReviewDuplex(byte[] response, Action? onRead = null) : MemoryStream
    {
        private readonly MemoryStream input = new(response, writable: false);
        private Action? callback = onRead;
        internal bool Closed { get; private set; }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Interlocked.Exchange(ref callback, null)?.Invoke();
            return input.ReadAsync(buffer, cancellationToken);
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) { Closed = true; input.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
