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
    [InlineData("valid")]
    [InlineData("invalid-all")]
    [InlineData("invalid-opaque")]
    [InlineData("missing-credential")]
    [InlineData("stale")]
    [InlineData("legacy")]
    [InlineData("restore")]
    [InlineData("different-server")]
    [SupportedOSPlatform("windows")]
    public void HotspotClaimServerScopeIsAtomicImmutableAndNeverInferred(string scenario)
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
        var journal = new HotspotCreateClaimStore(file.Path);
        if (scenario != "missing-credential") new HotspotVoucherCredentialStore(file.Path).SaveUsernameOnly(id);
        if (scenario == "legacy")
        {
            using (var c = DatabaseStore.OpenExisting(file.Path))
            {
                RecreateLegacyFixture(c, 31);
                Execute(c, "INSERT INTO hotspot_create_claims(ReservationId,State) SELECT ReservationId,2 FROM hotspot_voucher_credentials;");
            }
            using (var c = DatabaseStore.OpenExisting(file.Path))
            {
                Assert.Equal((long)DatabaseStore.CurrentSchemaVersion, Scalar(c, "PRAGMA user_version;"));
                Assert.Throws<SqliteException>(() => Execute(c, "INSERT INTO hotspot_claim_servers(ReservationId,ServerName) SELECT ReservationId,'lab-server' FROM hotspot_create_claims;"));
            }
            Assert.Equal(HotspotCreateClaimState.DispatchStarted, journal.Read(id));
            Assert.Null(journal.TryClaimForQualification(intent, "lab-server"));
            Assert.Throws<InvalidOperationException>(() => journal.ReadBoundScope(id));
            return;
        }
        if (scenario is "invalid-all" or "invalid-opaque" or "missing-credential")
        {
            if (scenario == "missing-credential") Assert.Null(journal.TryClaimForQualification(intent, "lab-server"));
            else Assert.Throws<ArgumentException>(() => journal.TryClaimForQualification(intent, scenario == "invalid-all" ? "ALL" : "*1"));
            Assert.Null(journal.Read(id));
            using var c = DatabaseStore.OpenExisting(file.Path);
            Assert.Equal(0L, Scalar(c, "SELECT count(*) FROM hotspot_claim_servers;"));
            return;
        }
        using (var c = DatabaseStore.OpenExisting(file.Path))
        {
            Assert.Throws<SqliteException>(() => Execute(c, "INSERT INTO hotspot_create_claims(ReservationId,State) SELECT ReservationId,2 FROM hotspot_voucher_credentials;"));
            using var copy = before.OpenRaw();
            c.BackupDatabase(copy);
        }
        using (var lease = journal.TryClaimForQualification(intent, "lab-server")) Assert.NotNull(lease);
        var scope = journal.ReadBoundScope(id);
        Assert.Equal(intent, scope.Intent);
        Assert.Equal("lab-server", scope.ServerName);
        Assert.Equal(HotspotCreateClaimState.DispatchStarted, scope.State);
        Assert.Null(journal.TryClaimForQualification(intent, "another-server"));
        using (var c = DatabaseStore.OpenExisting(file.Path))
        {
            Assert.Throws<SqliteException>(() => Execute(c, "UPDATE hotspot_claim_servers SET ServerName='other';"));
            Assert.Throws<SqliteException>(() => Execute(c, "DELETE FROM hotspot_claim_servers;"));
            Assert.Throws<SqliteException>(() => Execute(c, "INSERT OR REPLACE INTO hotspot_claim_servers SELECT ReservationId,'other' FROM hotspot_claim_servers;"));
            using var copy = after.OpenRaw();
            c.BackupDatabase(copy);
        }
        HotspotCreateClaimStore.RequireEquivalentServerScopesForRestore(file.Path, after.Path);
        Assert.Throws<InvalidOperationException>(() => HotspotCreateClaimStore.RequireEquivalentServerScopesForRestore(file.Path, before.Path));
        Assert.Throws<InvalidOperationException>(() => HotspotCreateClaimStore.RequireEquivalentServerScopesForRestore(before.Path, file.Path));
        if (scenario == "different-server")
        {
            using (var c = DatabaseStore.OpenExisting(after.Path))
                Execute(c, "DROP TRIGGER hotspot_claim_server_no_update; UPDATE hotspot_claim_servers SET ServerName='other';");
            Assert.Throws<InvalidOperationException>(() => HotspotCreateClaimStore.RequireEquivalentServerScopesForRestore(file.Path, after.Path));
        }
        if (scenario == "stale")
        {
            using (var c = DatabaseStore.OpenExisting(file.Path)) Execute(c, "UPDATE plans SET Name='other';");
            Assert.Throws<InvalidOperationException>(() => journal.ReadBoundScope(id));
        }
        else
        {
            Assert.True(journal.TryMarkIndeterminate(id));
            Assert.Equal(HotspotCreateClaimState.Indeterminate, journal.ReadBoundScope(id).State);
            Assert.Equal("lab-server", journal.ReadBoundScope(id).ServerName);
        }
    }
}
