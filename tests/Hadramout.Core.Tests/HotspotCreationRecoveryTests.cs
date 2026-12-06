using System.Runtime.Versioning;
using Hadramout.Core;
using Hadramout.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed partial class DatabaseDurabilityTests
{
    [Theory]
    [InlineData("started")]
    [InlineData("indeterminate")]
    [InlineData("absent")]
    [InlineData("acknowledged")]
    [InlineData("invalid-id")]
    [InlineData("false-match")]
    [InlineData("wrong-scope")]
    [InlineData("stale-scope")]
    [InlineData("state-drift")]
    [InlineData("concurrent")]
    [InlineData("migration")]
    [InlineData("restore")]
    [SupportedOSPlatform("windows")]
    public void HotspotUnacknowledgedRecoveryRetainsObservationWithoutInventingReceipt(string scenario)
    {
        using var file = new TestFile();
        using var before = new TestFile();
        using var after = new TestFile();
        Guid id = SeedReservation(file.Path, BackendKind.Hotspot);
        Guid router;
        using (var c = DatabaseStore.OpenExisting(file.Path))
        using (var db = Context(c)) router = db.Routers.Single().Id;
        EnrollIntentTarget(file.Path, router);
        var intent = new HotspotCreateIntentStore(file.Path).Prepare(id, "day");
        new HotspotVoucherCredentialStore(file.Path).SaveUsernameOnly(id);
        var journal = new HotspotCreateClaimStore(file.Path);
        using (var lease = journal.TryClaimForQualification(intent, "lab-server")) Assert.NotNull(lease);
        if (scenario == "indeterminate") Assert.True(journal.TryMarkIndeterminate(id));
        var scope = journal.ReadBoundScope(id);
        var observed = new HotspotDisabledObservation("*AB", false);
        if (scenario == "acknowledged")
        {
            Assert.True(journal.TryRecordAcknowledgement(scope, new(HotspotCreateWireOutcome.Acknowledged, "*AB")));
            Assert.Throws<InvalidOperationException>(() => journal.ReadUnacknowledgedScope(id));
            Assert.Throws<InvalidOperationException>(() => journal.TryRecordCreationRecovery(scope, observed));
            using var c = DatabaseStore.OpenExisting(file.Path);
            Assert.Throws<SqliteException>(() => Execute(c, "INSERT INTO hotspot_creation_recoveries(ReservationId,RemoteId,ObservedState) SELECT ReservationId,'*AB',State FROM hotspot_create_claims;"));
            return;
        }
        if (scenario == "migration")
        {
            using (var c = DatabaseStore.OpenExisting(file.Path)) RecreateLegacyFixture(c, 34);
            using (var c = DatabaseStore.OpenExisting(file.Path))
                Assert.Equal((long)DatabaseStore.CurrentSchemaVersion, Scalar(c, "PRAGMA user_version;"));
        }
        Assert.Equal(scope, journal.ReadUnacknowledgedScope(id));
        Assert.Null(journal.ReadCreationRecovery(id));
        if (scenario == "absent")
        {
            Assert.False(journal.TryRecordCreationRecovery(scope, null));
            Assert.Null(journal.ReadCreationRecovery(id));
            Assert.Null(journal.TryClaimForQualification(intent, "lab-server"));
            return;
        }
        if (scenario is "invalid-id" or "false-match")
        {
            var bad = scenario == "invalid-id" ? observed with { RemoteId = "*ZZ" } : observed with { ReturnedIdMatched = true };
            Assert.Throws<ArgumentException>(() => journal.TryRecordCreationRecovery(scope, bad));
            Assert.Null(journal.ReadCreationRecovery(id));
            return;
        }
        if (scenario is "wrong-scope" or "stale-scope" or "state-drift")
        {
            if (scenario == "stale-scope")
            {
                using var c = DatabaseStore.OpenExisting(file.Path);
                Execute(c, "UPDATE plans SET Name='other';");
            }
            if (scenario == "state-drift") Assert.True(journal.TryMarkIndeterminate(id));
            var expected = scenario == "wrong-scope" ? scope with { ServerName = "another" } : scope;
            Assert.Throws<InvalidOperationException>(() => journal.TryRecordCreationRecovery(expected, observed));
            Assert.Null(journal.ReadCreationRecovery(id));
            return;
        }
        using (var c = DatabaseStore.OpenExisting(file.Path))
        using (var copy = before.OpenRaw()) c.BackupDatabase(copy);
        if (scenario == "concurrent")
        {
            int winners = 0;
            Parallel.For(0, 8, _ =>
            {
                if (new HotspotCreateClaimStore(file.Path).TryRecordCreationRecovery(scope, observed))
                    Interlocked.Increment(ref winners);
            });
            Assert.Equal(1, winners);
        }
        else Assert.True(journal.TryRecordCreationRecovery(scope, observed));
        var saved = journal.ReadCreationRecovery(id);
        Assert.NotNull(saved);
        Assert.Equal("*AB", saved.RemoteId);
        Assert.Equal(scope.State, saved.ObservedState);
        Assert.False(journal.TryRecordCreationRecovery(scope, observed));
        Assert.Throws<InvalidOperationException>(() => journal.TryRecordCreationRecovery(scope, observed with { RemoteId = "*CD" }));
        Assert.Null(journal.ReadAcknowledgement(id));
        Assert.Null(journal.ReadDisabledObservationId(id));
        Assert.Null(journal.TryClaimForQualification(intent, "lab-server"));
        Assert.Throws<InvalidOperationException>(() => journal.TryRecordAcknowledgement(scope, new(HotspotCreateWireOutcome.Acknowledged, "*AB")));
        using (var c = DatabaseStore.OpenExisting(file.Path))
        {
            Assert.Throws<SqliteException>(() => Execute(c, "INSERT INTO hotspot_create_acknowledgements(ReservationId,RemoteId) SELECT ReservationId,'*AB' FROM hotspot_create_claims;"));
            Assert.Throws<SqliteException>(() => Execute(c, "UPDATE hotspot_creation_recoveries SET RemoteId='*CD';"));
            Assert.Throws<SqliteException>(() => Execute(c, "DELETE FROM hotspot_creation_recoveries;"));
            Assert.Throws<SqliteException>(() => Execute(c, "INSERT OR REPLACE INTO hotspot_creation_recoveries SELECT * FROM hotspot_creation_recoveries;"));
            using var copy = after.OpenRaw();
            c.BackupDatabase(copy);
        }
        HotspotCreateClaimStore.RequireEquivalentCreationRecoveriesForRestore(file.Path, after.Path);
        Assert.Throws<InvalidOperationException>(() => HotspotCreateClaimStore.RequireEquivalentCreationRecoveriesForRestore(file.Path, before.Path));
        Assert.Throws<InvalidOperationException>(() => HotspotCreateClaimStore.RequireEquivalentCreationRecoveriesForRestore(before.Path, file.Path));
        if (scenario == "restore")
        {
            using (var c = DatabaseStore.OpenExisting(after.Path))
                Execute(c, "DROP TRIGGER hotspot_recovery_no_update; UPDATE hotspot_creation_recoveries SET RemoteId='*CD';");
            Assert.Throws<InvalidOperationException>(() => HotspotCreateClaimStore.RequireEquivalentCreationRecoveriesForRestore(file.Path, after.Path));
        }
        if (scope.State == HotspotCreateClaimState.DispatchStarted)
        {
            Assert.True(journal.TryMarkIndeterminate(id));
            Assert.Equal(scope.State, journal.ReadCreationRecovery(id)!.ObservedState);
            Assert.Throws<InvalidOperationException>(() => journal.TryRecordCreationRecovery(scope, observed));
            Assert.False(journal.TryRecordCreationRecovery(journal.ReadUnacknowledgedScope(id), observed));
        }
    }
}
