using Hadramout.Infrastructure;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed class UserManager7ExpectedPolicyTests
{
    private static (UserManager7ExpectedPolicy Expected, UserManager7PositiveLinkPolicyAudit Audit) Fixture()
    {
        var intent = new UserManager7CreateIntent(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            Guid.NewGuid(), Guid.NewGuid(), "001", "local-day", new string('A', 64), "day", "voucher");
        var claim = new UserManager7ProfileLinkClaim("*1", "*2", "*3", UserManager7ProfileLinkClaimState.DispatchStarted);
        var scope = new UserManager7PositiveLinkScope(
            new(intent, UserManager7CreateClaimState.DispatchStarted, "*1", false),
            claim, "*4", new(null), null);
        var policy = new UserManager7LinkedPolicy(new("*2", "day", "1d", "first-auth", "1"),
            [new("*5", "day", "base", "00:00:00", "23:59:59", "monday"),
             new("*6", "day", "night", "01:00:00", "03:00:00", "tuesday")],
            [new("*7", "base", "0", null, "100", "1h", "1000", "2000", "daily", "00:00:00"),
             new("*8", "night", null, null, "200", "2h", null, null, null, null)]);
        return (new(intent.PlanId, intent.BackendId, intent.RouterId, intent.PlanName,
            intent.LeafSha256, intent.GroupName, claim.GroupRemoteId, policy),
            new(scope, new("*4", "001", "day", "running", null), policy));
    }

    [Fact]
    public void MatchIsOrderIndependentAndSnapshotIsDetached()
    {
        var (expected, audit) = Fixture();
        var links = expected.Policy.Links.ToArray();
        var limits = expected.Policy.Limitations.ToArray();
        var snapshot = UserManager7PolicyComparison.Snapshot(expected with
            { Policy = expected.Policy with { Links = links, Limitations = limits } });
        links[0] = links[0] with { WeekdaysRaw = "friday" };
        limits[0] = limits[0] with { TransferLimitRaw = "999" };
        UserManager7PolicyComparison.RequireMatch(snapshot, audit with { Policy = audit.Policy with
            { Links = audit.Policy.Links.Reverse().ToArray(), Limitations = audit.Policy.Limitations.Reverse().ToArray() } });
        Assert.Throws<InvalidDataException>(() => UserManager7PolicyComparison.RequireMatch(
            expected with { Policy = expected.Policy with { Links = links, Limitations = limits } }, audit));
    }

    [Theory]
    [InlineData("plan")]
    [InlineData("backend")]
    [InlineData("router")]
    [InlineData("plan-name")]
    [InlineData("pin")]
    [InlineData("group-name")]
    [InlineData("group-id")]
    [InlineData("profile-id")]
    [InlineData("assignment-id")]
    [InlineData("username")]
    public void RejectDifferentBoundIdentities(string field)
    {
        var (expected, audit) = Fixture();
        expected = field switch
        {
            "plan" => expected with { PlanId = Guid.NewGuid() },
            "backend" => expected with { BackendId = Guid.NewGuid() },
            "router" => expected with { RouterId = Guid.NewGuid() },
            "plan-name" => expected with { PlanName = "other" },
            "pin" => expected with { LeafSha256 = new string('B', 64) },
            "group-name" => expected with { GroupName = "other" },
            "group-id" => expected with { GroupRemoteId = "*9" },
            "profile-id" => expected with { Policy = expected.Policy with
                { Profile = expected.Policy.Profile with { RemoteId = "*9" } } },
            _ => expected
        };
        if (field == "assignment-id") audit = audit with { Observation = audit.Observation with { RemoteId = "*9" } };
        if (field == "username") audit = audit with { Observation = audit.Observation with { Username = "002" } };
        Assert.Throws<InvalidDataException>(() => UserManager7PolicyComparison.RequireMatch(expected, audit));
    }

    [Theory]
    [InlineData("validity")]
    [InlineData("shared")]
    [InlineData("window")]
    [InlineData("weekdays")]
    [InlineData("zero")]
    [InlineData("empty")]
    [InlineData("transfer")]
    [InlineData("uptime")]
    [InlineData("direction")]
    [InlineData("reset")]
    [InlineData("replacement")]
    public void RejectAnyRawPolicyDrift(string field)
    {
        var (expected, audit) = Fixture();
        var profile = audit.Policy.Profile;
        var links = audit.Policy.Links.ToArray();
        var limits = audit.Policy.Limitations.ToArray();
        switch (field)
        {
            case "validity": profile = profile with { ValidityRaw = "2d" }; break;
            case "shared": profile = profile with { OverrideSharedUsersRaw = "2" }; break;
            case "window": links[0] = links[0] with { TillTimeRaw = "12:00:00" }; break;
            case "weekdays": links[0] = links[0] with { WeekdaysRaw = "friday" }; break;
            case "zero": limits[0] = limits[0] with { DownloadLimitRaw = null }; break;
            case "empty": limits[0] = limits[0] with { UploadLimitRaw = "" }; break;
            case "transfer": limits[0] = limits[0] with { TransferLimitRaw = "200" }; break;
            case "uptime": limits[0] = limits[0] with { UptimeLimitRaw = "2h" }; break;
            case "direction": limits[0] = limits[0] with { RateLimitRxRaw = "2000", RateLimitTxRaw = "1000" }; break;
            case "reset": limits[0] = limits[0] with { ResetStartRaw = "01:00:00" }; break;
            case "replacement": limits[0] = limits[0] with { RemoteId = "*9" }; break;
        }
        audit = audit with { Policy = new(profile, links, limits) };
        Assert.Throws<InvalidDataException>(() => UserManager7PolicyComparison.RequireMatch(expected, audit));
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("duplicate-id")]
    [InlineData("duplicate-name")]
    [InlineData("duplicate-link")]
    [InlineData("missing-definition")]
    [InlineData("unreferenced")]
    [InlineData("wrong-profile")]
    [InlineData("assigned")]
    public void RejectMalformedExpectedPolicy(string field)
    {
        var (expected, _) = Fixture();
        var policy = expected.Policy;
        policy = field switch
        {
            "empty" => policy with { Links = [] },
            "duplicate-id" => policy with { Limitations = [policy.Limitations[0], policy.Limitations[1] with { RemoteId = "*7" }] },
            "duplicate-name" => policy with { Limitations = [policy.Limitations[0], policy.Limitations[1] with { Name = "base" }] },
            "duplicate-link" => policy with { Links = [policy.Links[0], policy.Links[1] with { RemoteId = "*5" }] },
            "missing-definition" => policy with { Limitations = [policy.Limitations[0]] },
            "unreferenced" => policy with { Links = [policy.Links[0]] },
            "wrong-profile" => policy with { Links = [policy.Links[0] with { ProfileName = "other" }, policy.Links[1]] },
            "assigned" => policy with { Profile = policy.Profile with { StartsWhenRaw = "assigned" } },
            _ => policy
        };
        Assert.Throws<InvalidDataException>(() => UserManager7PolicyComparison.Snapshot(expected with { Policy = policy }));
    }
}
