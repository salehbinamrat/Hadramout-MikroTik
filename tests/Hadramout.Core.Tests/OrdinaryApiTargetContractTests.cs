using Hadramout.Infrastructure;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed class OrdinaryApiTargetContractTests
{
    private static readonly Guid Router = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Other = Guid.Parse("22222222-2222-2222-2222-222222222222");

    [Theory]
    [InlineData("10.0.0.1", 8728)]
    [InlineData("172.16.0.1", 8728)]
    [InlineData("172.31.255.254", 8728)]
    [InlineData("192.168.1.1", 9000)]
    public void LocalEnrollmentIsCanonicalExplicitAndNotDeviceIdentity(string host, int port)
    {
        var target = OrdinaryApiTargetContract.Create(Router, host, port);
        Assert.Equal(Router, target.RouterId);
        Assert.Equal(host, target.Host);
        Assert.Equal(port, target.Port);
        Assert.Equal(target, OrdinaryApiTargetContract.Create(Router, host, port));
    }

    [Theory]
    [InlineData("8.8.8.8", 8728)]
    [InlineData("127.0.0.1", 8728)]
    [InlineData("localhost", 8728)]
    [InlineData("192.168.001.001", 8728)]
    [InlineData("172.32.0.1", 8728)]
    [InlineData("169.254.1.1", 8728)]
    [InlineData("::1", 8728)]
    [InlineData("192.168.1.1", 0)]
    [InlineData("192.168.1.1", 65536)]
    public void EnrollmentRejectsUnsupportedEndpoints(string host, int port) =>
        Assert.ThrowsAny<ArgumentException>(() => OrdinaryApiTargetContract.Create(Router, host, port));

    [Fact]
    public void EnrollmentRequiresNonemptyRouterIdentity() =>
        Assert.ThrowsAny<ArgumentException>(() => OrdinaryApiTargetContract.Create(Guid.Empty, "192.168.1.1", 8728));

    [Theory]
    [InlineData("new")]
    [InlineData("same")]
    [InlineData("other")]
    [InlineData("same-router-new-host")]
    [InlineData("same-router-new-port")]
    [InlineData("same-endpoint-new-router")]
    [InlineData("duplicate")]
    [InlineData("tls-enrolled")]
    public void EnrollmentRejectsAliasReplacementAndImplicitTlsDowngrade(string scenario)
    {
        var first = OrdinaryApiTargetContract.Create(Router, "192.168.1.1", 8728);
        var candidate = scenario switch
        {
            "same-router-new-host" => OrdinaryApiTargetContract.Create(Router, "192.168.1.2", 8728),
            "same-router-new-port" => OrdinaryApiTargetContract.Create(Router, "192.168.1.1", 9000),
            "same-endpoint-new-router" => OrdinaryApiTargetContract.Create(Other, "192.168.1.1", 8728),
            "other" => OrdinaryApiTargetContract.Create(Other, "192.168.1.2", 8728),
            _ => first
        };
        OrdinaryApiTarget[] retained = scenario switch
        {
            "new" or "tls-enrolled" => [],
            "duplicate" => [first, first],
            _ => [first]
        };
        Guid[] tls = scenario == "tls-enrolled" ? [Router] : [];
        if (scenario is "new" or "same" or "other")
            Assert.Equal(scenario != "same", OrdinaryApiTargetContract.RequiresInsert(retained, tls, candidate));
        else
            Assert.Throws<InvalidOperationException>(() => OrdinaryApiTargetContract.RequiresInsert(retained, tls, candidate));
    }

    [Theory]
    [InlineData("same")]
    [InlineData("reordered")]
    [InlineData("missing")]
    [InlineData("extra")]
    [InlineData("host")]
    [InlineData("port")]
    [InlineData("duplicate")]
    public void RestoreRequiresExactTargetSet(string scenario)
    {
        var first = OrdinaryApiTargetContract.Create(Router, "192.168.1.1", 8728);
        var second = OrdinaryApiTargetContract.Create(Other, "192.168.1.2", 8728);
        OrdinaryApiTarget[] current = [first, second];
        OrdinaryApiTarget[] candidate = scenario switch
        {
            "same" => [first, second],
            "reordered" => [second, first],
            "missing" => [first],
            "extra" => [first, second, OrdinaryApiTargetContract.Create(Guid.NewGuid(), "192.168.1.3", 8728)],
            "host" => [OrdinaryApiTargetContract.Create(Router, "192.168.1.4", 8728), second],
            "port" => [OrdinaryApiTargetContract.Create(Router, "192.168.1.1", 9000), second],
            _ => [first, first]
        };
        if (scenario is "same" or "reordered")
            OrdinaryApiTargetContract.RequireEquivalent(current, candidate);
        else Assert.Throws<InvalidOperationException>(() => OrdinaryApiTargetContract.RequireEquivalent(current, candidate));
    }

    [Theory]
    [InlineData("same")]
    [InlineData("router")]
    [InlineData("host")]
    [InlineData("port")]
    public void RetainedJournalMustMatchExactEnrollment(string scenario)
    {
        var target = OrdinaryApiTargetContract.Create(Router, "192.168.1.1", 8728);
        var intent = PppoeDisableIntent.Prepare(Guid.NewGuid(), scenario == "router" ? Other : Router,
            scenario == "host" ? "192.168.1.2" : target.Host,
            scenario == "port" ? 9000 : target.Port,
            new(PppoeDisablePreflightState.NoVisibleSessionConflict,
                new("*A1", "lab-user", "lab-plan", "pppoe", false)));
        var row = PppoeDisableJournalRow.FromIntent(intent);
        if (scenario == "same") OrdinaryApiTargetContract.RequireJournalScope(target, row);
        else Assert.Throws<InvalidOperationException>(() => OrdinaryApiTargetContract.RequireJournalScope(target, row));
    }
}
