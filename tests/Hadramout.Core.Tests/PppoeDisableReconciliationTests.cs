using Hadramout.Infrastructure;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed class PppoeDisableReconciliationTests
{
    private static readonly Guid RouterId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid OperationId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly PppoeLocalAccount Account = new("*A1", "lab-user", "lab-plan", "pppoe", false);

    private static PppoeDisableIntent Intent() => PppoeDisableIntent.Prepare(OperationId, RouterId,
        "192.168.1.1", 8728, new(PppoeDisablePreflightState.NoVisibleSessionConflict, Account));

    [Theory]
    [InlineData("absent")]
    [InlineData("already-disabled")]
    [InlineData("session")]
    [InlineData("other-service")]
    [InlineData("invalid-id")]
    [InlineData("invalid-profile")]
    [InlineData("disabled-clear")]
    [InlineData("bad-host")]
    [InlineData("bad-port")]
    [InlineData("empty-operation")]
    [InlineData("empty-router")]
    public void PrepareRejectsUnqualifiedScope(string scenario)
    {
        Guid operation = scenario == "empty-operation" ? Guid.Empty : OperationId;
        Guid router = scenario == "empty-router" ? Guid.Empty : RouterId;
        string host = scenario == "bad-host" ? "8.8.8.8" : "192.168.1.1";
        int port = scenario == "bad-port" ? 0 : 8728;
        var preflight = scenario switch
        {
            "absent" => new PppoeDisablePreflight(PppoeDisablePreflightState.LocalAccountNotVisible),
            "already-disabled" => new(PppoeDisablePreflightState.AlreadyDisabled, Account with { Disabled = true }),
            "session" => new(PppoeDisablePreflightState.VisibleSessionConflict, Account),
            "other-service" => new(PppoeDisablePreflightState.NoVisibleSessionConflict, Account with { Service = "any" }),
            "invalid-id" => new(PppoeDisablePreflightState.NoVisibleSessionConflict, Account with { RemoteId = "bad" }),
            "invalid-profile" => new(PppoeDisablePreflightState.NoVisibleSessionConflict, Account with { Profile = "*A2" }),
            "disabled-clear" => new(PppoeDisablePreflightState.NoVisibleSessionConflict, Account with { Disabled = true }),
            _ => new(PppoeDisablePreflightState.NoVisibleSessionConflict, Account)
        };
        Assert.ThrowsAny<ArgumentException>(() =>
            PppoeDisableIntent.Prepare(operation, router, host, port, preflight));
    }

    [Theory]
    [InlineData("prepared", (int)PppoeDisableReviewState.NoDispatchRecorded)]
    [InlineData("dispatch-started", (int)PppoeDisableReviewState.DisabledVisibleUnattributed)]
    [InlineData("indeterminate", (int)PppoeDisableReviewState.DisabledVisibleUnattributed)]
    [InlineData("acknowledged", (int)PppoeDisableReviewState.DisabledVisibleUnattributed)]
    [InlineData("enabled", (int)PppoeDisableReviewState.EnabledVisibleUnattributed)]
    [InlineData("absent", (int)PppoeDisableReviewState.AccountNotVisible)]
    [InlineData("disappears", (int)PppoeDisableReviewState.ObservationConflict)]
    [InlineData("changed-disabled", (int)PppoeDisableReviewState.ObservationConflict)]
    [InlineData("different-id", (int)PppoeDisableReviewState.ObservationConflict)]
    [InlineData("different-name", (int)PppoeDisableReviewState.ObservationConflict)]
    [InlineData("different-profile", (int)PppoeDisableReviewState.ObservationConflict)]
    [InlineData("different-service", (int)PppoeDisableReviewState.ObservationConflict)]
    [InlineData("different-router", (int)PppoeDisableReviewState.TargetScopeConflict)]
    [InlineData("different-host", (int)PppoeDisableReviewState.TargetScopeConflict)]
    [InlineData("different-port", (int)PppoeDisableReviewState.TargetScopeConflict)]
    [InlineData("unsupported-version", (int)PppoeDisableReviewState.ObservationConflict)]
    [InlineData("incomplete", (int)PppoeDisableReviewState.IncompleteObservation)]
    [InlineData("session-visible", (int)PppoeDisableReviewState.VisibleSessionConflict)]
    [InlineData("invalid-state", (int)PppoeDisableReviewState.ObservationConflict)]
    public void ReviewNeverTreatsObservationsAsDispatchProof(string scenario, int expected)
    {
        var intent = Intent();
        var state = scenario switch
        {
            "prepared" => PppoeDisableIntentState.Prepared,
            "dispatch-started" => PppoeDisableIntentState.DispatchStarted,
            "acknowledged" => PppoeDisableIntentState.Acknowledged,
            "invalid-state" => (PppoeDisableIntentState)99,
            _ => PppoeDisableIntentState.Indeterminate
        };
        PppoeLocalAccount? first = scenario switch
        {
            "absent" => null,
            "enabled" => Account,
            "different-id" => Account with { RemoteId = "*B1", Disabled = true },
            "different-name" => Account with { Username = "other-user", Disabled = true },
            "different-profile" => Account with { Profile = "other-plan", Disabled = true },
            "different-service" => Account with { Service = "any", Disabled = true },
            _ => Account with { Disabled = true }
        };
        var second = scenario switch
        {
            "disappears" => null,
            "changed-disabled" => Account,
            _ => first
        };
        var observation = new PppoeDisableReviewObservation(
            scenario == "different-router" ? OperationId : RouterId,
            scenario == "different-host" ? "192.168.1.2" : "192.168.1.1",
            scenario == "different-port" ? 8729 : 8728,
            scenario == "unsupported-version" ? "8.0.1" : "7.21.1",
            scenario != "incomplete", first, second, scenario == "session-visible");
        Assert.Equal((PppoeDisableReviewState)expected, PppoeDisableReconciliation.Classify(intent, state, observation));
    }
}
