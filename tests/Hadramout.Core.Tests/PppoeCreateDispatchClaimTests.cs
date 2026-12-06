using Hadramout.Infrastructure;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed class PppoeCreateDispatchClaimTests
{
    private static readonly Guid Router = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Operation = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid ClaimId = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly PppoeLocalProfile Profile = new("*A2", "lab-plan", "1M", "yes", null, "");

    private static PppoeCreateIntent Prepare(Guid? operation = null, string name = "lab-user",
        Guid? router = null, string host = "192.168.1.1", int port = 8728,
        PppoeLocalProfile? profile = null)
    {
        var target = OrdinaryApiTargetContract.Create(router ?? Router, host, port);
        var observed = profile ?? Profile;
        return PppoeCreateIntent.Prepare(operation ?? Operation, target, name, observed.Name,
            new(PppoeCreatePreflightState.NoVisibleLocalConflict, observed, name, target));
    }

    [Fact]
    public void ExactFreshIntentAllowsOnlyFirstClaim()
    {
        var intent = Prepare();
        var claim = PppoeCreateDispatchClaim.Claim(intent, Prepare(), ClaimId, []);
        Assert.Equal(intent, claim.Intent);
        Assert.Equal(ClaimId, claim.ClaimId);
        Assert.Throws<InvalidOperationException>(() =>
            PppoeCreateDispatchClaim.Claim(intent, Prepare(), ClaimId, [claim]));
        Assert.Throws<InvalidOperationException>(() =>
            PppoeCreateDispatchClaim.Claim(intent, Prepare(), Guid.NewGuid(), [claim]));
    }

    [Theory]
    [InlineData("empty-id")]
    [InlineData("operation")]
    [InlineData("name")]
    [InlineData("case")]
    [InlineData("router")]
    [InlineData("host")]
    [InlineData("port")]
    [InlineData("profile-id")]
    [InlineData("profile-value")]
    [InlineData("null-empty")]
    public void ClaimRequiresExactPreparedAndFreshScope(string scenario)
    {
        var intent = Prepare();
        var fresh = scenario switch
        {
            "operation" => Prepare(operation: Guid.NewGuid()),
            "name" => Prepare(name: "other"),
            "case" => Prepare(name: "LAB-USER"),
            "router" => Prepare(router: Guid.NewGuid()),
            "host" => Prepare(host: "192.168.1.2"),
            "port" => Prepare(port: 8729),
            "profile-id" => Prepare(profile: Profile with { RemoteId = "*A3" }),
            "profile-value" => Prepare(profile: Profile with { RateLimitRaw = "2M" }),
            "null-empty" => Prepare(profile: Profile with { IdleTimeoutRaw = null }),
            _ => Prepare()
        };
        Assert.Throws<InvalidOperationException>(() => PppoeCreateDispatchClaim.Claim(intent,
            fresh, scenario == "empty-id" ? Guid.Empty : ClaimId, []));
    }

    [Theory]
    [InlineData("same-name")]
    [InlineData("case-name")]
    [InlineData("same-endpoint")]
    [InlineData("changed-endpoint")]
    [InlineData("claim-id")]
    [InlineData("duplicate-history")]
    [InlineData("independent-name")]
    [InlineData("independent-router")]
    public void RetainedClaimsBlockReplayAndAliases(string scenario)
    {
        var first = Prepare();
        var claim = PppoeCreateDispatchClaim.Claim(first, first, ClaimId, []);
        var op = Guid.NewGuid();
        var candidate = scenario switch
        {
            "same-name" => Prepare(operation: op),
            "case-name" => Prepare(operation: op, name: "LAB-USER"),
            "same-endpoint" => Prepare(operation: op, router: Guid.NewGuid()),
            "changed-endpoint" => Prepare(operation: op, host: "192.168.1.2"),
            "independent-router" => Prepare(operation: op, router: Guid.NewGuid(), host: "192.168.1.2"),
            _ => Prepare(operation: op, name: "other")
        };
        PppoeCreateDispatchClaim[] history = scenario == "duplicate-history" ? [claim, claim] : [claim];
        Guid id = scenario == "claim-id" ? ClaimId : Guid.NewGuid();
        if (scenario is "independent-name" or "independent-router")
            Assert.Equal(candidate, PppoeCreateDispatchClaim.Claim(candidate, candidate, id, history).Intent);
        else
            Assert.Throws<InvalidOperationException>(() =>
                PppoeCreateDispatchClaim.Claim(candidate, candidate, id, history));
    }

    [Fact]
    public void RestoreCannotLoseReplaceOrInventClaim()
    {
        var intent = Prepare();
        var a = PppoeCreateDispatchClaim.Claim(intent, intent, ClaimId, []);
        var b = PppoeCreateDispatchClaim.Claim(intent, intent, Guid.NewGuid(), []);
        var other = Prepare(operation: Guid.NewGuid(), name: "other");
        var c = PppoeCreateDispatchClaim.Claim(other, other, Guid.NewGuid(), [a]);
        PppoeCreateDispatchClaim.RequireEquivalent([a, c], [c, a]);
        Assert.Throws<InvalidOperationException>(() => PppoeCreateDispatchClaim.RequireEquivalent([a], []));
        Assert.Throws<InvalidOperationException>(() => PppoeCreateDispatchClaim.RequireEquivalent([a], [b]));
        Assert.Throws<InvalidOperationException>(() => PppoeCreateDispatchClaim.RequireEquivalent([], [a]));
        Assert.Throws<InvalidOperationException>(() => PppoeCreateDispatchClaim.RequireEquivalent([a], [a, a]));
    }

    [Theory]
    [InlineData("match")]
    [InlineData("absent")]
    [InlineData("incomplete")]
    [InlineData("unbound")]
    [InlineData("foreign-target")]
    [InlineData("foreign-name")]
    [InlineData("enabled")]
    [InlineData("any-service")]
    [InlineData("foreign-account")]
    [InlineData("foreign-profile")]
    [InlineData("profile-drift")]
    [InlineData("missing-profile")]
    [InlineData("invalid-id")]
    public void RecoveryFindingsNeverReleaseRetainedClaim(string scenario)
    {
        var intent = Prepare();
        var claim = PppoeCreateDispatchClaim.Claim(intent, intent, ClaimId, []);
        OrdinaryApiTarget? target = scenario switch
        {
            "unbound" => null,
            "foreign-target" => OrdinaryApiTargetContract.Create(Router, "192.168.1.2"),
            _ => intent.Target
        };
        PppoeLocalAccount? account = new("*A1", intent.Username, Profile.Name, "pppoe", true);
        account = scenario switch
        {
            "absent" => null,
            "enabled" => account with { Disabled = false },
            "any-service" => account with { Service = "any" },
            "foreign-account" => account with { Username = "other" },
            "foreign-profile" => account with { Profile = "other" },
            "invalid-id" => account with { RemoteId = "bad" },
            _ => account
        };
        PppoeLocalProfile? profile = scenario switch
        {
            "missing-profile" => null,
            "profile-drift" => Profile with { IdleTimeoutRaw = null },
            _ => Profile
        };
        var expected = scenario switch
        {
            "match" => PppoeCreateRecoveryFinding.MatchingButUnattributed,
            "absent" => PppoeCreateRecoveryFinding.NoVisibleAccount,
            "incomplete" => PppoeCreateRecoveryFinding.Incomplete,
            "unbound" or "foreign-target" or "foreign-name" => PppoeCreateRecoveryFinding.ScopeMismatch,
            _ => PppoeCreateRecoveryFinding.ConflictingObservation
        };
        Assert.Equal(expected, claim.Assess(target, scenario == "foreign-name" ? "other" : intent.Username,
            scenario != "incomplete", account, profile));
        Assert.Throws<InvalidOperationException>(() =>
            PppoeCreateDispatchClaim.Claim(intent, intent, Guid.NewGuid(), [claim]));
    }
}
