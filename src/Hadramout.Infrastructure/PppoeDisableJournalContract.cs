namespace Hadramout.Infrastructure;

// Proposed durable row contract. This is not a store, dispatch receipt or
// permission to send a command. Service is fixed to exclusive PPPoE and the
// expected account is enabled at preparation. No secrets or trust assertions.
internal sealed record PppoeDisableJournalRow(Guid OperationId, Guid RouterId, string Host, int Port,
    string Username, string RemoteId, string ProfileName, PppoeDisableIntentState State)
{
    internal static PppoeDisableJournalRow FromIntent(PppoeDisableIntent intent)
    {
        ArgumentNullException.ThrowIfNull(intent);
        return new(intent.OperationId, intent.RouterId, intent.Host, intent.Port,
            intent.ExpectedAccount.Username, intent.ExpectedAccount.RemoteId,
            intent.ExpectedAccount.Profile, PppoeDisableIntentState.Prepared);
    }
}

// Pure contract for future transactional persistence. No database or network I/O.
// A successful model transition is not a durable claim or evidence of dispatch.
internal static class PppoeDisableJournalContract
{
    internal static PppoeDisableJournalRow Advance(PppoeDisableJournalRow row,
        PppoeDisableIntentState next)
    {
        Validate(row);
        bool allowed = (row.State, next) switch
        {
            (PppoeDisableIntentState.Prepared, PppoeDisableIntentState.DispatchStarted) => true,
            (PppoeDisableIntentState.DispatchStarted, PppoeDisableIntentState.Indeterminate) => true,
            (PppoeDisableIntentState.DispatchStarted, PppoeDisableIntentState.Acknowledged) => true,
            _ => false
        };
        if (!allowed) throw Conflict();
        return row with { State = next };
    }

    // Exact equality of every retained row, independent of enumeration order.
    // Missing, extra, duplicate, invalid or changed rows all fail closed.
    // Future activation must call this under the exclusive managed restore gate.
    internal static void RequireEquivalent(IEnumerable<PppoeDisableJournalRow> current,
        IEnumerable<PppoeDisableJournalRow> candidate)
    {
        var left = Index(current);
        var right = Index(candidate);
        if (left.Count != right.Count) throw Conflict();
        foreach (var (id, row) in left)
            if (!right.TryGetValue(id, out var other) || row != other) throw Conflict();
    }

    private static Dictionary<Guid, PppoeDisableJournalRow> Index(IEnumerable<PppoeDisableJournalRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var result = new Dictionary<Guid, PppoeDisableJournalRow>();
        foreach (var row in rows)
        {
            Validate(row);
            if (!result.TryAdd(row.OperationId, row)) throw Conflict();
        }
        return result;
    }

    private static void Validate(PppoeDisableJournalRow row)
    {
        if (row is null || row.OperationId == Guid.Empty || row.RouterId == Guid.Empty ||
            !Enum.IsDefined(row.State) || !UserManager6Records.IsOpaqueRemoteId(row.RemoteId))
            throw Conflict();
        try
        {
            RouterLocalApiCheck.ValidateEndpoint(row.Host, row.Port);
            PppoeRecords.ValidateName(row.Username, nameof(row.Username));
            PppoeRecords.ValidateName(row.ProfileName, nameof(row.ProfileName));
        }
        catch (ArgumentException ex) { throw new InvalidOperationException("Invalid retained PPPoE journal scope.", ex); }
    }

    private static InvalidOperationException Conflict() =>
        new("PPPoE disable journal state or retained scope conflicts; explicit review required.");
}
