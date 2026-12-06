namespace Hadramout.Infrastructure;

// Local, immutable preparation evidence only: not a durable reservation, remote
// write permission, authenticated physical identity or proof of global uniqueness.
// No credentials or remote mutations are represented.
internal sealed record PppoeCreateIntent
{
    internal Guid OperationId { get; }
    internal OrdinaryApiTarget Target { get; }
    internal string Username { get; }
    internal PppoeLocalProfile ExpectedProfile { get; }

    private PppoeCreateIntent(Guid operationId, OrdinaryApiTarget target, string username,
        PppoeLocalProfile profile)
    {
        OperationId = operationId;
        Target = target;
        Username = username;
        ExpectedProfile = profile;
    }

    internal static PppoeCreateIntent Prepare(Guid operationId, OrdinaryApiTarget target,
        string username, string profileName, PppoeCreatePreflight preflight)
    {
        if (operationId == Guid.Empty)
            throw new ArgumentException("Explicit local operation identity required.", nameof(operationId));
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(preflight);
        PppoeRecords.ValidateName(username, nameof(username));
        PppoeRecords.ValidateName(profileName, nameof(profileName));
        if (preflight.State != PppoeCreatePreflightState.NoVisibleLocalConflict ||
            !target.Equals(preflight.ObservedTarget) ||
            preflight.ObservedUsername != username ||
            preflight.Profile is not { } profile ||
            profile.Name != profileName || !UserManager6Records.IsOpaqueRemoteId(profile.RemoteId))
            throw new ArgumentException("Exact target, name and profile preflight evidence required.", nameof(preflight));
        ValidateProfileText(profile.RateLimitRaw, 512);
        ValidateProfileText(profile.SessionTimeoutRaw, 128);
        ValidateProfileText(profile.IdleTimeoutRaw, 128);
        if (profile.OnlyOneRaw is not (null or "" or "default" or "yes" or "no" or "true" or "false"))
            throw new ArgumentException("Invalid PPP profile only-one observation.", nameof(preflight));
        return new(operationId, target, username, profile);
    }
    private static void ValidateProfileText(string? value, int maxBytes)
    {
        if (value is null) return;
        if (value.Length > maxBytes || value.Any(char.IsControl))
            throw new ArgumentException("Invalid bounded PPP profile observation.");
        try
        {
            if (new System.Text.UTF8Encoding(false, true).GetByteCount(value) > maxBytes)
                throw new ArgumentException("PPP profile observation exceeds byte limit.");
        }
        catch (System.Text.EncoderFallbackException ex)
        {
            throw new ArgumentException("Invalid PPP profile observation encoding.", ex);
        }
    }
}

// Pure pre-insert contract. Future durable storage must enforce this in one
// transaction against both create and disable history. This does not reserve
// anything by itself and cannot authorize retry of an uncertain remote write.
internal static class PppoeCreateIntentContract
{
    internal static bool RequiresInsert(IEnumerable<PppoeCreateIntent> retained,
        IEnumerable<PppoeDisableJournalRow> disables, PppoeCreateIntent candidate)
    {
        ArgumentNullException.ThrowIfNull(retained);
        ArgumentNullException.ThrowIfNull(disables);
        ArgumentNullException.ThrowIfNull(candidate);
        var existing = retained.ToArray();
        var history = disables.ToArray();
        PppoeDisableJournalContract.RequireEquivalent(history, history);
        var ids = new HashSet<Guid>();
        var accepted = new List<PppoeCreateIntent>();
        foreach (var intent in existing)
        {
            if (intent is null || !ids.Add(intent.OperationId)) throw Conflict();
            if (accepted.Any(other => Conflicts(other, intent)) ||
                history.Any(row => Conflicts(intent, row))) throw Conflict();
            accepted.Add(intent);
        }
        if (history.Any(row => Conflicts(candidate, row))) throw Conflict();
        var same = accepted.SingleOrDefault(x => x.OperationId == candidate.OperationId);
        if (same is not null)
        {
            if (same != candidate) throw Conflict();
            return false;
        }
        if (accepted.Any(other => Conflicts(other, candidate))) throw Conflict();
        return true;
    }

    private static bool Conflicts(PppoeCreateIntent a, PppoeCreateIntent b) =>
        ScopeConflict(a.Target, b.Target.RouterId, b.Target.Host, b.Target.Port) ||
        (a.Target.RouterId == b.Target.RouterId &&
            string.Equals(a.Username, b.Username, StringComparison.OrdinalIgnoreCase));

    private static bool Conflicts(PppoeCreateIntent a, PppoeDisableJournalRow b) =>
        a.OperationId == b.OperationId ||
        ScopeConflict(a.Target, b.RouterId, b.Host, b.Port) ||
        (a.Target.RouterId == b.RouterId &&
            string.Equals(a.Username, b.Username, StringComparison.OrdinalIgnoreCase));

    private static bool ScopeConflict(OrdinaryApiTarget a, Guid routerId, string host, int port)
    {
        bool sameRouter = a.RouterId == routerId;
        bool sameEndpoint = a.Host == host && a.Port == port;
        return sameRouter != sameEndpoint;
    }

    private static InvalidOperationException Conflict() =>
        new("PPPoE creation scope or retained account history conflicts; explicit review required.");
}
