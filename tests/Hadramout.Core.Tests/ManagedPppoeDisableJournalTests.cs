using System.Runtime.Versioning;
using Hadramout.Infrastructure;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed partial class DatabaseDurabilityTests
{
    [Theory]
    [InlineData("prepare")]
    [InlineData("read")]
    [InlineData("advance")]
    [InlineData("stale")]
    [InlineData("wrong-generation")]
    [InlineData("empty-generation")]
    [InlineData("disposed")]
    [InlineData("busy")]
    [InlineData("cancelled")]
    [InlineData("missing-operation")]
    [InlineData("scope-mismatch")]
    [SupportedOSPlatform("windows")]
    public void ManagedPppoeJournalEnforcesActiveGenerationAndAdmission(string scenario)
    {
        using var file = new TestFile();
        string root = Path.GetDirectoryName(file.Path)!;
        using var session = ManagedDatabase.OpenSession(root);
        Guid generation = session.Generation;
        var intent = PppoeJournalIntent(SeedPppoeJournalRouter(session.DatabasePath));
        var raw = new PppoeDisableJournalStore(session.DatabasePath);
        var journal = new ManagedPppoeDisableJournal(session);
        if (scenario == "prepare")
        {
            var row = journal.Prepare(generation, intent);
            Assert.Equal(row, raw.Read(intent.OperationId));
            Assert.Equal(row, journal.Prepare(generation, intent));
        }
        else if (scenario == "read")
        {
            var row = raw.Prepare(intent);
            Assert.Equal(row, journal.Read(generation, intent.OperationId));
        }
        else if (scenario is "advance" or "stale" or "scope-mismatch")
        {
            var row = raw.Prepare(intent);
            if (scenario == "scope-mismatch")
                Assert.Throws<InvalidOperationException>(() => journal.TryAdvance(generation,
                    row with { Host = "192.168.1.2" }, PppoeDisableIntentState.DispatchStarted));
            else
            {
                Assert.True(journal.TryAdvance(generation, row, PppoeDisableIntentState.DispatchStarted));
                var started = journal.Read(generation, row.OperationId)!;
                Assert.Equal(PppoeDisableIntentState.DispatchStarted, started.State);
                if (scenario == "stale")
                    Assert.False(journal.TryAdvance(generation, row, PppoeDisableIntentState.DispatchStarted));
                else
                    Assert.True(journal.TryAdvance(generation, started, PppoeDisableIntentState.Indeterminate));
            }
        }
        else if (scenario == "missing-operation")
            Assert.Null(journal.Read(generation, intent.OperationId));
        else if (scenario == "disposed")
        {
            session.Dispose();
            Assert.Throws<ObjectDisposedException>(() => journal.Prepare(generation, intent));
            Assert.Throws<ObjectDisposedException>(() => journal.Read(generation, intent.OperationId));
            Assert.Throws<ObjectDisposedException>(() => journal.TryAdvance(generation,
                PppoeDisableJournalRow.FromIntent(intent), PppoeDisableIntentState.DispatchStarted));
            using var reopened = ManagedDatabase.OpenSession(root);
            Assert.Equal(generation, reopened.Generation);
            Assert.Null(raw.Read(intent.OperationId));
            return;
        }
        else if (scenario == "busy")
        {
            using var lease = session.AcquireQualificationOperation(generation);
            Assert.Throws<InvalidOperationException>(() => journal.Prepare(generation, intent));
            Assert.Throws<InvalidOperationException>(() => journal.Read(generation, intent.OperationId));
            Assert.Throws<InvalidOperationException>(() => journal.TryAdvance(generation,
                PppoeDisableJournalRow.FromIntent(intent), PppoeDisableIntentState.DispatchStarted));
            Assert.Null(raw.Read(intent.OperationId));
        }
        else if (scenario == "cancelled")
        {
            using var cancel = new CancellationTokenSource();
            cancel.Cancel();
            Assert.ThrowsAny<OperationCanceledException>(() => journal.Prepare(generation, intent, cancel.Token));
            Assert.ThrowsAny<OperationCanceledException>(() => journal.Read(generation, intent.OperationId, cancel.Token));
            Assert.ThrowsAny<OperationCanceledException>(() => journal.TryAdvance(generation,
                PppoeDisableJournalRow.FromIntent(intent), PppoeDisableIntentState.DispatchStarted, cancel.Token));
            Assert.Null(raw.Read(intent.OperationId));
        }
        else
        {
            Guid wrong = scenario == "empty-generation" ? Guid.Empty : Guid.NewGuid();
            Assert.Throws<InvalidOperationException>(() => journal.Prepare(wrong, intent));
            Assert.Throws<InvalidOperationException>(() => journal.Read(wrong, intent.OperationId));
            Assert.Throws<InvalidOperationException>(() => journal.TryAdvance(wrong,
                PppoeDisableJournalRow.FromIntent(intent), PppoeDisableIntentState.DispatchStarted));
            Assert.Null(raw.Read(intent.OperationId));
        }
        using var released = session.AcquireQualificationOperation(generation);
    }
}
