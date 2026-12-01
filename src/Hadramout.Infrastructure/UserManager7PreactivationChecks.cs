namespace Hadramout.Infrastructure;

// Qualification-only subset, not an authorization or an accounting completeness claim.
// RouterOS native API representation and NAS behavior require isolated lab evidence.
internal static class UserManager7PreactivationChecks
{
    internal static void RequireCompatibleProfile(UserManager7Profile profile, string expectedSharedUsers)
    {
        _ = UserManager7ExpectedIndividualPolicyStore.ParseSharedUsers(expectedSharedUsers);
        // Documented override values are off, unlimited or decimal. Accept only
        // explicit off or the identical canonical positive count. No normalization.
        if (profile.StartsWhenRaw != "first-auth" ||
            (profile.OverrideSharedUsersRaw != "off" &&
             profile.OverrideSharedUsersRaw != expectedSharedUsers))
            throw new InvalidDataException("UM7 profile concurrency policy is absent, unsupported or conflicts.");
    }

    internal static void RequireReadyAssignment(UserManager7Assignment? assignment)
    {
        // Missing end-time is not evidence of a never-started profile.
        // Explicit empty is a deliberately narrow lab candidate, not a
        // claim that all supported routers serialize unused end-time this way.
        if (assignment is null || assignment.State != UserManager7AssignmentState.ReadyReported ||
            assignment.EndTimeRaw != "")
            throw new InvalidDataException("UM7 assignment is not in the supported preactivation candidate state.");
    }

    internal static void RequireNoVisibleActiveSessions(IReadOnlyList<UserManager7ActiveSession> sessions)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        if (sessions.Count != 0)
            throw new InvalidDataException("UM7 visible active accounting session conflicts with preactivation review.");
    }
}
