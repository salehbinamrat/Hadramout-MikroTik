using Hadramout.Infrastructure;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed partial class DatabaseDurabilityTests
{
    [Theory]
    [InlineData("fresh")]
    [InlineData("migration")]
    [InlineData("concurrent")]
    public void OrdinaryApiTargetPersistsExactLocalEnrollment(string scenario)
    {
        using var file = new TestFile();
        Guid router = SeedPppoeJournalRouter(file.Path);
        if (scenario == "migration")
        {
            using var c = DatabaseStore.OpenExisting(file.Path);
            RecreateLegacyFixture(c, 36);
        }
        var target = OrdinaryApiTargetContract.Create(router, "192.168.1.1");
        var store = new OrdinaryApiTargetStore(file.Path);
        if (scenario == "concurrent")
        {
            int winners = 0;
            Parallel.For(0, 4, _ =>
            {
                if (new OrdinaryApiTargetStore(file.Path).Enroll(target))
                    Interlocked.Increment(ref winners);
            });
            Assert.Equal(1, winners);
        }
        else Assert.True(store.Enroll(target));
        Assert.False(store.Enroll(target));
        Assert.Equal(target, new OrdinaryApiTargetStore(file.Path).Read(router));
        using var read = DatabaseStore.OpenExisting(file.Path);
        DatabaseBackup.ValidateConnection(read, true);
    }

    [Theory]
    [InlineData("unknown-router")]
    [InlineData("changed-host")]
    [InlineData("changed-port")]
    [InlineData("alias")]
    [InlineData("tls-first")]
    [InlineData("ordinary-first")]
    [InlineData("legacy-match")]
    [InlineData("legacy-conflict")]
    [InlineData("legacy-alias")]
    public void OrdinaryApiTargetEnrollmentProtectsExistingScope(string scenario)
    {
        using var file = new TestFile();
        Guid router = SeedPppoeJournalRouter(file.Path);
        var store = new OrdinaryApiTargetStore(file.Path);
        var target = OrdinaryApiTargetContract.Create(router, "192.168.1.1");
        if (scenario == "unknown-router")
        {
            Assert.Throws<InvalidOperationException>(() => store.Enroll(
                OrdinaryApiTargetContract.Create(Guid.NewGuid(), target.Host)));
            return;
        }
        if (scenario == "tls-first")
        {
            EnrollIntentTarget(file.Path, router);
            Assert.Throws<InvalidOperationException>(() => store.Enroll(target));
            return;
        }
        if (scenario.StartsWith("legacy", StringComparison.Ordinal))
        {
            var journal = new PppoeDisableJournalStore(file.Path);
            var retained = journal.Prepare(PppoeJournalIntent(router));
            using (var c = DatabaseStore.OpenExisting(file.Path))
                RecreateLegacyFixture(c, 36);
            using (var c = DatabaseStore.OpenExisting(file.Path))
                Assert.Equal((long)DatabaseStore.CurrentSchemaVersion, Scalar(c, "PRAGMA user_version;"));
            Assert.Null(store.Read(router));
            if (scenario == "legacy-match") Assert.True(store.Enroll(target));
            else
            {
                Guid other = scenario == "legacy-alias" ? SeedPppoeJournalRouter(file.Path) : router;
                string host = scenario == "legacy-conflict" ? "192.168.1.2" : target.Host;
                Assert.Throws<InvalidOperationException>(() => store.Enroll(
                    OrdinaryApiTargetContract.Create(other, host)));
                Assert.Null(store.Read(other));
            }
            Assert.Equal(retained, journal.Read(retained.OperationId));
            return;
        }
        Assert.True(store.Enroll(target));
        if (scenario == "ordinary-first")
            Assert.Throws<SqliteException>(() => EnrollIntentTarget(file.Path, router));
        else
        {
            Guid other = scenario == "alias" ? SeedPppoeJournalRouter(file.Path) : router;
            string host = scenario == "changed-host" ? "192.168.1.2" : target.Host;
            int port = scenario == "changed-port" ? 9000 : target.Port;
            Assert.Throws<InvalidOperationException>(() => store.Enroll(
                OrdinaryApiTargetContract.Create(other, host, port)));
        }
        Assert.Equal(target, store.Read(router));
    }

    [Theory]
    [InlineData("UPDATE ordinary_api_targets SET Host='192.168.1.2';")]
    [InlineData("DELETE FROM ordinary_api_targets;")]
    [InlineData("INSERT OR REPLACE INTO ordinary_api_targets SELECT * FROM ordinary_api_targets;")]
    public void OrdinaryApiTargetSqlGuardsRetainEnrollment(string sql)
    {
        using var file = new TestFile();
        var target = OrdinaryApiTargetContract.Create(SeedPppoeJournalRouter(file.Path), "192.168.1.1");
        var store = new OrdinaryApiTargetStore(file.Path);
        Assert.True(store.Enroll(target));
        using (var c = DatabaseStore.OpenExisting(file.Path))
            Assert.Throws<SqliteException>(() => Execute(c, sql));
        Assert.Equal(target, store.Read(target.RouterId));
    }

    [Fact]
    public void OrdinaryApiTargetRejectsJournalAtConflictingEndpoint()
    {
        using var file = new TestFile();
        Guid router = SeedPppoeJournalRouter(file.Path);
        var target = OrdinaryApiTargetContract.Create(router, "192.168.1.2");
        Assert.True(new OrdinaryApiTargetStore(file.Path).Enroll(target));
        Assert.Throws<InvalidOperationException>(() =>
            new PppoeDisableJournalStore(file.Path).Prepare(PppoeJournalIntent(router)));
    }

    [Fact]
    public void OrdinaryApiTargetRestoreRequiresAllRetainedEnrollments()
    {
        using var file = new TestFile();
        using var before = new TestFile();
        using var after = new TestFile();
        var target = OrdinaryApiTargetContract.Create(SeedPppoeJournalRouter(file.Path), "192.168.1.1");
        using (var c = DatabaseStore.OpenExisting(file.Path))
        using (var copy = before.OpenRaw()) c.BackupDatabase(copy);
        Assert.True(new OrdinaryApiTargetStore(file.Path).Enroll(target));
        using (var c = DatabaseStore.OpenExisting(file.Path))
        using (var copy = after.OpenRaw()) c.BackupDatabase(copy);
        OrdinaryApiTargetStore.RequireEquivalentForRestore(file.Path, after.Path);
        Assert.Throws<InvalidOperationException>(() =>
            OrdinaryApiTargetStore.RequireEquivalentForRestore(file.Path, before.Path));
        using var damaged = DatabaseStore.OpenExisting(after.Path);
        Execute(damaged, "DROP TRIGGER ordinary_api_target_no_update;");
        Assert.Throws<InvalidDataException>(() => DatabaseBackup.ValidateConnection(damaged, true));
    }

    [Fact]
    public void OrdinaryApiSnapshotRejectsMalformedRetainedAddress()
    {
        using var file = new TestFile();
        var target = OrdinaryApiTargetContract.Create(SeedPppoeJournalRouter(file.Path), "192.168.1.1");
        Assert.True(new OrdinaryApiTargetStore(file.Path).Enroll(target));
        using var c = DatabaseStore.OpenExisting(file.Path);
        Execute(c, "DROP TRIGGER ordinary_api_target_no_update;");
        Execute(c, "UPDATE ordinary_api_targets SET Host='8.8.8.8';");
        Execute(c, """
            CREATE TRIGGER ordinary_api_target_no_update BEFORE UPDATE ON ordinary_api_targets
            BEGIN SELECT RAISE(ABORT,'synthetic malformed fixture'); END;
            """);
        Assert.Throws<InvalidDataException>(() => DatabaseBackup.ValidateConnection(c, true));
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void OrdinaryApiManagedRestoreCannotDiscardEnrollment()
    {
        using var file = new TestFile();
        string directory = System.IO.Path.GetDirectoryName(file.Path)!;
        string root = System.IO.Path.Combine(directory, "managed");
        Directory.CreateDirectory(root);
        string backup = System.IO.Path.Combine(directory, "before.hmk");
        string precaution = System.IO.Path.Combine(directory, "precaution.hmk");
        byte[] password = "synthetic-backup-password"u8.ToArray();
        Guid generation;
        OrdinaryApiTarget target;
        using (var session = ManagedDatabase.OpenSession(root))
        {
            generation = session.Generation;
            target = OrdinaryApiTargetContract.Create(SeedPppoeJournalRouter(session.DatabasePath), "192.168.1.1");
            EncryptedDatabaseBackup.Create(session.DatabasePath, backup, password);
            Assert.True(new OrdinaryApiTargetStore(session.DatabasePath).Enroll(target));
        }
        Assert.Throws<InvalidOperationException>(() => ManagedDatabase.ActivateRestore(root, generation,
            backup, precaution, password, password, allowUnavailableCredentials: false));
        using var reopened = ManagedDatabase.OpenSession(root);
        Assert.Equal(generation, reopened.Generation);
        Assert.Equal(target, new OrdinaryApiTargetStore(reopened.DatabasePath).Read(target.RouterId));
    }
}
