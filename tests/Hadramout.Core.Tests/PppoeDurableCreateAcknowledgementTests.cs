using Hadramout.Infrastructure;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed partial class DatabaseDurabilityTests
{
    private static PppoeCreateDispatchClaim SeedPppoeAcknowledgementClaim(string path)
    {
        var target = OrdinaryApiTargetContract.Create(SeedPppoeJournalRouter(path), "192.168.1.1");
        Assert.True(new OrdinaryApiTargetStore(path).Enroll(target));
        var intent = new PppoeCreateIntentStore(path).Prepare(CreatePppoeIntent(target));
        return new PppoeCreateClaimStore(path).Claim(intent, Guid.NewGuid());
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("*0123456789abcdef0123456789abcdef", true)]
    public void PppoeAcknowledgementSurvivesReopenAndLegacyUpgrade(string? id, bool migrate)
    {
        using var file = new TestFile();
        var claim = SeedPppoeAcknowledgementClaim(file.Path);
        if (migrate)
        {
            using (var c = DatabaseStore.OpenExisting(file.Path)) RecreateLegacyFixture(c, 40);
            using var upgraded = DatabaseStore.OpenExisting(file.Path);
            Assert.Equal((long)DatabaseStore.CurrentSchemaVersion, Scalar(upgraded, "PRAGMA user_version;"));
        }
        var store = new PppoeCreateAcknowledgementStore(file.Path);
        Assert.Null(store.Read(claim.Intent.OperationId));
        var receipt = new PppoeCreateWireReceipt(claim, PppoeCreateWireOutcome.Acknowledged, id);
        Assert.Equal(receipt, store.Record(receipt));
        Assert.Equal(receipt, new PppoeCreateAcknowledgementStore(file.Path).Read(claim.Intent.OperationId));
        Assert.Equal(receipt, store.Record(receipt));
        Assert.Throws<InvalidOperationException>(() => store.Record(receipt with { ReturnedId = "*A" }));
        Assert.Throws<InvalidOperationException>(() => new PppoeCreateClaimStore(file.Path)
            .Claim(claim.Intent, Guid.NewGuid()));
    }

    [Theory]
    [InlineData("foreign")]
    [InlineData("uncertain")]
    [InlineData("cancelled")]
    [InlineData("storage-failure")]
    public void PppoeAcknowledgementRejectsUnqualifiedOrFailedWrite(string scenario)
    {
        using var file = new TestFile();
        var claim = SeedPppoeAcknowledgementClaim(file.Path);
        var store = new PppoeCreateAcknowledgementStore(file.Path);
        var other = scenario == "foreign"
            ? PppoeCreateDispatchClaim.Claim(claim.Intent, claim.Intent, Guid.NewGuid(), [])
            : claim;
        var receipt = new PppoeCreateWireReceipt(other,
            scenario == "uncertain" ? PppoeCreateWireOutcome.Indeterminate : PppoeCreateWireOutcome.Acknowledged, null);
        if (scenario == "storage-failure")
        {
            using var c = DatabaseStore.OpenExisting(file.Path);
            Execute(c, "CREATE TRIGGER synthetic_ack_failure BEFORE INSERT ON pppoe_create_acknowledgements BEGIN SELECT RAISE(ABORT,'synthetic'); END;");
        }
        if (scenario == "cancelled")
            Assert.ThrowsAny<OperationCanceledException>(() => store.Record(receipt, new CancellationToken(true)));
        else
            Assert.Throws<InvalidOperationException>(() => store.Record(receipt));
        Assert.Null(store.Read(claim.Intent.OperationId));
        Assert.Equal(claim, new PppoeCreateClaimStore(file.Path).Read(claim.Intent.OperationId));
    }

    [Theory]
    [InlineData("UPDATE pppoe_create_acknowledgements SET ReturnedId='*B';")]
    [InlineData("DELETE FROM pppoe_create_acknowledgements;")]
    [InlineData("INSERT OR REPLACE INTO pppoe_create_acknowledgements SELECT * FROM pppoe_create_acknowledgements;")]
    public void PppoeAcknowledgementSqlGuardsPreserveHistory(string sql)
    {
        using var file = new TestFile();
        var claim = SeedPppoeAcknowledgementClaim(file.Path);
        var receipt = new PppoeCreateWireReceipt(claim, PppoeCreateWireOutcome.Acknowledged, null);
        var store = new PppoeCreateAcknowledgementStore(file.Path);
        store.Record(receipt);
        using (var c = DatabaseStore.OpenExisting(file.Path))
            Assert.Throws<SqliteException>(() => Execute(c, sql));
        Assert.Equal(receipt, store.Read(claim.Intent.OperationId));
    }

    [Fact]
    public void PppoeAcknowledgementRestoreRejectsMissingAndAlteredEvidence()
    {
        using var file = new TestFile();
        using var before = new TestFile();
        using var after = new TestFile();
        var claim = SeedPppoeAcknowledgementClaim(file.Path);
        using (var c = DatabaseStore.OpenExisting(file.Path))
        using (var target = before.OpenRaw()) c.BackupDatabase(target);
        new PppoeCreateAcknowledgementStore(file.Path).Record(new(claim, PppoeCreateWireOutcome.Acknowledged, "*A"));
        using (var c = DatabaseStore.OpenExisting(file.Path))
        using (var target = after.OpenRaw()) c.BackupDatabase(target);
        PppoeCreateAcknowledgementStore.RequireEquivalentForRestore(file.Path, after.Path);
        Assert.Throws<InvalidOperationException>(() => PppoeCreateAcknowledgementStore.RequireEquivalentForRestore(file.Path, before.Path));
        using (var candidate = DatabaseStore.OpenExisting(after.Path))
        {
            Execute(candidate, "DROP TRIGGER pppoe_create_ack_no_update; UPDATE pppoe_create_acknowledgements SET ReturnedId='*B';");
            Assert.Throws<InvalidDataException>(() => DatabaseBackup.ValidateConnection(candidate, true));
        }
        Assert.Throws<InvalidOperationException>(() => PppoeCreateAcknowledgementStore.RequireEquivalentForRestore(file.Path, after.Path));
    }
}
