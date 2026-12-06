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
    [InlineData("match")]
    [InlineData("bare")]
    [InlineData("absent")]
    [InlineData("no-ack")]
    [InlineData("wrong-id")]
    [InlineData("wrong-match-flag")]
    [InlineData("invalid-id")]
    [InlineData("wrong-scope")]
    [InlineData("stale-scope")]
    [InlineData("concurrent")]
    [InlineData("migration")]
    [InlineData("restore")]
    [SupportedOSPlatform("windows")]
    public void HotspotPositiveObservationIsBoundAndImmutable(string scenario)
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
        if (scenario == "no-ack")
        {
            Assert.Throws<InvalidOperationException>(() => journal.ReadAcknowledgedScope(id));
            using var c = DatabaseStore.OpenExisting(file.Path);
            Assert.Throws<SqliteException>(() => Execute(c, "INSERT INTO hotspot_disabled_observations(ReservationId,RemoteId) SELECT ReservationId,'*AB' FROM hotspot_create_claims;"));
            return;
        }
        string? returned = scenario == "bare" ? null : "*AB";
        Assert.True(journal.TryRecordAcknowledgement(scope, new(HotspotCreateWireOutcome.Acknowledged, returned)));
        if (scenario == "migration")
        {
            using (var c = DatabaseStore.OpenExisting(file.Path)) RecreateLegacyFixture(c, 33);
            using (var c = DatabaseStore.OpenExisting(file.Path))
                Assert.Equal((long)DatabaseStore.CurrentSchemaVersion, Scalar(c, "PRAGMA user_version;"));
        }
        var expected = journal.ReadAcknowledgedScope(id);
        Assert.Equal(scope, expected.Scope);
        Assert.Equal(returned, expected.Acknowledgement.ReturnedId);
        Assert.Null(journal.ReadDisabledObservationId(id));
        var observed = new HotspotDisabledObservation("*AB", returned is not null);
        if (scenario == "absent")
        {
            Assert.False(journal.TryRecordDisabledObservation(expected, null));
            Assert.Null(journal.ReadDisabledObservationId(id));
            return;
        }
        if (scenario is "wrong-id" or "wrong-match-flag" or "invalid-id")
        {
            var bad = scenario switch
            {
                "wrong-id" => observed with { RemoteId = "*CD" },
                "wrong-match-flag" => observed with { ReturnedIdMatched = false },
                _ => observed with { RemoteId = "*ZZ" }
            };
            Assert.Throws<ArgumentException>(() => journal.TryRecordDisabledObservation(expected, bad));
            Assert.Null(journal.ReadDisabledObservationId(id));
            using var c = DatabaseStore.OpenExisting(file.Path);
            Assert.Throws<SqliteException>(() => Execute(c, "INSERT INTO hotspot_disabled_observations(ReservationId,RemoteId) SELECT ReservationId,'*CD' FROM hotspot_create_acknowledgements;"));
            return;
        }
        if (scenario is "wrong-scope" or "stale-scope")
        {
            if (scenario == "stale-scope")
            {
                using var c = DatabaseStore.OpenExisting(file.Path);
                Execute(c, "UPDATE plans SET Name='other';");
            }
            var target = scenario == "wrong-scope" ? expected with { Scope = scope with { ServerName = "another" } } : expected;
            Assert.Throws<InvalidOperationException>(() => journal.TryRecordDisabledObservation(target, observed));
            Assert.Null(journal.ReadDisabledObservationId(id));
            return;
        }
        using (var c = DatabaseStore.OpenExisting(file.Path))
        using (var copy = before.OpenRaw()) c.BackupDatabase(copy);
        if (scenario == "concurrent")
        {
            int winners = 0;
            Parallel.For(0, 8, _ =>
            {
                if (new HotspotCreateClaimStore(file.Path).TryRecordDisabledObservation(expected, observed))
                    Interlocked.Increment(ref winners);
            });
            Assert.Equal(1, winners);
        }
        else Assert.True(journal.TryRecordDisabledObservation(expected, observed));
        Assert.Equal("*AB", journal.ReadDisabledObservationId(id));
        Assert.False(journal.TryRecordDisabledObservation(expected, observed));
        if (returned is null)
            Assert.Throws<InvalidOperationException>(() => journal.TryRecordDisabledObservation(expected, observed with { RemoteId = "*CD" }));
        Assert.False(journal.TryMarkIndeterminate(id));
        Assert.Null(journal.TryClaimForQualification(intent, "lab-server"));
        using (var c = DatabaseStore.OpenExisting(file.Path))
        {
            Assert.Throws<SqliteException>(() => Execute(c, "UPDATE hotspot_disabled_observations SET RemoteId='*CD';"));
            Assert.Throws<SqliteException>(() => Execute(c, "DELETE FROM hotspot_disabled_observations;"));
            Assert.Throws<SqliteException>(() => Execute(c, "INSERT OR REPLACE INTO hotspot_disabled_observations SELECT * FROM hotspot_disabled_observations;"));
            using var copy = after.OpenRaw();
            c.BackupDatabase(copy);
        }
        HotspotCreateClaimStore.RequireEquivalentDisabledObservationsForRestore(file.Path, after.Path);
        Assert.Throws<InvalidOperationException>(() => HotspotCreateClaimStore.RequireEquivalentDisabledObservationsForRestore(file.Path, before.Path));
        Assert.Throws<InvalidOperationException>(() => HotspotCreateClaimStore.RequireEquivalentDisabledObservationsForRestore(before.Path, file.Path));
        if (scenario == "restore")
        {
            using (var c = DatabaseStore.OpenExisting(after.Path))
                Execute(c, "DROP TRIGGER hotspot_observation_no_update; UPDATE hotspot_disabled_observations SET RemoteId='*CD';");
            Assert.Throws<InvalidOperationException>(() => HotspotCreateClaimStore.RequireEquivalentDisabledObservationsForRestore(file.Path, after.Path));
        }
    }
}
