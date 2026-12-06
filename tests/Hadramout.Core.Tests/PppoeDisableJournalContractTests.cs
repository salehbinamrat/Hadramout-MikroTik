using Hadramout.Infrastructure;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed class PppoeDisableJournalContractTests
{
    private static readonly Guid Router = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Operation = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private static PppoeDisableJournalRow Row(Guid? operation = null) =>
        PppoeDisableJournalRow.FromIntent(PppoeDisableIntent.Prepare(operation ?? Operation, Router,
            "192.168.1.1", 8728, new(PppoeDisablePreflightState.NoVisibleSessionConflict,
                new("*A1", "lab-user", "lab-plan", "pppoe", false))));

    [Theory]
    [InlineData(1, 2, true)]
    [InlineData(2, 3, true)]
    [InlineData(2, 4, true)]
    [InlineData(1, 1, false)]
    [InlineData(1, 3, false)]
    [InlineData(1, 4, false)]
    [InlineData(2, 1, false)]
    [InlineData(2, 2, false)]
    [InlineData(3, 2, false)]
    [InlineData(3, 4, false)]
    [InlineData(4, 2, false)]
    [InlineData(4, 3, false)]
    [InlineData(99, 2, false)]
    [InlineData(2, 99, false)]
    public void CandidateTransitionCannotReopenOrSkipClaim(int from, int to, bool allowed)
    {
        var original = Row() with { State = (PppoeDisableIntentState)from };
        if (!allowed)
            Assert.Throws<InvalidOperationException>(() => PppoeDisableJournalContract.Advance(
                original, (PppoeDisableIntentState)to));
        else
        {
            var next = PppoeDisableJournalContract.Advance(original, (PppoeDisableIntentState)to);
            Assert.Equal(original with { State = (PppoeDisableIntentState)to }, next);
            Assert.Equal((PppoeDisableIntentState)from, original.State);
        }
    }

    [Theory]
    [InlineData("same")]
    [InlineData("reordered")]
    [InlineData("missing")]
    [InlineData("extra")]
    [InlineData("rollback")]
    [InlineData("changed-router")]
    [InlineData("changed-host")]
    [InlineData("changed-port")]
    [InlineData("changed-name")]
    [InlineData("changed-id")]
    [InlineData("changed-profile")]
    [InlineData("duplicate")]
    [InlineData("invalid-identical")]
    public void RestoreCannotLoseOrAlterAnyRetainedIntent(string scenario)
    {
        var first = Row() with { State = PppoeDisableIntentState.Indeterminate };
        var second = Row(Guid.Parse("33333333-3333-3333-3333-333333333333")) with { Username = "other-user" };
        PppoeDisableJournalRow[] current = [first, second];
        PppoeDisableJournalRow[] candidate = scenario switch
        {
            "same" => [first, second],
            "reordered" => [second, first],
            "missing" => [first],
            "extra" => [first, second, Row(Guid.Parse("44444444-4444-4444-4444-444444444444"))],
            "rollback" => [first with { State = PppoeDisableIntentState.Prepared }, second],
            "changed-router" => [first with { RouterId = Operation }, second],
            "changed-host" => [first with { Host = "192.168.1.2" }, second],
            "changed-port" => [first with { Port = 8729 }, second],
            "changed-name" => [first with { Username = "changed" }, second],
            "changed-id" => [first with { RemoteId = "*B1" }, second],
            "changed-profile" => [first with { ProfileName = "other-plan" }, second],
            "duplicate" => [first, first],
            _ => [first with { Host = "8.8.8.8" }, second]
        };
        if (scenario == "invalid-identical") current = candidate;
        if (scenario is "same" or "reordered")
            PppoeDisableJournalContract.RequireEquivalent(current, candidate);
        else
            Assert.Throws<InvalidOperationException>(() =>
                PppoeDisableJournalContract.RequireEquivalent(current, candidate));
    }

    [Fact]
    public void InitialRowPreservesScopeWithoutCredentials()
    {
        var row = Row();
        Assert.Equal(Operation, row.OperationId);
        Assert.Equal(Router, row.RouterId);
        Assert.Equal("192.168.1.1", row.Host);
        Assert.Equal(8728, row.Port);
        Assert.Equal("*A1", row.RemoteId);
        Assert.Equal("lab-user", row.Username);
        Assert.Equal("lab-plan", row.ProfileName);
        Assert.Equal(PppoeDisableIntentState.Prepared, row.State);
    }
}
