using Hadramout.Infrastructure;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed partial class DatabaseDurabilityTests
{
    private static PppoeCreateIntent CreatePppoeIntent(OrdinaryApiTarget target,
        string username = "lab-user", Guid? operation = null)
    {
        var profile = new PppoeLocalProfile("*A2", "lab-plan", "1M", "yes", null, "");
        return PppoeCreateIntent.Prepare(operation ?? Guid.NewGuid(), target, username, profile.Name,
            new(PppoeCreatePreflightState.NoVisibleLocalConflict, profile, username, target));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DurablePppoeCreateIntentSurvivesReopenAndLegacyMigration(bool migrate)
    {
        using var file = new TestFile();
        var target = OrdinaryApiTargetContract.Create(SeedPppoeJournalRouter(file.Path), "192.168.1.1");
        Assert.True(new OrdinaryApiTargetStore(file.Path).Enroll(target));
        if (migrate)
        {
            using var c = DatabaseStore.OpenExisting(file.Path);
            RecreateLegacyFixture(c, 38);
        }
        var intent = CreatePppoeIntent(target);
        var store = new PppoeCreateIntentStore(file.Path);
        Assert.Equal(intent, store.Prepare(intent));
        Assert.Equal(intent, new PppoeCreateIntentStore(file.Path).Read(intent.OperationId));
        Assert.Equal(intent, store.Prepare(intent));
        Assert.Throws<InvalidOperationException>(() => store.Prepare(CreatePppoeIntent(target, "LAB-USER")));
        Assert.Null(store.Read(Guid.NewGuid()));
    }

    [Fact]
    public void DurablePppoeCreateIntentHasOneConcurrentReservationWinner()
    {
        using var file = new TestFile();
        var target = OrdinaryApiTargetContract.Create(SeedPppoeJournalRouter(file.Path), "192.168.1.1");
        Assert.True(new OrdinaryApiTargetStore(file.Path).Enroll(target));
        int winners = 0, conflicts = 0;
        Parallel.For(0, 4, _ =>
        {
            try
            {
                new PppoeCreateIntentStore(file.Path).Prepare(CreatePppoeIntent(target));
                Interlocked.Increment(ref winners);
            }
            catch (InvalidOperationException) { Interlocked.Increment(ref conflicts); }
        });
        Assert.Equal(1, winners);
        Assert.Equal(3, conflicts);
    }

    [Theory]
    [InlineData("unenrolled")]
    [InlineData("different-port")]
    [InlineData("disable-first")]
    [InlineData("create-first")]
    [InlineData("operation-id")]
    [InlineData("different-name")]
    public void DurablePppoeCreationAndDisableHistoryCannotConflict(string scenario)
    {
        using var file = new TestFile();
        var target = OrdinaryApiTargetContract.Create(SeedPppoeJournalRouter(file.Path), "192.168.1.1");
        if (scenario != "unenrolled") Assert.True(new OrdinaryApiTargetStore(file.Path).Enroll(target));
        var store = new PppoeCreateIntentStore(file.Path);
        var disable = new PppoeDisableJournalStore(file.Path);
        var intent = CreatePppoeIntent(scenario == "different-port"
            ? OrdinaryApiTargetContract.Create(target.RouterId, target.Host, 9000) : target);
        if (scenario is "unenrolled" or "different-port")
            Assert.Throws<InvalidOperationException>(() => store.Prepare(intent));
        else if (scenario == "disable-first")
        {
            disable.Prepare(PppoeJournalIntent(target.RouterId));
            Assert.Throws<InvalidOperationException>(() => store.Prepare(intent));
        }
        else
        {
            store.Prepare(intent);
            var other = PppoeDisableIntent.Prepare(
                scenario == "operation-id" ? intent.OperationId : Guid.NewGuid(),
                target.RouterId, target.Host, target.Port,
                new(PppoeDisablePreflightState.NoVisibleSessionConflict,
                    new("*A1", scenario == "create-first" ? "LAB-USER" : "different-user", "lab-plan", "pppoe", false)));
            if (scenario == "different-name") Assert.NotNull(disable.Prepare(other));
            else Assert.Throws<InvalidOperationException>(() => disable.Prepare(other));
            Assert.Equal(intent, store.Read(intent.OperationId));
        }
    }

    [Theory]
    [InlineData("UPDATE pppoe_create_intents SET Username='another';")]
    [InlineData("DELETE FROM pppoe_create_intents;")]
    [InlineData("INSERT OR REPLACE INTO pppoe_create_intents SELECT * FROM pppoe_create_intents;")]
    [InlineData("DELETE FROM backends WHERE Kind=4;")]
    public void DurablePppoeCreateIntentSqlGuardsPreserveHistory(string sql)
    {
        using var file = new TestFile();
        var target = OrdinaryApiTargetContract.Create(SeedPppoeJournalRouter(file.Path), "192.168.1.1");
        Assert.True(new OrdinaryApiTargetStore(file.Path).Enroll(target));
        var intent = CreatePppoeIntent(target);
        var store = new PppoeCreateIntentStore(file.Path);
        store.Prepare(intent);
        using (var c = DatabaseStore.OpenExisting(file.Path))
            Assert.Throws<SqliteException>(() => Execute(c, sql));
        Assert.Equal(intent, store.Read(intent.OperationId));
    }

    [Fact]
    public void DurablePppoeCreateIntentRestoreCannotDropReservation()
    {
        using var file = new TestFile();
        using var before = new TestFile();
        using var after = new TestFile();
        var target = OrdinaryApiTargetContract.Create(SeedPppoeJournalRouter(file.Path), "192.168.1.1");
        Assert.True(new OrdinaryApiTargetStore(file.Path).Enroll(target));
        using (var c = DatabaseStore.OpenExisting(file.Path))
        using (var copy = before.OpenRaw()) c.BackupDatabase(copy);
        var intent = new PppoeCreateIntentStore(file.Path).Prepare(CreatePppoeIntent(target));
        using (var c = DatabaseStore.OpenExisting(file.Path))
        using (var copy = after.OpenRaw()) c.BackupDatabase(copy);
        PppoeCreateIntentStore.RequireEquivalentForRestore(file.Path, after.Path);
        Assert.Throws<InvalidOperationException>(() =>
            PppoeCreateIntentStore.RequireEquivalentForRestore(file.Path, before.Path));
        using (var c = DatabaseStore.OpenExisting(after.Path))
        {
            Execute(c, "DROP TRIGGER pppoe_create_no_update;");
            Assert.Throws<InvalidDataException>(() => DatabaseBackup.ValidateConnection(c, true));
        }
    }

    [Fact]
    public void DurablePppoeCreateIntentRejectsUnicodeCaseConflictInBothDirections()
    {
        using var file = new TestFile();
        var target = OrdinaryApiTargetContract.Create(SeedPppoeJournalRouter(file.Path), "192.168.1.1");
        Assert.True(new OrdinaryApiTargetStore(file.Path).Enroll(target));
        var store = new PppoeCreateIntentStore(file.Path);
        var disable = new PppoeDisableJournalStore(file.Path);
        var first = store.Prepare(CreatePppoeIntent(target, "é-user"));
        Assert.Throws<InvalidOperationException>(() => disable.Prepare(PppoeDisableIntent.Prepare(
            Guid.NewGuid(), target.RouterId, target.Host, target.Port,
            new(PppoeDisablePreflightState.NoVisibleSessionConflict,
                new("*A1", "É-USER", "lab-plan", "pppoe", false)))));
        disable.Prepare(PppoeDisableIntent.Prepare(Guid.NewGuid(), target.RouterId, target.Host, target.Port,
            new(PppoeDisablePreflightState.NoVisibleSessionConflict,
                new("*A3", "Ö-user", "lab-plan", "pppoe", false))));
        Assert.Throws<InvalidOperationException>(() => store.Prepare(CreatePppoeIntent(target, "ö-user")));
        Assert.Equal(first, store.Read(first.OperationId));
    }

    [Theory]
    [InlineData("rate")]
    [InlineData("one")]
    [InlineData("timeout")]
    public void DurablePppoeCreateIntentRejectsMalformedProfileEvidence(string scenario)
    {
        var target = OrdinaryApiTargetContract.Create(Guid.NewGuid(), "192.168.1.1");
        var profile = new PppoeLocalProfile("*A2", "lab-plan",
            scenario == "rate" ? new string('é', 257) : "1M",
            scenario == "one" ? "unknown" : "yes",
            scenario == "timeout" ? "bad\nvalue" : null, null);
        Assert.Throws<ArgumentException>(() => PppoeCreateIntent.Prepare(Guid.NewGuid(), target,
            "lab-user", profile.Name, new(PppoeCreatePreflightState.NoVisibleLocalConflict,
                profile, "lab-user", target)));
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void DurablePppoeCreateIntentManagedRestoreCannotLoseReservation()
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
            var target = OrdinaryApiTargetContract.Create(SeedPppoeJournalRouter(session.DatabasePath),
                "192.168.1.1");
            Assert.True(new OrdinaryApiTargetStore(session.DatabasePath).Enroll(target));
            EncryptedDatabaseBackup.Create(session.DatabasePath, backup, password);
            intent = new PppoeCreateIntentStore(session.DatabasePath).Prepare(CreatePppoeIntent(target));
        }
        Assert.Throws<InvalidOperationException>(() => ManagedDatabase.ActivateRestore(managed, generation,
            backup, precaution, password, password, allowUnavailableCredentials: false));
        using var reopened = ManagedDatabase.OpenSession(managed);
        Assert.Equal(generation, reopened.Generation);
        Assert.Equal(intent, new PppoeCreateIntentStore(reopened.DatabasePath).Read(intent.OperationId));
    }
}
