using Hadramout.Infrastructure;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed class PppoeCreateEvidenceContractTests
{
    private static PppoeCreateDispatchClaim Claim(string name = "lab-user")
    {
        var target = OrdinaryApiTargetContract.Create(Guid.NewGuid(), "192.168.1.1", 8728);
        var profile = new PppoeLocalProfile("*A2", "lab-plan", "1M", "yes", null, "");
        var intent = PppoeCreateIntent.Prepare(Guid.NewGuid(), target, name, profile.Name,
            new(PppoeCreatePreflightState.NoVisibleLocalConflict, profile, name, target));
        return PppoeCreateDispatchClaim.Claim(intent, intent, Guid.NewGuid(), []);
    }

    private static PppoeDisabledQualification Observation(PppoeCreateDispatchClaim claim,
        string id = "*B2", bool matched = false) => new(claim, new(id, matched), claim.Intent.ExpectedProfile);

    [Theory]
    [InlineData(null)]
    [InlineData("*B2")]
    public void AcknowledgementAndObservationAreIdempotentAndNeverUnconsumeClaim(string? id)
    {
        var claim = Claim();
        var receipt = new PppoeCreateWireReceipt(claim, PppoeCreateWireOutcome.Acknowledged, id);
        var received = PppoeCreateEvidenceContract.RecordAcknowledgement(claim, null, receipt);
        Assert.Null(received.Observation);
        Assert.Equal(receipt, received.Acknowledgement);
        var observation = Observation(claim, matched: id is not null);
        var combined = PppoeCreateEvidenceContract.RecordObservation(claim, received, observation);
        Assert.Equal(observation, combined.Observation);
        Assert.Same(combined, PppoeCreateEvidenceContract.RecordAcknowledgement(claim, combined, receipt));
        Assert.Same(combined, PppoeCreateEvidenceContract.RecordObservation(claim, combined, observation));
        Assert.Throws<InvalidOperationException>(() => PppoeCreateDispatchClaim.Claim(
            claim.Intent, claim.Intent, Guid.NewGuid(), [combined.Claim]));
    }

    [Fact]
    public void RecoveryObservationCannotAcquireAReceiptOrBeReplaced()
    {
        var claim = Claim();
        var recovery = PppoeCreateEvidenceContract.RecordObservation(claim, null, Observation(claim));
        Assert.Null(recovery.Acknowledgement);
        Assert.Throws<InvalidOperationException>(() => PppoeCreateEvidenceContract.RecordAcknowledgement(
            claim, recovery, new(claim, PppoeCreateWireOutcome.Acknowledged, null)));
        Assert.Throws<InvalidOperationException>(() => PppoeCreateEvidenceContract.RecordObservation(
            claim, recovery, Observation(claim, "*B3")));
    }

    [Theory]
    [InlineData("indeterminate")]
    [InlineData("malformed-id")]
    [InlineData("foreign-claim")]
    public void InvalidReceiptCannotBecomeAcknowledgement(string scenario)
    {
        var claim = Claim();
        var receipt = new PppoeCreateWireReceipt(scenario == "foreign-claim" ? Claim() : claim,
            scenario == "indeterminate" ? PppoeCreateWireOutcome.Indeterminate : PppoeCreateWireOutcome.Acknowledged,
            scenario == "malformed-id" ? "not an opaque ID" : null);
        Assert.Throws<InvalidOperationException>(() => PppoeCreateEvidenceContract.RecordAcknowledgement(
            claim, null, receipt));
    }

    [Theory]
    [InlineData("remote-id")]
    [InlineData("match-flag")]
    [InlineData("profile")]
    [InlineData("foreign-claim")]
    public void ConflictingObservationIsRejected(string scenario)
    {
        var claim = Claim();
        var evidence = PppoeCreateEvidenceContract.RecordAcknowledgement(claim, null,
            new(claim, PppoeCreateWireOutcome.Acknowledged, "*B2"));
        var observation = Observation(claim, matched: true);
        observation = scenario switch
        {
            "remote-id" => Observation(claim, "*B3", true),
            "match-flag" => Observation(claim),
            "profile" => observation with { ObservedProfile = observation.ObservedProfile with { IdleTimeoutRaw = null } },
            _ => Observation(Claim(), matched: true)
        };
        Assert.Throws<InvalidOperationException>(() => PppoeCreateEvidenceContract.RecordObservation(
            claim, evidence, observation));
    }

    [Fact]
    public void RestoreRejectsLostInventedDuplicateChangedAndUnboundEvidence()
    {
        var claim = Claim();
        var receipt = new PppoeCreateWireReceipt(claim, PppoeCreateWireOutcome.Acknowledged, null);
        var row = PppoeCreateEvidenceContract.RecordAcknowledgement(claim, null, receipt);
        PppoeCreateEvidenceContract.RequireEquivalent([claim], [row], [row]);
        Assert.Throws<InvalidOperationException>(() => PppoeCreateEvidenceContract.RequireEquivalent([claim], [row], []));
        Assert.Throws<InvalidOperationException>(() => PppoeCreateEvidenceContract.RequireEquivalent([claim], [], [row]));
        Assert.Throws<InvalidOperationException>(() => PppoeCreateEvidenceContract.RequireEquivalent([claim], [row], [row, row]));
        Assert.Throws<InvalidOperationException>(() => PppoeCreateEvidenceContract.RequireEquivalent([claim], [row],
            [row with { Acknowledgement = receipt with { ReturnedId = "*B2" } }]));
        Assert.Throws<InvalidOperationException>(() => PppoeCreateEvidenceContract.RequireEquivalent([], [row], [row]));
    }
}
