namespace Hadramout.Infrastructure;

// A configured local PPP record is not proof of an authenticated PPPoE
// session, effective policy, RADIUS eligibility or permission to mutate.
internal sealed record PppoeLocalAccount(string RemoteId, string Username, string Profile,
    string Service, bool Disabled)
{
    internal bool IncludesPppoeService => Service is "pppoe" or "any";
}

// Configured values only; missing and empty fields remain distinct. They are
// not resolved against defaults, RADIUS overrides or effective session limits.
internal sealed record PppoeLocalProfile(string RemoteId, string Name,
    string? RateLimitRaw, string? OnlyOneRaw, string? SessionTimeoutRaw, string? IdleTimeoutRaw);

// A visible name-matched PPPoE session, not proof of local authentication.
internal sealed record PppoeActiveSession(string RemoteId, string Username, string? UptimeRaw);

// Repeated observations are not an atomic snapshot. Visible name matches
// may have been authenticated by RADIUS or another authority.
internal sealed record PppoeLocalReview(PppoeLocalAccount Account, PppoeLocalProfile Profile,
    IReadOnlyList<PppoeActiveSession> VisibleNameMatches);

// Diagnostic observations only. No reservation, global uniqueness or write authorization.
internal enum PppoeCreatePreflightState
{
    LocalNameVisible,
    ProfileNotVisible,
    VisibleSessionConflict,
    NoVisibleLocalConflict
}

internal sealed record PppoeCreatePreflight(PppoeCreatePreflightState State,
    PppoeLocalProfile? Profile = null, string? ObservedUsername = null,
    OrdinaryApiTarget? ObservedTarget = null);

// Diagnostic states only; none grants permission to change the router.
internal enum PppoeDisablePreflightState
{
    LocalAccountNotVisible,
    ServiceScopeConflict,
    AlreadyDisabled,
    VisibleSessionConflict,
    NoVisibleSessionConflict
}

internal sealed record PppoeDisablePreflight(PppoeDisablePreflightState State,
    PppoeLocalAccount? Account = null);

internal static class PppoeRecords
{
    internal static void ValidateName(string value, string parameter)
    {
        UserManager6Records.ValidateKey(value, parameter);
        if (value.StartsWith('*'))
            throw new ArgumentException("Explicit PPP name required.", parameter);
    }

    internal static PppoeLocalAccount ParseAccount(byte[][] words, string username)
    {
        if (UserManager6Records.ReadText(words, "name", 128) != username)
            throw new InvalidDataException("PPP account returned a different name.");
        string? id = UserManager6Records.ReadText(words, ".id", 33);
        if (!UserManager6Records.IsOpaqueRemoteId(id))
            throw new InvalidDataException("PPP local account identity invalid.");
        string? profile = UserManager6Records.ReadText(words, "profile", 128);
        if (profile is null)
            throw new InvalidDataException("PPP profile identity missing.");
        try { ValidateName(profile, nameof(profile)); }
        catch (ArgumentException ex) { throw new InvalidDataException("Invalid PPP profile identity.", ex); }

        string? service = UserManager6Records.ReadText(words, "service", 16);
        if (service is not ("any" or "async" or "isdn" or "l2tp" or "pppoe" or "pptp" or "ovpn" or "sstp"))
            throw new InvalidDataException("Unknown or missing PPP service scope.");
        bool disabled = UserManager6Records.ReadText(words, "disabled", 8) switch
        {
            "yes" or "true" => true,
            "no" or "false" => false,
            _ => throw new InvalidDataException("Unknown or missing PPP disabled flag.")
        };
        return new(id!, username, profile, service, disabled);
    }

    internal static PppoeLocalProfile ParseProfile(byte[][] words, string name)
    {
        if (UserManager6Records.ReadText(words, "name", 128) != name)
            throw new InvalidDataException("PPP profile returned a different name.");
        string? id = UserManager6Records.ReadText(words, ".id", 33);
        if (!UserManager6Records.IsOpaqueRemoteId(id))
            throw new InvalidDataException("PPP profile identity invalid.");
        string? onlyOne = UserManager6Records.ReadText(words, "only-one", 8);
        if (onlyOne is not (null or "" or "default" or "yes" or "no" or "true" or "false"))
            throw new InvalidDataException("Unknown PPP profile only-one value.");
        return new(id!, name, UserManager6Records.ReadText(words, "rate-limit", 512),
            onlyOne, UserManager6Records.ReadText(words, "session-timeout", 128),
            UserManager6Records.ReadText(words, "idle-timeout", 128));
    }

    internal static PppoeActiveSession ParseActiveSession(byte[][] words, string username)
    {
        if (UserManager6Records.ReadText(words, "name", 128) != username ||
            UserManager6Records.ReadText(words, "service", 16) != "pppoe")
            throw new InvalidDataException("PPP active session scope differs.");
        string? id = UserManager6Records.ReadText(words, ".id", 33);
        if (!UserManager6Records.IsOpaqueRemoteId(id))
            throw new InvalidDataException("PPP active session identity invalid.");
        return new(id!, username, UserManager6Records.ReadText(words, "uptime", 128));
    }

}
