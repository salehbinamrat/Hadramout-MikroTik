namespace Hadramout.Infrastructure;

// Local Hotspot records only; not RADIUS identity, effective entitlement,
// current sessions, expiry classification or authorization to mutate.
internal sealed record HotspotLocalUser(string RemoteId, string Username, bool? Disabled,
    string? Server, string? Profile, UserManager6ByteValue UploadUsed, UserManager6ByteValue DownloadUsed,
    string? UptimeRaw, UserManager6ByteValue UploadLimit, UserManager6ByteValue DownloadLimit,
    UserManager6ByteValue TotalLimit, string? UptimeLimitRaw)
{
    internal ulong? ObservedTransferBytes =>
        UploadUsed.Bytes is ulong up && DownloadUsed.Bytes is ulong down && up <= ulong.MaxValue - down
            ? up + down : null;
}

internal sealed record HotspotLocalProfile(string RemoteId, string Name, string? RateLimitRaw,
    string? SharedUsersRaw, string? SessionTimeoutRaw, string? IdleTimeoutRaw);

// Name-matched observations may include RADIUS or trial sessions; never
// attribute them to the local credential or sum them into its counters.
internal sealed record HotspotActiveSession(string RemoteId, string Username, string Server,
    string? Domain, string? LoginBy, string? UptimeRaw, string? SessionTimeLeftRaw,
    string? IdleTimeRaw);

internal sealed record HotspotLocalReview(HotspotLocalUser User, HotspotLocalProfile Profile,
    IReadOnlyList<HotspotActiveSession> VisibleNameMatches);

// Diagnostic results only, never a dispatch permit or a claim that the
// account name is globally available (external RADIUS is not queried).
internal enum HotspotCreatePreflightState
{
    LocalNameVisible, ProfileNotVisible, VisibleSessionConflict, NoVisibleLocalConflict
}
internal sealed record HotspotCreatePreflight(HotspotCreatePreflightState State,
    HotspotLocalProfile? Profile = null);

internal enum HotspotDisablePreflightState
{
    LocalUserNotVisible, AlreadyDisabled, VisibleSessionConflict, NoVisibleSessionConflict
}
internal sealed record HotspotDisablePreflight(HotspotDisablePreflightState State,
    HotspotLocalUser? User = null);

internal static class HotspotRecords
{
    internal static void ValidateName(string value, string parameter)
    {
        UserManager6Records.ValidateKey(value, parameter);
        if (value.StartsWith('*')) throw new ArgumentException("Explicit Hotspot name required.", parameter);
    }

    private static string Identity(byte[][] words, string expected)
    {
        if (UserManager6Records.ReadText(words, "name", 128) != expected)
            throw new InvalidDataException("Hotspot returned a different name.");
        string? id = UserManager6Records.ReadText(words, ".id", 33);
        if (!UserManager6Records.IsOpaqueRemoteId(id))
            throw new InvalidDataException("Hotspot remote identity invalid.");
        return id!;
    }

    private static UserManager6ByteValue Bytes(byte[][] words, string field) =>
        UserManager6ByteValue.FromRaw(UserManager6Records.ReadText(words, field, 128));

    internal static HotspotLocalUser ParseUser(byte[][] words, string username)
    {
        string id = Identity(words, username);
        bool? disabled = UserManager6Records.ReadText(words, "disabled", 8) switch
        {
            "yes" or "true" => true,
            "no" or "false" => false,
            null or "" => null,
            _ => throw new InvalidDataException("Invalid Hotspot disabled flag.")
        };
        return new(id, username, disabled,
            UserManager6Records.ReadText(words, "server", 128),
            UserManager6Records.ReadText(words, "profile", 128),
            Bytes(words, "bytes-in"), Bytes(words, "bytes-out"),
            UserManager6Records.ReadText(words, "uptime", 128),
            Bytes(words, "limit-bytes-in"), Bytes(words, "limit-bytes-out"),
            Bytes(words, "limit-bytes-total"), UserManager6Records.ReadText(words, "limit-uptime", 128));
    }

    internal static HotspotLocalProfile ParseProfile(byte[][] words, string name) =>
        new(Identity(words, name), name, UserManager6Records.ReadText(words, "rate-limit", 512),
            UserManager6Records.ReadText(words, "shared-users", 64),
            UserManager6Records.ReadText(words, "session-timeout", 128),
            UserManager6Records.ReadText(words, "idle-timeout", 128));

    internal static HotspotActiveSession ParseActiveSession(byte[][] words, string username)
    {
        if (UserManager6Records.ReadText(words, "user", 128) != username)
            throw new InvalidDataException("Hotspot session username differs.");
        string? id = UserManager6Records.ReadText(words, ".id", 33);
        string? server = UserManager6Records.ReadText(words, "server", 128);
        if (!UserManager6Records.IsOpaqueRemoteId(id) || server is null)
            throw new InvalidDataException("Hotspot session identity missing.");
        try { ValidateName(server, nameof(server)); }
        catch (ArgumentException ex) { throw new InvalidDataException("Invalid Hotspot session server.", ex); }
        return new(id!, username, server, UserManager6Records.ReadText(words, "domain", 128),
            UserManager6Records.ReadText(words, "login-by", 128), UserManager6Records.ReadText(words, "uptime", 128),
            UserManager6Records.ReadText(words, "session-time-left", 128), UserManager6Records.ReadText(words, "idle-time", 128));
    }

    // Counters/uptime can legitimately change during the review. Compare only
    // the observed configuration and identity; return the later user counters.
    internal static bool SameUserScope(HotspotLocalUser first, HotspotLocalUser second) =>
        first.RemoteId == second.RemoteId && first.Username == second.Username &&
        first.Disabled == second.Disabled && first.Server == second.Server && first.Profile == second.Profile &&
        first.UploadLimit == second.UploadLimit && first.DownloadLimit == second.DownloadLimit &&
        first.TotalLimit == second.TotalLimit && first.UptimeLimitRaw == second.UptimeLimitRaw;

}
