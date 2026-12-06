namespace Hadramout.Infrastructure;

// Local intent model only, not durable storage, trusted router identity,
// dispatch authorization or proof of remote state. No credential material.
internal sealed class PppoeDisableIntent
{
    internal Guid OperationId { get; }
    internal Guid RouterId { get; }
    internal string Host { get; }
    internal int Port { get; }
    internal PppoeLocalAccount ExpectedAccount { get; }

    private PppoeDisableIntent(Guid operationId, Guid routerId, string host, int port,
        PppoeLocalAccount expectedAccount)
    {
        OperationId = operationId;
        RouterId = routerId;
        Host = host;
        Port = port;
        ExpectedAccount = expectedAccount;
    }

    internal static PppoeDisableIntent Prepare(Guid operationId, Guid routerId, string host, int port,
        PppoeDisablePreflight preflight)
    {
        if (operationId == Guid.Empty || routerId == Guid.Empty)
            throw new ArgumentException("Explicit local operation and router identities required.");
        RouterLocalApiCheck.ValidateEndpoint(host, port);
        ArgumentNullException.ThrowIfNull(preflight);
        if (preflight.State != PppoeDisablePreflightState.NoVisibleSessionConflict ||
            preflight.Account is not { Service: "pppoe", Disabled: false } account ||
            !UserManager6Records.IsOpaqueRemoteId(account.RemoteId))
            throw new ArgumentException("Exclusive enabled PPPoE account observation required.", nameof(preflight));
        PppoeRecords.ValidateName(account.Username, nameof(preflight));
        PppoeRecords.ValidateName(account.Profile, nameof(preflight));
        return new(operationId, routerId, host, port, account);
    }
}

// Candidate retained states; this model cannot transition, persist or dispatch.
internal enum PppoeDisableIntentState { Prepared = 1, DispatchStarted = 2, Indeterminate = 3, Acknowledged = 4 }

internal enum PppoeDisableReviewState
{
    NoDispatchRecorded, TargetScopeConflict, IncompleteObservation, ObservationConflict,
    AccountNotVisible, VisibleSessionConflict, EnabledVisibleUnattributed, DisabledVisibleUnattributed
}

// Only a completed observation from the explicit configured ordinary API endpoint
// may be classified. Caller-supplied evidence is not authenticated or durable.
// A matching address is not proof of a physical router identity.
internal sealed record PppoeDisableReviewObservation(Guid RouterId, string Host, int Port, string Version,
    bool Completed, PppoeLocalAccount? First, PppoeLocalAccount? Second, bool VisibleSession);

internal static class PppoeDisableReconciliation
{
    // No result authorizes retry, dispatch, activation or completion of a financial
    // operation. Even acknowledgement plus matching disabled rows cannot prove authorship.
    internal static PppoeDisableReviewState Classify(PppoeDisableIntent intent,
        PppoeDisableIntentState state, PppoeDisableReviewObservation observation)
    {
        ArgumentNullException.ThrowIfNull(intent);
        ArgumentNullException.ThrowIfNull(observation);
        if (!Enum.IsDefined(state)) return PppoeDisableReviewState.ObservationConflict;
        if (state == PppoeDisableIntentState.Prepared) return PppoeDisableReviewState.NoDispatchRecorded;
        if (intent.RouterId != observation.RouterId || intent.Host != observation.Host ||
            intent.Port != observation.Port)
            return PppoeDisableReviewState.TargetScopeConflict;
        if (!observation.Completed) return PppoeDisableReviewState.IncompleteObservation;
        if (string.IsNullOrEmpty(observation.Version) ||
            RouterOsInventory.ClassifyVersion(observation.Version) == RouterOsFamily.Unsupported ||
            observation.First != observation.Second)
            return PppoeDisableReviewState.ObservationConflict;
        var account = observation.Second;
        if (account is not null && (account with { Disabled = false }) != intent.ExpectedAccount)
            return PppoeDisableReviewState.ObservationConflict;
        if (observation.VisibleSession) return PppoeDisableReviewState.VisibleSessionConflict;
        if (account is null) return PppoeDisableReviewState.AccountNotVisible;
        return account.Disabled ? PppoeDisableReviewState.DisabledVisibleUnattributed
            : PppoeDisableReviewState.EnabledVisibleUnattributed;
    }
}
