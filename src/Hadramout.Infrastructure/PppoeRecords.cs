namespace Hadramout.Infrastructure;

// A configured local PPP record is not proof of an authenticated PPPoE
// session, effective policy, RADIUS eligibility or permission to mutate.
internal sealed record PppoeLocalAccount(string RemoteId, string Username, string Profile,
    string Service, bool Disabled)
{
    internal bool IncludesPppoeService => Service is "pppoe" or "any";
}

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
}
