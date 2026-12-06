using Hadramout.Infrastructure;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed class PppoeCreateIntentTests
{
    private static readonly Guid Router = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Operation = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly PppoeLocalProfile Profile = new("*A2", "lab-plan", "1M", "yes", null, null);
    private static PppoeCreatePreflight Clear => new(PppoeCreatePreflightState.NoVisibleLocalConflict,
        Profile, "lab-user");

    private static PppoeCreateIntent Prepare(Guid? operation = null, string name = "lab-user",
        string profile = "lab-plan", PppoeCreatePreflight? preflight = null, Guid? router = null,
        string host = "192.168.1.1", int port = 8728)
    {
        var target = OrdinaryApiTargetContract.Create(router ?? Router, host, port);
        return PppoeCreateIntent.Prepare(operation ?? Operation, target,
            name, profile, (preflight ?? Clear) with { ObservedTarget = target });
    }

    [Theory]
    [InlineData("unbound")]
    [InlineData("router")]
    [InlineData("address")]
    [InlineData("port")]
    public void CannotTransferPreparationEvidenceBetweenTargets(string scenario)
    {
        var target = OrdinaryApiTargetContract.Create(Router, "192.168.1.1");
        OrdinaryApiTarget? observed = scenario switch
        {
            "unbound" => null,
            "router" => OrdinaryApiTargetContract.Create(Guid.NewGuid(), target.Host, target.Port),
            "address" => OrdinaryApiTargetContract.Create(Router, "192.168.1.2", target.Port),
            _ => OrdinaryApiTargetContract.Create(Router, target.Host, 8729)
        };
        var foreignEvidence = Clear with { ObservedTarget = observed };
        Assert.Throws<ArgumentException>(() => PppoeCreateIntent.Prepare(
            Operation, target, "lab-user", "lab-plan", foreignEvidence));
    }

    [Fact]
    public void PreparedIntentRetainsExactNameProfileAndEndpoint()
    {
        var intent = Prepare();
        Assert.Equal(Operation, intent.OperationId);
        Assert.Equal(Router, intent.Target.RouterId);
        Assert.Equal("192.168.1.1", intent.Target.Host);
        Assert.Equal(8728, intent.Target.Port);
        Assert.Equal("lab-user", intent.Username);
        Assert.Equal(Profile, intent.ExpectedProfile);
    }

    [Theory]
    [InlineData("missing-name")]
    [InlineData("other-name")]
    [InlineData("case-name")]
    [InlineData("wrong-profile")]
    [InlineData("missing-profile")]
    [InlineData("invalid-profile-id")]
    [InlineData("existing")]
    [InlineData("missing")]
    [InlineData("session")]
    [InlineData("empty-id")]
    [InlineData("invalid-name")]
    public void RejectsUnmatchedOrIncompletePreflight(string scenario)
    {
        var preflight = scenario switch
        {
            "missing-name" => Clear with { ObservedUsername = null },
            "other-name" => Clear with { ObservedUsername = "other-user" },
            "case-name" => Clear with { ObservedUsername = "LAB-USER" },
            "missing-profile" => Clear with { Profile = null },
            "invalid-profile-id" => Clear with { Profile = Profile with { RemoteId = "bad" } },
            "existing" => Clear with { State = PppoeCreatePreflightState.LocalNameVisible },
            "missing" => Clear with { State = PppoeCreatePreflightState.ProfileNotVisible },
            "session" => Clear with { State = PppoeCreatePreflightState.VisibleSessionConflict },
            _ => Clear
        };
        Assert.ThrowsAny<ArgumentException>(() => Prepare(
            operation: scenario == "empty-id" ? Guid.Empty : Operation,
            name: scenario == "invalid-name" ? "*A1" : "lab-user",
            profile: scenario == "wrong-profile" ? "other-plan" : "lab-plan",
            preflight: preflight));
    }

    [Theory]
    [InlineData("new")]
    [InlineData("repeat")]
    [InlineData("duplicate-name")]
    [InlineData("case-duplicate")]
    [InlineData("disable-operation-id")]
    [InlineData("different-disable-name")]
    [InlineData("changed-profile")]
    [InlineData("changed-target")]
    [InlineData("same-endpoint-other-router")]
    [InlineData("different-name")]
    [InlineData("different-router")]
    [InlineData("invalid-retained-set")]
    [InlineData("retained-disable")]
    public void ReservationContractDeniesConflictingHistory(string scenario)
    {
        var first = Prepare();
        Guid other = Guid.NewGuid();
        var candidate = scenario switch
        {
            "duplicate-name" => Prepare(operation: other),
            "case-duplicate" => Prepare(operation: other, name: "LAB-USER",
                preflight: Clear with { ObservedUsername = "LAB-USER" }),
            "changed-profile" => Prepare(profile: "other-plan",
                preflight: Clear with { Profile = Profile with { Name = "other-plan" } }),
            "changed-target" => Prepare(operation: other, host: "192.168.1.2"),
            "same-endpoint-other-router" => Prepare(operation: other, router: other),
            "different-name" => Prepare(operation: other, name: "other-user",
                preflight: Clear with { ObservedUsername = "other-user" }),
            "different-router" => Prepare(operation: other, router: other, host: "192.168.1.2"),
            _ => first
        };
        PppoeCreateIntent[] retained = scenario switch
        {
            "new" or "retained-disable" or "disable-operation-id" or "different-disable-name" => [],
            "invalid-retained-set" => [first, first],
            _ => [first]
        };
        PppoeDisableJournalRow[] disables = scenario is "retained-disable" or "disable-operation-id" or "different-disable-name"
            ? [new(scenario == "disable-operation-id" ? Operation : Guid.NewGuid(), Router, first.Target.Host, first.Target.Port,
                scenario == "retained-disable" ? first.Username : "different-user",
                "*A1", Profile.Name, PppoeDisableIntentState.Prepared)] : [];
        if (scenario is "new" or "repeat" or "different-name" or "different-router" or "different-disable-name")
            Assert.Equal(scenario != "repeat", PppoeCreateIntentContract.RequiresInsert(retained, disables, candidate));
        else Assert.Throws<InvalidOperationException>(() =>
            PppoeCreateIntentContract.RequiresInsert(retained, disables, candidate));
    }
}
