using Hadramout.Infrastructure;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed partial class DatabaseDurabilityTests
{
    private static PppoeDisabledQualification ObservePppoe(PppoeCreateDispatchClaim claim,
        string id = "*A1", bool matched = false) => new(claim, new(id, matched), claim.Intent.ExpectedProfile);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PppoePositiveObservationSurvivesReopenWithItsOriginalReceiptState(bool hasReceipt)
    {
        using var file = new TestFile();
        var claim = SeedPppoeAcknowledgementClaim(file.Path);
        var store = new PppoeCreateAcknowledgementStore(file.Path);
        var receipt = new PppoeCreateWireReceipt(claim, PppoeCreateWireOutcome.Acknowledged, "*A1");
        if (hasReceipt) store.Record(receipt);
        var observation = ObservePppoe(claim, matched: hasReceipt);
        Assert.Equal(observation, store.RecordObservation(observation));
        Assert.Equal(observation, store.RecordObservation(observation));
        var restored = Assert.IsType<PppoeCreateEvidence>(
            new PppoeCreateAcknowledgementStore(file.Path).ReadEvidence(claim.Intent.OperationId));
        Assert.Equal(observation, restored.Observation);
        Assert.Equal(hasReceipt ? receipt : null, restored.Acknowledgement);
        if (!hasReceipt) Assert.Throws<InvalidOperationException>(() => store.Record(receipt));
        Assert.Throws<InvalidOperationException>(() => new PppoeCreateClaimStore(file.Path)
            .Claim(claim.Intent, Guid.NewGuid()));
    }

    [Fact]
    public void PppoeObservationMigrationRetainsBareReceiptAndDoesNotInventObservation()
    {
        using var file = new TestFile();
        var claim = SeedPppoeAcknowledgementClaim(file.Path);
        var store = new PppoeCreateAcknowledgementStore(file.Path);
        var receipt = store.Record(new(claim, PppoeCreateWireOutcome.Acknowledged, null));
        using (var c = DatabaseStore.OpenExisting(file.Path))
        {
            RecreateLegacyFixture(c, 41);
            DatabaseBackup.ValidateConnection(c, fullIntegrityCheck: true, allowLegacyVersion: true);
        }
        using (var upgraded = DatabaseStore.OpenExisting(file.Path))
            Assert.Equal(42L, Scalar(upgraded, "PRAGMA user_version;"));
        var row = Assert.IsType<PppoeCreateEvidence>(store.ReadEvidence(claim.Intent.OperationId));
        Assert.Equal(receipt, row.Acknowledgement);
        Assert.Null(row.Observation);
        var observation = ObservePppoe(claim);
        Assert.Equal(observation, store.RecordObservation(observation));
    }

    [Theory]
    [InlineData(40)]
    [InlineData(41)]
    public void PppoePreviousDatabaseVersionsRequireExplicitLegacyValidation(int version)
    {
        using var file = new TestFile();
        SeedPppoeAcknowledgementClaim(file.Path);
        using var c = DatabaseStore.OpenExisting(file.Path);
        RecreateLegacyFixture(c, version);
        Assert.Throws<InvalidDataException>(() => DatabaseBackup.ValidateConnection(c, true));
        DatabaseBackup.ValidateConnection(c, fullIntegrityCheck: true, allowLegacyVersion: true);
        Execute(c, $"PRAGMA user_version={DatabaseStore.CurrentSchemaVersion + 1};");
        Assert.Throws<InvalidDataException>(() =>
            DatabaseBackup.ValidateConnection(c, fullIntegrityCheck: true, allowLegacyVersion: true));
    }

    [Theory]
    [InlineData("wrong-id")]
    [InlineData("wrong-flag")]
    [InlineData("changed-profile")]
    [InlineData("cancelled")]
    public void PppoeObservedEvidenceFailsClosedWithoutRemovingReceipt(string scenario)
    {
        using var file = new TestFile();
        var claim = SeedPppoeAcknowledgementClaim(file.Path);
        var store = new PppoeCreateAcknowledgementStore(file.Path);
        var receipt = store.Record(new(claim, PppoeCreateWireOutcome.Acknowledged, "*A1"));
        var observation = ObservePppoe(claim, matched: true);
        if (scenario == "wrong-id") observation = ObservePppoe(claim, "*B2", true);
        if (scenario == "wrong-flag") observation = ObservePppoe(claim);
        if (scenario == "changed-profile")
            observation = observation with { ObservedProfile = claim.Intent.ExpectedProfile with { RateLimitRaw = "7M" } };
        if (scenario == "cancelled")
            Assert.ThrowsAny<OperationCanceledException>(() => store.RecordObservation(observation, new CancellationToken(true)));
        else Assert.Throws<InvalidOperationException>(() => store.RecordObservation(observation));
        var row = Assert.IsType<PppoeCreateEvidence>(store.ReadEvidence(claim.Intent.OperationId));
        Assert.Equal(receipt, row.Acknowledgement);
        Assert.Null(row.Observation);
    }

    [Fact]
    public void PppoeRecoverySqlGuardsAndRestorePreserveIndependentEvidence()
    {
        using var file = new TestFile();
        using var backup = new TestFile();
        var claim = SeedPppoeAcknowledgementClaim(file.Path);
        var store = new PppoeCreateAcknowledgementStore(file.Path);
        using (var c = DatabaseStore.OpenExisting(file.Path))
        using (var copy = backup.OpenRaw()) c.BackupDatabase(copy);
        store.RecordObservation(ObservePppoe(claim));
        Assert.Throws<InvalidOperationException>(() =>
            PppoeCreateAcknowledgementStore.RequireEquivalentForRestore(file.Path, backup.Path));
        using (var c = DatabaseStore.OpenExisting(file.Path))
        {
            Assert.Throws<SqliteException>(() => Execute(c, "UPDATE pppoe_create_observations SET RemoteId='*B2';"));
            Assert.Throws<SqliteException>(() => Execute(c, "DELETE FROM pppoe_create_observations;"));
            Assert.Throws<SqliteException>(() => Execute(c,
                "INSERT INTO pppoe_create_acknowledgements SELECT OperationId,ClaimId,NULL FROM pppoe_create_observations;"));
            using var copy = backup.OpenRaw();
            c.BackupDatabase(copy);
        }
        PppoeCreateAcknowledgementStore.RequireEquivalentForRestore(file.Path, backup.Path);
    }
}
