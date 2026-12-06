using Hadramout.Infrastructure;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed partial class DatabaseDurabilityTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DurablePppoeCreateClaimSurvivesReopenAndMigration(bool migrate)
    {
        using var file = new TestFile();
        var target = OrdinaryApiTargetContract.Create(SeedPppoeJournalRouter(file.Path), "192.168.1.1");
        Assert.True(new OrdinaryApiTargetStore(file.Path).Enroll(target));
        var intent = new PppoeCreateIntentStore(file.Path).Prepare(CreatePppoeIntent(target));
        if (migrate)
        {
            using var c = DatabaseStore.OpenExisting(file.Path);
            RecreateLegacyFixture(c, 39);
            using var upgraded = DatabaseStore.OpenExisting(file.Path);
            Assert.Equal((long)DatabaseStore.CurrentSchemaVersion, Scalar(upgraded, "PRAGMA user_version"));
        }
        var store = new PppoeCreateClaimStore(file.Path);
        Assert.Null(store.Read(intent.OperationId));
        var claim = store.Claim(intent, Guid.NewGuid());
        Assert.Equal(claim, new PppoeCreateClaimStore(file.Path).Read(intent.OperationId));
        Assert.Throws<InvalidOperationException>(() => store.Claim(intent, claim.ClaimId));
        Assert.Throws<InvalidOperationException>(() => store.Claim(intent, Guid.NewGuid()));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("different-name")]
    [InlineData("empty-claim")]
    [InlineData("cancel")]
    [InlineData("storage-failure")]
    public void DurablePppoeCreateClaimRejectsUnqualifiedOrFailedReservation(string scenario)
    {
        using var file = new TestFile();
        var target = OrdinaryApiTargetContract.Create(SeedPppoeJournalRouter(file.Path), "192.168.1.1");
        Assert.True(new OrdinaryApiTargetStore(file.Path).Enroll(target));
        var intent = CreatePppoeIntent(target);
        if (scenario != "missing") new PppoeCreateIntentStore(file.Path).Prepare(intent);
        var store = new PppoeCreateClaimStore(file.Path);
        if (scenario == "storage-failure")
        {
            using var c = DatabaseStore.OpenExisting(file.Path);
            Execute(c, "CREATE TRIGGER synthetic_claim_failure BEFORE INSERT ON pppoe_create_claims BEGIN SELECT RAISE(ABORT,'synthetic'); END;");
        }
        var fresh = scenario == "different-name" ? CreatePppoeIntent(target, "other", intent.OperationId) : intent;
        using var cancel = new CancellationTokenSource();
        if (scenario == "cancel") cancel.Cancel();
        Guid id = scenario == "empty-claim" ? Guid.Empty : Guid.NewGuid();
        if (scenario == "cancel")
            Assert.ThrowsAny<OperationCanceledException>(() => store.Claim(fresh, id, cancel.Token));
        else
            Assert.Throws<InvalidOperationException>(() => store.Claim(fresh, id, cancel.Token));
        Assert.Null(store.Read(intent.OperationId));
    }

    [Fact]
    public void DurablePppoeCreateClaimHasOneConcurrentWinner()
    {
        using var file = new TestFile();
        var target = OrdinaryApiTargetContract.Create(SeedPppoeJournalRouter(file.Path), "192.168.1.1");
        Assert.True(new OrdinaryApiTargetStore(file.Path).Enroll(target));
        var intent = new PppoeCreateIntentStore(file.Path).Prepare(CreatePppoeIntent(target));
        int winners = 0, conflicts = 0;
        Parallel.For(0, 4, _ =>
        {
            try
            {
                new PppoeCreateClaimStore(file.Path).Claim(intent, Guid.NewGuid());
                Interlocked.Increment(ref winners);
            }
            catch (InvalidOperationException) { Interlocked.Increment(ref conflicts); }
        });
        Assert.Equal(1, winners);
        Assert.Equal(3, conflicts);
        Assert.NotNull(new PppoeCreateClaimStore(file.Path).Read(intent.OperationId));
    }

    [Fact]
    public void DurablePppoeCreateClaimCannotReuseClaimIdForAnotherIntent()
    {
        using var file = new TestFile();
        var target = OrdinaryApiTargetContract.Create(SeedPppoeJournalRouter(file.Path), "192.168.1.1");
        Assert.True(new OrdinaryApiTargetStore(file.Path).Enroll(target));
        var intents = new PppoeCreateIntentStore(file.Path);
        var first = intents.Prepare(CreatePppoeIntent(target));
        var second = intents.Prepare(CreatePppoeIntent(target, "other"));
        var store = new PppoeCreateClaimStore(file.Path);
        var claim = store.Claim(first, Guid.NewGuid());
        Assert.Throws<InvalidOperationException>(() => store.Claim(second, claim.ClaimId));
        Assert.Null(store.Read(second.OperationId));
        Assert.NotNull(store.Claim(second, Guid.NewGuid()));
    }

    [Theory]
    [InlineData("UPDATE pppoe_create_claims SET ClaimId=ClaimId;")]
    [InlineData("DELETE FROM pppoe_create_claims;")]
    [InlineData("INSERT OR REPLACE INTO pppoe_create_claims SELECT * FROM pppoe_create_claims;")]
    public void DurablePppoeCreateClaimSqlGuardsPreserveHistory(string sql)
    {
        using var file = new TestFile();
        var target = OrdinaryApiTargetContract.Create(SeedPppoeJournalRouter(file.Path), "192.168.1.1");
        Assert.True(new OrdinaryApiTargetStore(file.Path).Enroll(target));
        var intent = new PppoeCreateIntentStore(file.Path).Prepare(CreatePppoeIntent(target));
        var store = new PppoeCreateClaimStore(file.Path);
        var claim = store.Claim(intent, Guid.NewGuid());
        using (var c = DatabaseStore.OpenExisting(file.Path))
            Assert.Throws<SqliteException>(() => Execute(c, sql));
        Assert.Equal(claim, store.Read(intent.OperationId));
    }

    [Fact]
    public void DurablePppoeCreateClaimRestoreRequiresExactHistoryAndGuards()
    {
        using var file = new TestFile();
        using var before = new TestFile();
        using var after = new TestFile();
        var target = OrdinaryApiTargetContract.Create(SeedPppoeJournalRouter(file.Path), "192.168.1.1");
        Assert.True(new OrdinaryApiTargetStore(file.Path).Enroll(target));
        var intent = new PppoeCreateIntentStore(file.Path).Prepare(CreatePppoeIntent(target));
        using (var c = DatabaseStore.OpenExisting(file.Path))
        using (var copy = before.OpenRaw()) c.BackupDatabase(copy);
        var claim = new PppoeCreateClaimStore(file.Path).Claim(intent, Guid.NewGuid());
        using (var c = DatabaseStore.OpenExisting(file.Path))
        using (var copy = after.OpenRaw()) c.BackupDatabase(copy);
        PppoeCreateClaimStore.RequireEquivalentForRestore(file.Path, after.Path);
        Assert.Throws<InvalidOperationException>(() => PppoeCreateClaimStore.RequireEquivalentForRestore(file.Path, before.Path));
        using (var c = DatabaseStore.OpenExisting(after.Path))
        {
            Execute(c, "DROP TRIGGER pppoe_create_claim_no_update;");
            Assert.Throws<InvalidDataException>(() => DatabaseBackup.ValidateConnection(c, true));
        }
        Assert.Equal(claim, new PppoeCreateClaimStore(file.Path).Read(intent.OperationId));
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void DurablePppoeCreateClaimManagedRestoreCannotReopenDispatch()
    {
        using var root = new TestFile();
        string directory = Path.GetDirectoryName(root.Path)!;
        string managed = Path.Combine(directory, "managed");
        Directory.CreateDirectory(managed);
        string backup = Path.Combine(directory, "before.hmk");
        string precaution = Path.Combine(directory, "precaution.hmk");
        byte[] password = "synthetic-backup-password"u8.ToArray();
        Guid generation;
        PppoeCreateDispatchClaim claim;
        using (var session = ManagedDatabase.OpenSession(managed))
        {
            generation = session.Generation;
            var target = OrdinaryApiTargetContract.Create(SeedPppoeJournalRouter(session.DatabasePath), "192.168.1.1");
            Assert.True(new OrdinaryApiTargetStore(session.DatabasePath).Enroll(target));
            var intent = new PppoeCreateIntentStore(session.DatabasePath).Prepare(CreatePppoeIntent(target));
            EncryptedDatabaseBackup.Create(session.DatabasePath, backup, password);
            claim = new PppoeCreateClaimStore(session.DatabasePath).Claim(intent, Guid.NewGuid());
        }
        Assert.Throws<InvalidOperationException>(() => ManagedDatabase.ActivateRestore(managed, generation,
            backup, precaution, password, password, allowUnavailableCredentials: false));
        using var reopened = ManagedDatabase.OpenSession(managed);
        Assert.Equal(generation, reopened.Generation);
        Assert.Equal(claim, new PppoeCreateClaimStore(reopened.DatabasePath).Read(claim.Intent.OperationId));
    }
    [Theory]
    [InlineData("malformed")]
    [InlineData("noncanonical")]
    public void DurablePppoeCreateClaimBackupRejectsInvalidStoredIdentity(string scenario)
    {
        using var file = new TestFile();
        var target = OrdinaryApiTargetContract.Create(SeedPppoeJournalRouter(file.Path), "192.168.1.1");
        Assert.True(new OrdinaryApiTargetStore(file.Path).Enroll(target));
        var intent = new PppoeCreateIntentStore(file.Path).Prepare(CreatePppoeIntent(target));
        var store = new PppoeCreateClaimStore(file.Path);
        store.Claim(intent, Guid.NewGuid());
        using var c = DatabaseStore.OpenExisting(file.Path);
        Execute(c, "DROP TRIGGER pppoe_create_claim_no_update;");
        Execute(c, scenario == "malformed"
            ? "UPDATE pppoe_create_claims SET ClaimId='xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx';"
            : "UPDATE pppoe_create_claims SET ClaimId='aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee';");
        Execute(c, """
            CREATE TRIGGER pppoe_create_claim_no_update BEFORE UPDATE ON pppoe_create_claims
            BEGIN SELECT RAISE(ABORT,'PPPoE create claim is immutable'); END;
            """);
        Assert.Throws<InvalidDataException>(() => DatabaseBackup.ValidateConnection(c, true));
    }
}
