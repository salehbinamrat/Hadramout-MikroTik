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
    [InlineData("exclusive")]
    [InlineData("deferred-dispose")]
    [InlineData("wrong-generation")]
    [InlineData("disposed")]
    [SupportedOSPlatform("windows")]
    public void ManagedQualificationLeaseRetainsExactGeneration(string scenario)
    {
        using var file = new TestFile();
        string root = Path.GetDirectoryName(file.Path)!;
        using var session = ManagedDatabase.OpenSession(root);
        Guid generation = session.Generation;
        if (scenario == "wrong-generation")
        {
            Assert.Throws<InvalidOperationException>(() => session.AcquireQualificationOperation(Guid.NewGuid()));
            using var accepted = session.AcquireQualificationOperation(generation);
            return;
        }
        if (scenario == "disposed")
        {
            session.Dispose();
            Assert.Throws<ObjectDisposedException>(() => session.AcquireQualificationOperation(generation));
            using var reopened = ManagedDatabase.OpenSession(root);
            Assert.Equal(generation, reopened.Generation);
            return;
        }
        using var lease = session.AcquireQualificationOperation(generation);
        Assert.Throws<InvalidOperationException>(() => session.AcquireQualificationOperation(generation));
        Assert.ThrowsAny<IOException>(() => ManagedDatabase.OpenSession(root));
        if (scenario == "deferred-dispose")
        {
            session.Dispose();
            Assert.Throws<ObjectDisposedException>(() => session.AcquireQualificationOperation(generation));
            Assert.ThrowsAny<IOException>(() => ManagedDatabase.OpenSession(root));
            lease.Dispose();
            lease.Dispose();
            using var reopened = ManagedDatabase.OpenSession(root);
            Assert.Equal(generation, reopened.Generation);
        }
        else
        {
            lease.Dispose();
            using var second = session.AcquireQualificationOperation(generation);
            lease.Dispose(); // Old lease cannot release a new operation.
            Assert.Throws<InvalidOperationException>(() => session.AcquireQualificationOperation(generation));
        }
    }

    [Theory]
    [InlineData("review")]
    [InlineData("dispose-during-review")]
    [InlineData("create-blocked")]
    [InlineData("wrong-generation")]
    [InlineData("invalid-timeout")]
    [InlineData("busy")]
    [InlineData("cancel-before")]
    [InlineData("deadline")]
    [InlineData("eof")]
    [SupportedOSPlatform("windows")]
    public async Task ManagedHotspotQualificationEnforcesAdmissionAndCleanup(string scenario)
    {
        using var file = new TestFile();
        string root = Path.GetDirectoryName(file.Path)!;
        using var session = ManagedDatabase.OpenSession(root);
        Guid generation = session.Generation;
        string path = session.DatabasePath;
        Guid id = SeedReservation(path, BackendKind.Hotspot);
        Guid router;
        using (var c = DatabaseStore.OpenExisting(path))
        using (var db = Context(c)) router = db.Routers.Single().Id;
        EnrollIntentTarget(path, router);
        var intent = new HotspotCreateIntentStore(path).Prepare(id, "day");
        new HotspotVoucherCredentialStore(path).SaveUsernameOnly(id);
        var journal = new HotspotCreateClaimStore(path);
        bool create = scenario == "create-blocked";
        if (!create)
        {
            using var credential = journal.TryClaimForQualification(intent, "lab-server");
            Assert.NotNull(credential);
        }
        var service = new ManagedHotspotQualification(session);
        using var response = new MemoryStream();
        async Task Sentence(params string[] words) => await RouterOsWireCodec.WriteSentenceAsync(response,
            words.Select(x => (ReadOnlyMemory<byte>)Encoding.UTF8.GetBytes(x)).ToArray(), default);
        if (create) await Sentence("!done");
        else if (scenario != "eof")
            for (int i = 0; i < 2; i++)
            {
                await Sentence("!re", "=.id=*AB", "=name=" + intent.Username, "=profile=day", "=server=lab-server",
                    "=disabled=yes", "=comment=hmk-hotspot-create:" + id.ToString("N"));
                await Sentence("!done");
            }
        var stream = new ReviewDuplex(response.ToArray(), () =>
        {
            Assert.Throws<InvalidOperationException>(() => session.AcquireQualificationOperation(generation));
            Assert.ThrowsAny<IOException>(() => ManagedDatabase.OpenSession(root));
            if (scenario == "dispose-during-review")
            {
                session.Dispose();
                Assert.ThrowsAny<IOException>(() => ManagedDatabase.OpenSession(root));
            }
        });
        using (stream)
        using (var cancellation = new CancellationTokenSource())
        {
            TimeSpan timeout = TimeSpan.FromSeconds(15);
            if (create)
                Assert.Equal(HotspotQualificationCreateOutcome.PreflightBlocked,
                    await service.CreateOnceAsync(generation, intent, "lab-server", stream, timeout));
            else
            {
                var scope = journal.ReadReviewScope(id);
                if (scenario == "deadline")
                {
                    // The stream stalls cooperatively until the shared deadline.
                    using var stalled = new QualificationStallStream();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                        service.ReviewOnceAsync(generation, scope, stalled, TimeSpan.FromMilliseconds(250)));
                    Assert.True(stalled.Closed);
                }
                else if (scenario == "wrong-generation")
                    await Assert.ThrowsAsync<InvalidOperationException>(() =>
                        service.ReviewOnceAsync(Guid.NewGuid(), scope, stream, timeout));
                else if (scenario == "invalid-timeout")
                    await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                        service.ReviewOnceAsync(generation, scope, stream, TimeSpan.Zero));
                else if (scenario == "busy")
                {
                    using var held = session.AcquireQualificationOperation(generation);
                    await Assert.ThrowsAsync<InvalidOperationException>(() =>
                        service.ReviewOnceAsync(generation, scope, stream, timeout));
                }
                else if (scenario == "cancel-before")
                {
                    cancellation.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                        service.ReviewOnceAsync(generation, scope, stream, timeout, cancellation.Token));
                }
                else if (scenario == "eof")
                    await Assert.ThrowsAnyAsync<IOException>(() =>
                        service.ReviewOnceAsync(generation, scope, stream, timeout));
                else
                    Assert.Equal(HotspotReviewOutcome.RecoveryRecorded,
                        await service.ReviewOnceAsync(generation, scope, stream, timeout));
            }
            if (scenario != "deadline") Assert.True(stream.Closed);
            if (scenario is "wrong-generation" or "invalid-timeout" or "busy" or "cancel-before")
                Assert.Empty(stream.ToArray());
            Assert.Equal(scenario is "review" or "dispose-during-review" ? "*AB" : null,
                journal.ReadCreationRecovery(id)?.RemoteId);
            Assert.Null(journal.ReadAcknowledgement(id));
            if (create) Assert.Null(journal.Read(id));
        }
        if (scenario == "dispose-during-review")
        {
            using var reopened = ManagedDatabase.OpenSession(root);
            Assert.Equal(generation, reopened.Generation);
        }
        else
        {
            using var released = session.AcquireQualificationOperation(generation);
        }
    }

    private sealed class QualificationStallStream : MemoryStream
    {
        internal bool Closed { get; private set; }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) Closed = true;
            base.Dispose(disposing);
        }
    }
}
