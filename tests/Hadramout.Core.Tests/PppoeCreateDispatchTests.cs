using Hadramout.Infrastructure;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed partial class DatabaseDurabilityTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CreateDispatchClaimIsOneShotAcrossReopenAndMigration(bool migrate)
    {
        using var file = new TestFile();
        var target = OrdinaryApiTargetContract.Create(SeedPppoeJournalRouter(file.Path), "192.168.1.1");
        Assert.True(new OrdinaryApiTargetStore(file.Path).Enroll(target));
        var intent = new PppoeCreateIntentStore(file.Path).Prepare(CreatePppoeIntent(target));
        if (migrate)
        {
            using var c = DatabaseStore.OpenExisting(file.Path);
            RecreateLegacyFixture(c, 39);
        }
        using (var c = DatabaseStore.OpenExisting(file.Path)) { }
        var store = new PppoeCreateDispatchStore(file.Path);
        Assert.Null(store.Read(intent.OperationId));
        Assert.True(store.TryClaim(intent));
        Assert.Equal(PppoeCreateDispatchState.Claimed, new PppoeCreateDispatchStore(file.Path).Read(intent.OperationId));
        Assert.False(store.TryClaim(intent));
        Assert.True(store.MarkIndeterminate(intent));
        Assert.False(store.MarkIndeterminate(intent));
        Assert.False(store.TryClaim(intent));
        Assert.Equal(PppoeCreateDispatchState.Indeterminate, new PppoeCreateDispatchStore(file.Path).Read(intent.OperationId));
    }

    [Fact]
    public void CreateDispatchClaimHasExactlyOneConcurrentWinner()
    {
        using var file = new TestFile();
        var target = OrdinaryApiTargetContract.Create(SeedPppoeJournalRouter(file.Path), "192.168.1.1");
        Assert.True(new OrdinaryApiTargetStore(file.Path).Enroll(target));
        var intent = new PppoeCreateIntentStore(file.Path).Prepare(CreatePppoeIntent(target));
        int wins = 0;
        Parallel.For(0, 4, _ =>
        {
            if (new PppoeCreateDispatchStore(file.Path).TryClaim(intent)) Interlocked.Increment(ref wins);
        });
        Assert.Equal(1, wins);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("changed-name")]
    [InlineData("changed-profile")]
    [InlineData("changed-target")]
    [InlineData("no-claim")]
    [InlineData("cancel")]
    public void CreateDispatchRejectsInvalidScopeOrCancellation(string scenario)
    {
        using var file = new TestFile();
        var target = OrdinaryApiTargetContract.Create(SeedPppoeJournalRouter(file.Path), "192.168.1.1");
        Assert.True(new OrdinaryApiTargetStore(file.Path).Enroll(target));
        var intent = CreatePppoeIntent(target);
        if (scenario != "missing") new PppoeCreateIntentStore(file.Path).Prepare(intent);
        var candidate = scenario switch
        {
            "changed-name" => CreatePppoeIntent(target, "other-user", intent.OperationId),
            "changed-target" => CreatePppoeIntent(OrdinaryApiTargetContract.Create(target.RouterId, target.Host, 9000),
                operation: intent.OperationId),
            "changed-profile" => PppoeCreateIntent.Prepare(intent.OperationId, target, intent.Username, "other-plan",
                new(PppoeCreatePreflightState.NoVisibleLocalConflict,
                    intent.ExpectedProfile with { Name = "other-plan" }, intent.Username, target)),
            _ => intent
        };
        var store = new PppoeCreateDispatchStore(file.Path);
        using var cancel = new CancellationTokenSource();
        if (scenario == "cancel")
        {
            cancel.Cancel();
            Assert.ThrowsAny<OperationCanceledException>(() => store.TryClaim(candidate, cancel.Token));
        }
        else if (scenario == "no-claim")
            Assert.Throws<InvalidOperationException>(() => store.MarkIndeterminate(candidate));
        else Assert.Throws<InvalidOperationException>(() => store.TryClaim(candidate));
        Assert.Null(store.Read(intent.OperationId));
    }

    [Theory]
    [InlineData("DELETE FROM pppoe_create_dispatch;")]
    [InlineData("UPDATE pppoe_create_dispatch SET State=1;")]
    [InlineData("INSERT OR REPLACE INTO pppoe_create_dispatch SELECT * FROM pppoe_create_dispatch;")]
    [InlineData("UPDATE pppoe_create_dispatch SET State=3;")]
    public void CreateDispatchSqlGuardsPreventReopeningHistory(string sql)
    {
        using var file = new TestFile();
        var target = OrdinaryApiTargetContract.Create(SeedPppoeJournalRouter(file.Path), "192.168.1.1");
        Assert.True(new OrdinaryApiTargetStore(file.Path).Enroll(target));
        var intent = new PppoeCreateIntentStore(file.Path).Prepare(CreatePppoeIntent(target));
        var store = new PppoeCreateDispatchStore(file.Path);
        Assert.True(store.TryClaim(intent));
        Assert.True(store.MarkIndeterminate(intent));
        using (var c = DatabaseStore.OpenExisting(file.Path))
            Assert.Throws<SqliteException>(() => Execute(c, sql));
        Assert.Equal(PppoeCreateDispatchState.Indeterminate, store.Read(intent.OperationId));
    }

    [Fact]
    public void CreateDispatchRestoreCannotLoseOrRewindClaim()
    {
        using var file = new TestFile();
        using var before = new TestFile();
        using var claimed = new TestFile();
        using var after = new TestFile();
        var target = OrdinaryApiTargetContract.Create(SeedPppoeJournalRouter(file.Path), "192.168.1.1");
        Assert.True(new OrdinaryApiTargetStore(file.Path).Enroll(target));
        var intent = new PppoeCreateIntentStore(file.Path).Prepare(CreatePppoeIntent(target));
        using (var c = DatabaseStore.OpenExisting(file.Path))
        using (var copy = before.OpenRaw()) c.BackupDatabase(copy);
        var store = new PppoeCreateDispatchStore(file.Path);
        Assert.True(store.TryClaim(intent));
        using (var c = DatabaseStore.OpenExisting(file.Path))
        using (var copy = claimed.OpenRaw()) c.BackupDatabase(copy);
        Assert.True(store.MarkIndeterminate(intent));
        using (var c = DatabaseStore.OpenExisting(file.Path))
        using (var copy = after.OpenRaw()) c.BackupDatabase(copy);
        PppoeCreateDispatchStore.RequireEquivalentForRestore(file.Path, after.Path);
        Assert.Throws<InvalidOperationException>(() =>
            PppoeCreateDispatchStore.RequireEquivalentForRestore(file.Path, before.Path));
        Assert.Throws<InvalidOperationException>(() =>
            PppoeCreateDispatchStore.RequireEquivalentForRestore(file.Path, claimed.Path));
        using var damaged = DatabaseStore.OpenExisting(after.Path);
        Execute(damaged, "DROP TRIGGER pppoe_create_dispatch_no_delete;");
        Assert.Throws<InvalidDataException>(() => DatabaseBackup.ValidateConnection(damaged, true));
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void ManagedCreateDispatchRestoreCannotReopenClaim()
    {
        using var root = new TestFile();
        string directory = Path.GetDirectoryName(root.Path)!;
        string managed = Path.Combine(directory, "managed");
        Directory.CreateDirectory(managed);
        string backup = Path.Combine(directory, "before.hmk");
        string precaution = Path.Combine(directory, "precaution.hmk");
        byte[] password = "synthetic-backup-password"u8.ToArray();
        Guid generation;
        PppoeCreateIntent intent;
        using (var session = ManagedDatabase.OpenSession(managed))
        {
            generation = session.Generation;
            var target = OrdinaryApiTargetContract.Create(SeedPppoeJournalRouter(session.DatabasePath), "192.168.1.1");
            Assert.True(new OrdinaryApiTargetStore(session.DatabasePath).Enroll(target));
            intent = new PppoeCreateIntentStore(session.DatabasePath).Prepare(CreatePppoeIntent(target));
            EncryptedDatabaseBackup.Create(session.DatabasePath, backup, password);
            Assert.True(new PppoeCreateDispatchStore(session.DatabasePath).TryClaim(intent));
        }
        Assert.Throws<InvalidOperationException>(() => ManagedDatabase.ActivateRestore(managed, generation,
            backup, precaution, password, password, allowUnavailableCredentials: false));
        using var reopened = ManagedDatabase.OpenSession(managed);
        Assert.Equal(generation, reopened.Generation);
        var store = new PppoeCreateDispatchStore(reopened.DatabasePath);
        Assert.Equal(PppoeCreateDispatchState.Claimed, store.Read(intent.OperationId));
        Assert.False(store.TryClaim(intent));
    }

    [Fact]
    public void CreateDispatchCancellationCannotReopenConsumedClaim()
    {
        using var file = new TestFile();
        var target = OrdinaryApiTargetContract.Create(SeedPppoeJournalRouter(file.Path), "192.168.1.1");
        Assert.True(new OrdinaryApiTargetStore(file.Path).Enroll(target));
        var intent = new PppoeCreateIntentStore(file.Path).Prepare(CreatePppoeIntent(target));
        var store = new PppoeCreateDispatchStore(file.Path);
        Assert.True(store.TryClaim(intent));
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => store.MarkIndeterminate(intent, cancel.Token));
        Assert.Equal(PppoeCreateDispatchState.Claimed, store.Read(intent.OperationId));
        Assert.False(store.TryClaim(intent));
        Assert.True(store.MarkIndeterminate(intent));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CreateDispatchRejectsOrphanOrInitialIndeterminate(bool orphan)
    {
        using var file = new TestFile();
        var target = OrdinaryApiTargetContract.Create(SeedPppoeJournalRouter(file.Path), "192.168.1.1");
        Assert.True(new OrdinaryApiTargetStore(file.Path).Enroll(target));
        var intent = new PppoeCreateIntentStore(file.Path).Prepare(CreatePppoeIntent(target));
        using var c = DatabaseStore.OpenExisting(file.Path);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT INTO pppoe_create_dispatch(OperationId,State) VALUES($id,$state);";
        cmd.Parameters.AddWithValue("$id", orphan ? Guid.NewGuid() : intent.OperationId);
        cmd.Parameters.AddWithValue("$state", orphan ? 1 : 2);
        Assert.Throws<SqliteException>(() => cmd.ExecuteNonQuery());
        Assert.Null(new PppoeCreateDispatchStore(file.Path).Read(intent.OperationId));
    }

    [Fact]
    public void CreateDispatchFailedInsertDoesNotConsumeClaim()
    {
        using var file = new TestFile();
        var target = OrdinaryApiTargetContract.Create(SeedPppoeJournalRouter(file.Path), "192.168.1.1");
        Assert.True(new OrdinaryApiTargetStore(file.Path).Enroll(target));
        var intent = new PppoeCreateIntentStore(file.Path).Prepare(CreatePppoeIntent(target));
        var store = new PppoeCreateDispatchStore(file.Path);
        using (var c = DatabaseStore.OpenExisting(file.Path))
            Execute(c, "CREATE TRIGGER synthetic_dispatch_failure BEFORE INSERT ON pppoe_create_dispatch BEGIN SELECT RAISE(ABORT,'synthetic failure'); END;");
        Assert.Throws<SqliteException>(() => store.TryClaim(intent));
        Assert.Null(store.Read(intent.OperationId));
        using (var c = DatabaseStore.OpenExisting(file.Path))
            Execute(c, "DROP TRIGGER synthetic_dispatch_failure;");
        Assert.True(store.TryClaim(intent));
        Assert.False(store.TryClaim(intent));
    }
}
