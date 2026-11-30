namespace Hadramout.Infrastructure;

// Explicit qualification input, not inferred from a router observation or
// a commercial plan name. The caller supplies independently reviewed values.
// Neither this record nor a successful comparison authorizes activation.
internal sealed record UserManager7ExpectedPolicy(Guid PlanId, Guid BackendId, Guid RouterId,
    string PlanName, string LeafSha256, string GroupName, string GroupRemoteId,
    UserManager7LinkedPolicy Policy);

internal static class UserManager7PolicyComparison
{
    // Copy the bounded collections before asynchronous reads.
    internal static UserManager7ExpectedPolicy Snapshot(UserManager7ExpectedPolicy expected)
    {
        ArgumentNullException.ThrowIfNull(expected);
        if (expected.PlanId == Guid.Empty || expected.BackendId == Guid.Empty ||
            expected.RouterId == Guid.Empty ||
            expected.LeafSha256 is null || expected.LeafSha256.Length != 64 ||
            !expected.LeafSha256.All(Uri.IsHexDigit) ||
            !UserManager6Records.IsOpaqueRemoteId(expected.GroupRemoteId))
            throw new ArgumentException("Valid bound UM7 expected policy identity required.", nameof(expected));
        UserManager6Records.ValidateKey(expected.PlanName, nameof(expected.PlanName));
        UserManager6Records.ValidateKey(expected.GroupName, nameof(expected.GroupName));
        return expected with { Policy = Canonical(expected.Policy) };
    }

    internal static void RequireBoundScope(UserManager7ExpectedPolicy expected, UserManager7PositiveLinkScope scope)
    {
        var intent = scope.Creation.Intent;
        if (expected.PlanId != intent.PlanId || expected.BackendId != intent.BackendId ||
            expected.RouterId != intent.RouterId || expected.PlanName != intent.PlanName ||
            expected.LeafSha256 != intent.LeafSha256 || expected.GroupName != intent.GroupName ||
            expected.GroupRemoteId != scope.Claim.GroupRemoteId ||
            expected.Policy.Profile.Name != intent.ProfileName ||
            expected.Policy.Profile.RemoteId != scope.Claim.ProfileRemoteId)
            throw new InvalidDataException("UM7 expected policy does not match the retained plan scope.");
    }

    // Exact raw equality, including null versus empty and case. No conversion,
    // aggregation, rate direction inference, or proof of effective allowance.
    internal static void RequireMatch(UserManager7ExpectedPolicy expected, UserManager7PositiveLinkPolicyAudit audit)
    {
        expected = Snapshot(expected);
        ArgumentNullException.ThrowIfNull(audit);
        RequireBoundScope(expected, audit.Scope);
        var intent = audit.Scope.Creation.Intent;
        if (audit.Observation.RemoteId != audit.Scope.AssignmentRemoteId ||
            audit.Observation.Username != intent.Username || audit.Observation.ProfileName != intent.ProfileName)
            throw new InvalidDataException("UM7 assignment identity differs from retained scope.");
        var actual = Canonical(audit.Policy);
        if (expected.Policy.Profile != actual.Profile)
            throw new InvalidDataException("UM7 profile differs from expected raw policy.");
        if (!expected.Policy.Links.SequenceEqual(actual.Links))
            throw new InvalidDataException("UM7 limitation mappings differ from expected raw policy.");
        if (!expected.Policy.Limitations.SequenceEqual(actual.Limitations))
            throw new InvalidDataException("UM7 limitation definitions differ from expected raw policy.");
    }

    private static UserManager7LinkedPolicy Canonical(UserManager7LinkedPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(policy.Profile);
        ArgumentNullException.ThrowIfNull(policy.Links);
        ArgumentNullException.ThrowIfNull(policy.Limitations);
        var profile = policy.Profile;
        UserManager6Records.ValidateKey(profile.Name, nameof(profile.Name));
        if (profile.Name.StartsWith('*') || !UserManager6Records.IsOpaqueRemoteId(profile.RemoteId) ||
            profile.StartsWhenRaw != "first-auth" ||
            policy.Links.Count is < 1 or > 32 || policy.Limitations.Count is < 1 or > 32)
            throw new InvalidDataException("Unsupported UM7 raw policy shape.");
        var links = policy.Links.ToArray();
        var limits = policy.Limitations.ToArray();
        if (links.Length is < 1 or > 32 || limits.Length is < 1 or > 32)
            throw new InvalidDataException("Unsupported UM7 raw policy size.");
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var limit in limits)
        {
            if (limit is null) throw new InvalidDataException("Missing UM7 limitation.");
            UserManager6Records.ValidateKey(limit.Name, nameof(limit.Name));
            if (limit.Name.StartsWith('*') || !UserManager6Records.IsOpaqueRemoteId(limit.RemoteId) ||
                !ids.Add(limit.RemoteId) || !names.Add(limit.Name))
                throw new InvalidDataException("Ambiguous UM7 limitation definition.");
        }
        ids.Clear();
        var referenced = new HashSet<string>(StringComparer.Ordinal);
        foreach (var link in links)
        {
            if (link is null || link.ProfileName != profile.Name ||
                !UserManager6Records.IsOpaqueRemoteId(link.RemoteId) || !ids.Add(link.RemoteId) ||
                !names.Contains(link.LimitationName))
                throw new InvalidDataException("Invalid UM7 limitation mapping.");
            referenced.Add(link.LimitationName);
        }
        if (!referenced.SetEquals(names))
            throw new InvalidDataException("Unexpected unreferenced UM7 limitation definition.");
        return new(profile, Array.AsReadOnly(links.OrderBy(x => x.RemoteId, StringComparer.Ordinal).ToArray()),
            Array.AsReadOnly(limits.OrderBy(x => x.Name, StringComparer.Ordinal).ToArray()));
    }
}
