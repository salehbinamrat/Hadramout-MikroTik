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
}
