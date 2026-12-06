using Hadramout.Infrastructure;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed partial class DatabaseDurabilityTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PppoeJournalPersistsAndRejectsDuplicateOrStaleClaim(bool migrate)
    {
        using var file = new TestFile();
        Guid router = SeedPppoeJournalRouter(file.Path);
        if (migrate)
        {
            using var c = DatabaseStore.OpenExisting(file.Path);
            RecreateLegacyFixture(c, 35);
        }
        var store = new PppoeDisableJournalStore(file.Path);
        var intent = PppoeJournalIntent(router);
        var prepared = store.Prepare(intent);
        Assert.Equal(PppoeDisableIntentState.Prepared, prepared.State);
        Assert.Equal(prepared, new PppoeDisableJournalStore(file.Path).Read(intent.OperationId));
        Assert.Equal(prepared, store.Prepare(intent));
        Assert.Throws<InvalidOperationException>(() => store.Prepare(PppoeJournalIntent(router)));
        int winners = 0;
        Parallel.For(0, 4, _ =>
        {
            if (new PppoeDisableJournalStore(file.Path).TryAdvance(prepared, PppoeDisableIntentState.DispatchStarted))
                Interlocked.Increment(ref winners);
        });
        Assert.Equal(1, winners);
        var started = store.Read(intent.OperationId)!;
        Assert.Equal(PppoeDisableIntentState.DispatchStarted, started.State);
        Assert.False(store.TryAdvance(prepared, PppoeDisableIntentState.DispatchStarted));
        Assert.True(store.TryAdvance(started, PppoeDisableIntentState.Indeterminate));
        var retained = new PppoeDisableJournalStore(file.Path).Read(intent.OperationId)!;
        Assert.Equal(PppoeDisableIntentState.Indeterminate, retained.State);
        Assert.Throws<InvalidOperationException>(() => store.TryAdvance(retained, PppoeDisableIntentState.DispatchStarted));
    }

    [Fact]
    public void PppoeJournalRequiresExistingLocalPppoeBackend()
    {
        using var file = new TestFile();
        using (var c = DatabaseStore.Open(file.Path)) { }
        Assert.Throws<InvalidOperationException>(() =>
            new PppoeDisableJournalStore(file.Path).Prepare(PppoeJournalIntent(Guid.NewGuid())));
    }

    [Theory]
    [InlineData("UPDATE pppoe_disable_journal SET Host='192.168.1.2';")]
    [InlineData("UPDATE pppoe_disable_journal SET State=4;")]
    [InlineData("DELETE FROM pppoe_disable_journal;")]
    [InlineData("INSERT OR REPLACE INTO pppoe_disable_journal SELECT * FROM pppoe_disable_journal;")]
    [InlineData("DELETE FROM backends WHERE Kind=4;")]
    public void PppoeJournalSqlGuardsRetainScopeAndState(string sql)
    {
        using var file = new TestFile();
        var intent = PppoeJournalIntent(SeedPppoeJournalRouter(file.Path));
        var store = new PppoeDisableJournalStore(file.Path);
        var row = store.Prepare(intent);
        using (var c = DatabaseStore.OpenExisting(file.Path))
            Assert.Throws<SqliteException>(() => Execute(c, sql));
        Assert.Equal(row, store.Read(intent.OperationId));
    }

    [Fact]
    public void PppoeJournalBackupEquivalenceRejectsEarlierState()
    {
        using var file = new TestFile();
        using var before = new TestFile();
        using var after = new TestFile();
        var store = new PppoeDisableJournalStore(file.Path);
        var prepared = store.Prepare(PppoeJournalIntent(SeedPppoeJournalRouter(file.Path)));
        using (var c = DatabaseStore.OpenExisting(file.Path))
        using (var copy = before.OpenRaw()) c.BackupDatabase(copy);
        Assert.True(store.TryAdvance(prepared, PppoeDisableIntentState.DispatchStarted));
        using (var c = DatabaseStore.OpenExisting(file.Path))
        using (var copy = after.OpenRaw()) c.BackupDatabase(copy);
        PppoeDisableJournalStore.RequireEquivalentForRestore(file.Path, after.Path);
        Assert.Throws<InvalidOperationException>(() =>
            PppoeDisableJournalStore.RequireEquivalentForRestore(file.Path, before.Path));
        using (var c = DatabaseStore.OpenExisting(after.Path))
        {
            Execute(c, "DROP TRIGGER pppoe_disable_update_guard;");
            Assert.Throws<InvalidDataException>(() => DatabaseBackup.ValidateConnection(c, true));
        }
    }

    [Theory]
    [InlineData("changed-endpoint")]
    [InlineData("different-router")]
    [InlineData("same-remote-id")]
    public void PppoeJournalRejectsAmbiguousLocalScope(string scenario)
    {
        using var file = new TestFile();
        Guid router = SeedPppoeJournalRouter(file.Path);
        var store = new PppoeDisableJournalStore(file.Path);
        var first = store.Prepare(PppoeJournalIntent(router));
        Guid other = scenario == "different-router" ? SeedPppoeJournalRouter(file.Path) : router;
        string host = scenario == "changed-endpoint" ? "192.168.1.2" : "192.168.1.1";
        var conflict = PppoeDisableIntent.Prepare(Guid.NewGuid(), other, host, 8728,
            new(PppoeDisablePreflightState.NoVisibleSessionConflict,
                new("*a1", "other-user", "lab-plan", "pppoe", false)));
        Assert.Throws<InvalidOperationException>(() => store.Prepare(conflict));
        Assert.Equal(first, store.Read(first.OperationId));
    }

    [Fact]
    public void PppoeJournalAcknowledgedStateCannotReopen()
    {
        using var file = new TestFile();
        var store = new PppoeDisableJournalStore(file.Path);
        var row = store.Prepare(PppoeJournalIntent(SeedPppoeJournalRouter(file.Path)));
        Assert.True(store.TryAdvance(row, PppoeDisableIntentState.DispatchStarted));
        var started = store.Read(row.OperationId)!;
        Assert.True(store.TryAdvance(started, PppoeDisableIntentState.Acknowledged));
        var acknowledged = store.Read(row.OperationId)!;
        Assert.Equal(PppoeDisableIntentState.Acknowledged, acknowledged.State);
        Assert.False(store.TryAdvance(started, PppoeDisableIntentState.Indeterminate));
        Assert.Throws<InvalidOperationException>(() => store.Prepare(PppoeJournalIntent(row.RouterId)));
        Assert.Throws<InvalidOperationException>(() => store.TryAdvance(acknowledged, PppoeDisableIntentState.DispatchStarted));
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void PppoeManagedRestoreCannotReactivatePreClaimHistory()
    {
        using var root = new TestFile();
        string directory = System.IO.Path.GetDirectoryName(root.Path)!;
        string managed = System.IO.Path.Combine(directory, "managed");
        Directory.CreateDirectory(managed);
        string backup = System.IO.Path.Combine(directory, "before.hmk");
        string precaution = System.IO.Path.Combine(directory, "precaution.hmk");
        byte[] password = "synthetic-backup-password"u8.ToArray();
        Guid generation;
        Guid operation;
        using (var session = ManagedDatabase.OpenSession(managed))
        {
            generation = session.Generation;
            var store = new PppoeDisableJournalStore(session.DatabasePath);
            var row = store.Prepare(PppoeJournalIntent(SeedPppoeJournalRouter(session.DatabasePath)));
            operation = row.OperationId;
            EncryptedDatabaseBackup.Create(session.DatabasePath, backup, password);
            Assert.True(store.TryAdvance(row, PppoeDisableIntentState.DispatchStarted));
        }
        Assert.Throws<InvalidOperationException>(() => ManagedDatabase.ActivateRestore(managed, generation,
            backup, precaution, password, password, allowUnavailableCredentials: false));
        using var reopened = ManagedDatabase.OpenSession(managed);
        Assert.Equal(generation, reopened.Generation);
        Assert.Equal(PppoeDisableIntentState.DispatchStarted,
            new PppoeDisableJournalStore(reopened.DatabasePath).Read(operation)!.State);
    }

    [Fact]
    public void PppoeSnapshotRejectsMalformedRetainedEndpoint()
    {
        using var file = new TestFile();
        Guid router = SeedPppoeJournalRouter(file.Path);
        var store = new PppoeDisableJournalStore(file.Path);
        var row = store.Prepare(PppoeJournalIntent(router));
        using var c = DatabaseStore.OpenExisting(file.Path);
        // A syntactically valid row with a public endpoint is not valid local scope.
        Execute(c, "DROP TRIGGER pppoe_disable_update_guard;");
        Execute(c, "UPDATE pppoe_disable_journal SET Host='8.8.8.8';");
        Execute(c, """
            CREATE TRIGGER pppoe_disable_update_guard BEFORE UPDATE ON pppoe_disable_journal
            BEGIN SELECT RAISE(ABORT,'synthetic damaged fixture'); END;
            """);
        Assert.Throws<InvalidOperationException>(() => store.Read(row.OperationId));
        Assert.Throws<InvalidDataException>(() => DatabaseBackup.ValidateConnection(c, true));
    }

    private static PppoeDisableIntent PppoeJournalIntent(Guid router) =>
        PppoeDisableIntent.Prepare(Guid.NewGuid(), router, "192.168.1.1", 8728,
            new(PppoeDisablePreflightState.NoVisibleSessionConflict,
                new("*A1", "lab-user", "lab-plan", "pppoe", false)));

    private static Guid SeedPppoeJournalRouter(string path)
    {
        using var c = DatabaseStore.Open(path);
        var site = Guid.NewGuid();
        var router = Guid.NewGuid();
        Execute(c, $"INSERT INTO sites VALUES ('{site.ToString("D").ToUpperInvariant()}','lab-site-{site:N}');");
        Execute(c, $"INSERT INTO routers VALUES ('{router.ToString("D").ToUpperInvariant()}','{site.ToString("D").ToUpperInvariant()}','lab-router');");
        Execute(c, $"INSERT INTO backends VALUES ('{Guid.NewGuid().ToString("D").ToUpperInvariant()}','{router.ToString("D").ToUpperInvariant()}',4);");
        return router;
    }
}
