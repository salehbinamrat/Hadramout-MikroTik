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
    [InlineData("id")]
    [InlineData("bare")]
    [InlineData("invalid-id")]
    [InlineData("uncertain-receipt")]
    [InlineData("uncertain-claim")]
    [InlineData("wrong-scope")]
    [InlineData("stale-scope")]
    [InlineData("concurrent")]
    [InlineData("migration")]
    [InlineData("restore")]
    [SupportedOSPlatform("windows")]
    public void HotspotAcknowledgementIsImmutableBoundAndNeverRearms(string scenario)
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
        var scope = journal.ReadBoundScope(id);
        if (scenario == "migration")
        {
            using (var c = DatabaseStore.OpenExisting(file.Path)) RecreateLegacyFixture(c, 32);
            using (var c = DatabaseStore.OpenExisting(file.Path))
                Assert.Equal((long)DatabaseStore.CurrentSchemaVersion, Scalar(c, "PRAGMA user_version;"));
            Assert.Equal(scope, journal.ReadBoundScope(id));
        }
        Assert.Null(journal.ReadAcknowledgement(id));
        string? returnedId = scenario == "bare" ? null : "*AB";
        var receipt = new HotspotCreateWireReceipt(HotspotCreateWireOutcome.Acknowledged, returnedId);
        if (scenario == "invalid-id" || scenario == "uncertain-receipt")
        {
            var bad = scenario == "invalid-id" ? receipt with { ReturnedId = "*ZZ" } :
                receipt with { Outcome = HotspotCreateWireOutcome.Indeterminate };
            Assert.Throws<ArgumentException>(() => journal.TryRecordAcknowledgement(scope, bad));
            Assert.Null(journal.ReadAcknowledgement(id));
            return;
        }
        if (scenario == "uncertain-claim")
        {
            Assert.True(journal.TryMarkIndeterminate(id));
            Assert.Throws<InvalidOperationException>(() => journal.TryRecordAcknowledgement(scope, receipt));
            Assert.Null(journal.ReadAcknowledgement(id));
            using var c = DatabaseStore.OpenExisting(file.Path);
            Assert.Throws<SqliteException>(() => Execute(c, "INSERT INTO hotspot_create_acknowledgements(ReservationId,RemoteId) SELECT ReservationId,'*AB' FROM hotspot_create_claims;"));
            return;
        }
        if (scenario == "wrong-scope" || scenario == "stale-scope")
        {
            if (scenario == "stale-scope")
            {
                using var c = DatabaseStore.OpenExisting(file.Path);
                Execute(c, "UPDATE plans SET Name='other';");
            }
            var expected = scenario == "wrong-scope" ? scope with { ServerName = "another" } : scope;
            Assert.Throws<InvalidOperationException>(() => journal.TryRecordAcknowledgement(expected, receipt));
            Assert.Null(journal.ReadAcknowledgement(id));
            return;
        }
        using (var c = DatabaseStore.OpenExisting(file.Path))
        using (var copy = before.OpenRaw()) c.BackupDatabase(copy);
        if (scenario == "concurrent")
        {
            int winners = 0;
            Parallel.For(0, 8, _ =>
            {
                if (new HotspotCreateClaimStore(file.Path).TryRecordAcknowledgement(scope, receipt))
                    Interlocked.Increment(ref winners);
            });
            Assert.Equal(1, winners);
        }
        else Assert.True(journal.TryRecordAcknowledgement(scope, receipt));
        var saved = journal.ReadAcknowledgement(id);
        Assert.NotNull(saved);
        Assert.Equal(returnedId, saved.ReturnedId);
        Assert.False(journal.TryRecordAcknowledgement(scope, receipt));
        Assert.Throws<InvalidOperationException>(() => journal.TryRecordAcknowledgement(scope,
            receipt with { ReturnedId = "*CD" }));
        Assert.False(journal.TryMarkIndeterminate(id));
        Assert.Null(journal.TryClaimForQualification(intent, "lab-server"));
        using (var c = DatabaseStore.OpenExisting(file.Path))
        {
            Assert.Throws<SqliteException>(() => Execute(c, "UPDATE hotspot_create_acknowledgements SET RemoteId='*CD';"));
            Assert.Throws<SqliteException>(() => Execute(c, "DELETE FROM hotspot_create_acknowledgements;"));
            Assert.Throws<SqliteException>(() => Execute(c, "INSERT OR REPLACE INTO hotspot_create_acknowledgements SELECT * FROM hotspot_create_acknowledgements;"));
            Assert.Throws<SqliteException>(() => Execute(c, "UPDATE hotspot_create_claims SET State=3;"));
            using var copy = after.OpenRaw();
            c.BackupDatabase(copy);
        }
        HotspotCreateClaimStore.RequireEquivalentAcknowledgementsForRestore(file.Path, after.Path);
        Assert.Throws<InvalidOperationException>(() => HotspotCreateClaimStore.RequireEquivalentAcknowledgementsForRestore(file.Path, before.Path));
        Assert.Throws<InvalidOperationException>(() => HotspotCreateClaimStore.RequireEquivalentAcknowledgementsForRestore(before.Path, file.Path));
        if (scenario == "restore")
        {
            using (var c = DatabaseStore.OpenExisting(after.Path))
                Execute(c, "DROP TRIGGER hotspot_ack_no_update; UPDATE hotspot_create_acknowledgements SET RemoteId='*CD';");
            Assert.Throws<InvalidOperationException>(() => HotspotCreateClaimStore.RequireEquivalentAcknowledgementsForRestore(file.Path, after.Path));
        }
    }
}
