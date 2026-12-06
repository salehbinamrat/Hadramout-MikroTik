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

    [Fact]
    [SupportedOSPlatform("windows")]
    public void ManagedPppoeJournalRejectsOldGenerationAfterEquivalentRestore()
    {
        using var file = new TestFile();
        string directory = Path.GetDirectoryName(file.Path)!;
        string root = Path.Combine(directory, "managed");
        Directory.CreateDirectory(root);
        string backup = Path.Combine(directory, "equivalent.hmk");
        string precaution = Path.Combine(directory, "precaution.hmk");
        byte[] password = "synthetic-backup-password"u8.ToArray();
        Guid previous;
        PppoeDisableJournalRow retained;
        ManagedPppoeDisableJournal previousJournal;
        using (var session = ManagedDatabase.OpenSession(root))
        {
            previous = session.Generation;
            previousJournal = new ManagedPppoeDisableJournal(session);
            var intent = PppoeJournalIntent(SeedPppoeJournalRouter(session.DatabasePath));
            var prepared = previousJournal.Prepare(previous, intent);
            Assert.True(previousJournal.TryAdvance(previous, prepared, PppoeDisableIntentState.DispatchStarted));
            retained = previousJournal.Read(previous, prepared.OperationId)!;
            EncryptedDatabaseBackup.Create(session.DatabasePath, backup, password);
        }
        var restored = ManagedDatabase.ActivateRestore(root, previous, backup, precaution,
            password, password, allowUnavailableCredentials: false);
        Assert.NotEqual(previous, restored.Generation);
        using var reopened = ManagedDatabase.OpenSession(root);
        var journal = new ManagedPppoeDisableJournal(reopened);
        Assert.Equal(restored.Generation, reopened.Generation);
        Assert.Throws<ObjectDisposedException>(() => previousJournal.Read(previous, retained.OperationId));
        Assert.Throws<InvalidOperationException>(() => journal.Read(previous, retained.OperationId));
        Assert.Throws<InvalidOperationException>(() => journal.TryAdvance(previous, retained,
            PppoeDisableIntentState.Indeterminate));
        Assert.Equal(retained, journal.Read(reopened.Generation, retained.OperationId));
        Assert.True(journal.TryAdvance(reopened.Generation, retained, PppoeDisableIntentState.Indeterminate));
        Assert.Equal(PppoeDisableIntentState.Indeterminate,
            journal.Read(reopened.Generation, retained.OperationId)!.State);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void ManagedPppoeJournalRejectsPreviousGenerationAfterRestore()
    {
        using var file = new TestFile();
        string directory = Path.GetDirectoryName(file.Path)!;
        string root = Path.Combine(directory, "managed");
        Directory.CreateDirectory(root);
        string backup = Path.Combine(directory, "journal.hmk");
        string precaution = Path.Combine(directory, "precaution.hmk");
        byte[] password = "synthetic-journal-backup-password"u8.ToArray();
        Guid previous;
        PppoeDisableJournalRow retained;
        using (var session = ManagedDatabase.OpenSession(root))
        {
            previous = session.Generation;
            var journal = new ManagedPppoeDisableJournal(session);
            var intent = PppoeJournalIntent(SeedPppoeJournalRouter(session.DatabasePath));
            var row = journal.Prepare(previous, intent);
            Assert.True(journal.TryAdvance(previous, row, PppoeDisableIntentState.DispatchStarted));
            retained = journal.Read(previous, row.OperationId)!;
            EncryptedDatabaseBackup.Create(session.DatabasePath, backup, password);
        }
        var restored = ManagedDatabase.ActivateRestore(root, previous, backup, precaution,
            password, password, allowUnavailableCredentials: false);
        Assert.NotEqual(previous, restored.Generation);
        using var reopened = ManagedDatabase.OpenSession(root);
        var current = new ManagedPppoeDisableJournal(reopened);
        Assert.Equal(restored.Generation, reopened.Generation);
        Assert.Throws<InvalidOperationException>(() => current.Read(previous, retained.OperationId));
        Assert.Throws<InvalidOperationException>(() => current.TryAdvance(previous, retained,
            PppoeDisableIntentState.Indeterminate));
        Assert.Equal(retained, current.Read(reopened.Generation, retained.OperationId));
        Assert.True(current.TryAdvance(reopened.Generation, retained, PppoeDisableIntentState.Indeterminate));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void ManagedPppoeJournalReleasesAdmissionAfterFailedTransition()
    {
        using var file = new TestFile();
        string root = Path.GetDirectoryName(file.Path)!;
        using var session = ManagedDatabase.OpenSession(root);
        var journal = new ManagedPppoeDisableJournal(session);
        var intent = PppoeJournalIntent(SeedPppoeJournalRouter(session.DatabasePath));
        var row = journal.Prepare(session.Generation, intent);
        Assert.Throws<InvalidOperationException>(() => journal.TryAdvance(session.Generation,
            row, PppoeDisableIntentState.Acknowledged));
        Assert.Equal(row, journal.Read(session.Generation, row.OperationId));
        Assert.True(journal.TryAdvance(session.Generation, row, PppoeDisableIntentState.DispatchStarted));
        using var released = session.AcquireQualificationOperation(session.Generation);
    }
}
