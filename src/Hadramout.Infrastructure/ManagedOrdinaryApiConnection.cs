using System.Runtime.Versioning;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace Hadramout.Infrastructure;

// Explicitly selected, enrolled ordinary API target; entered credentials or
// an explicitly selected, authenticated saved binding. No automatic reuse,
// mutation, fallback or retry.
// A successful read is not proof of physical router identity.
[SupportedOSPlatform("windows")]
internal sealed class ManagedOrdinaryApiConnection
{
    private readonly ManagedDatabaseSession session;
    private readonly Func<string, int, ReadOnlyMemory<byte>, ReadOnlyMemory<byte>,
        CancellationToken, IProgress<RouterReadPhase>?, Task<RouterConnectionResult>> check;

    private readonly Func<string, int, ReadOnlyMemory<byte>, ReadOnlyMemory<byte>,
        string, string, CancellationToken, Task<PppoeCreatePreflight>> reviewCreate;

    internal ManagedOrdinaryApiConnection(ManagedDatabaseSession session)
        : this(session, RouterLocalApiCheck.CheckAsync) { }

    // Fixed-result transport seam for synthetic qualification tests only.
    internal ManagedOrdinaryApiConnection(ManagedDatabaseSession session,
        Func<string, int, ReadOnlyMemory<byte>, ReadOnlyMemory<byte>, CancellationToken,
            IProgress<RouterReadPhase>?, Task<RouterConnectionResult>> check,
        Func<string, int, ReadOnlyMemory<byte>, ReadOnlyMemory<byte>, string, string,
            CancellationToken, Task<PppoeCreatePreflight>>? reviewCreate = null)
    {
        this.session = session ?? throw new ArgumentNullException(nameof(session));
        this.check = check ?? throw new ArgumentNullException(nameof(check));
        this.reviewCreate = reviewCreate ?? RouterLocalApiCheck.ReviewPppoeCreateAsync;
    }

    internal Task<RouterConnectionResult> CheckEnteredAsync(Guid generation, OrdinaryApiTarget expected,
        ReadOnlyMemory<byte> username, ReadOnlyMemory<byte> password,
        CancellationToken cancellationToken = default, IProgress<RouterReadPhase>? progress = null) =>
        RunAsync(generation, expected, username, password,
            (t, u, p, token) => check(t.Host, t.Port, u, p, token, progress), cancellationToken);

    internal Task<PppoeLocalReview?> ReviewAccountAsync(Guid generation, OrdinaryApiTarget expected,
        ReadOnlyMemory<byte> username, ReadOnlyMemory<byte> password, string accountName,
        CancellationToken cancellationToken = default) =>
        RunAsync(generation, expected, username, password,
            (t, u, p, token) => RouterLocalApiCheck.ReviewPppoeLocalAccountAsync(
                t.Host, t.Port, u, p, accountName, token), cancellationToken);

    internal Task<PppoeCreatePreflight> ReviewCreateAsync(Guid generation, OrdinaryApiTarget expected,
        ReadOnlyMemory<byte> username, ReadOnlyMemory<byte> password, string accountName, string profileName,
        CancellationToken cancellationToken = default) =>
        RunAsync(generation, expected, username, password,
            async (t, u, p, token) => (await reviewCreate(
                t.Host, t.Port, u, p, accountName, profileName, token).ConfigureAwait(false))
                with { ObservedTarget = t }, cancellationToken);

    internal Task<PppoeDisablePreflight> ReviewDisableAsync(Guid generation, OrdinaryApiTarget expected,
        ReadOnlyMemory<byte> username, ReadOnlyMemory<byte> password, string accountName, string expectedRemoteId,
        CancellationToken cancellationToken = default) =>
        RunAsync(generation, expected, username, password,
            (t, u, p, token) => RouterLocalApiCheck.ReviewPppoeDisableAsync(
                t.Host, t.Port, u, p, accountName, expectedRemoteId, token), cancellationToken);

    internal Task<RouterConnectionResult> CheckSavedAsync(Guid generation, OrdinaryApiTarget expected,
        CancellationToken cancellationToken = default, IProgress<RouterReadPhase>? progress = null) =>
        RunSavedAsync(generation, expected,
            (t, u, p, token) => check(t.Host, t.Port, u, p, token, progress), cancellationToken);

    internal Task<PppoeLocalReview?> ReviewSavedAccountAsync(Guid generation, OrdinaryApiTarget expected,
        string accountName, CancellationToken cancellationToken = default) =>
        RunSavedAsync(generation, expected,
            (t, u, p, token) => RouterLocalApiCheck.ReviewPppoeLocalAccountAsync(
                t.Host, t.Port, u, p, accountName, token), cancellationToken);

    internal Task<PppoeCreatePreflight> ReviewSavedCreateAsync(Guid generation, OrdinaryApiTarget expected,
        string accountName, string profileName, CancellationToken cancellationToken = default) =>
        RunSavedAsync(generation, expected,
            async (t, u, p, token) => (await reviewCreate(
                t.Host, t.Port, u, p, accountName, profileName, token).ConfigureAwait(false))
                with { ObservedTarget = t }, cancellationToken);

    internal Task<PppoeDisablePreflight> ReviewSavedDisableAsync(Guid generation, OrdinaryApiTarget expected,
        string accountName, string expectedRemoteId, CancellationToken cancellationToken = default) =>
        RunSavedAsync(generation, expected,
            (t, u, p, token) => RouterLocalApiCheck.ReviewPppoeDisableAsync(
                t.Host, t.Port, u, p, accountName, expectedRemoteId, token), cancellationToken);

    // A new read is mandatory even when repeating a local preparation. Never
    // accept a caller-supplied observation as managed preparation evidence.
    internal Task<PppoeCreateIntent> PrepareEnteredCreateAsync(Guid generation,
        OrdinaryApiTarget expected, Guid operationId, ReadOnlyMemory<byte> username,
        ReadOnlyMemory<byte> password, string accountName, string profileName,
        CancellationToken cancellationToken = default)
    {
        ValidatePreparation(operationId, accountName, profileName);
        return RunAsync(generation, expected, username, password,
            (t, u, p, token) => ObserveCreateAsync(t, operationId, u, p, accountName, profileName, token),
            cancellationToken, PersistPreparation);
    }

    internal Task<PppoeCreateIntent> PrepareSavedCreateAsync(Guid generation,
        OrdinaryApiTarget expected, Guid operationId, string accountName, string profileName,
        CancellationToken cancellationToken = default)
    {
        ValidatePreparation(operationId, accountName, profileName);
        return RunSavedAsync(generation, expected,
            (t, u, p, token) => ObserveCreateAsync(t, operationId, u, p, accountName, profileName, token),
            cancellationToken, PersistPreparation);
    }

    // Claim admission only: no router command or transferable dispatch authority.
    // Reject a known claimed operation before network I/O; the transaction
    // independently checks the entire retained history again.
    internal Task<PppoeCreateDispatchClaim> ClaimEnteredCreateAsync(Guid generation,
        PppoeCreateIntent expected, Guid claimId, ReadOnlyMemory<byte> username,
        ReadOnlyMemory<byte> password, CancellationToken cancellationToken = default)
    {
        ValidateClaim(expected, claimId);
        return RunEnteredCompletedAsync(generation, expected.Target, username, password,
            (t, u, p, token) => ObserveClaimAsync(t, expected, u, p, token),
            cancellationToken, (fresh, stamp, token) => PersistClaim(fresh, claimId, stamp, token));
    }

    internal Task<PppoeCreateDispatchClaim> ClaimSavedCreateAsync(Guid generation,
        PppoeCreateIntent expected, Guid claimId, CancellationToken cancellationToken = default)
    {
        ValidateClaim(expected, claimId);
        return RunSavedCompletedAsync(generation, expected.Target,
            (t, u, p, token) => ObserveClaimAsync(t, expected, u, p, token),
            cancellationToken, (fresh, stamp, token) => PersistClaim(fresh, claimId, stamp, token));
    }

    private static void ValidateClaim(PppoeCreateIntent expected, Guid claimId)
    {
        ArgumentNullException.ThrowIfNull(expected);
        if (claimId == Guid.Empty) throw new ArgumentException("Claim identity required.", nameof(claimId));
        ValidatePreparation(expected.OperationId, expected.Username, expected.ExpectedProfile.Name);
    }

    private async Task<PppoeCreateIntent> ObserveClaimAsync(OrdinaryApiTarget target,
        PppoeCreateIntent expected, ReadOnlyMemory<byte> username, ReadOnlyMemory<byte> password,
        CancellationToken cancellationToken)
    {
        if (new PppoeCreateIntentStore(session.DatabasePath).Read(expected.OperationId) != expected ||
            new PppoeCreateClaimStore(session.DatabasePath).Read(expected.OperationId) is not null)
            throw ClaimConflict();
        cancellationToken.ThrowIfCancellationRequested();
        var fresh = await ObserveCreateAsync(target, expected.OperationId, username, password,
            expected.Username, expected.ExpectedProfile.Name, cancellationToken).ConfigureAwait(false);
        if (fresh != expected) throw ClaimConflict();
        return fresh;
    }

    private PppoeCreateDispatchClaim PersistClaim(PppoeCreateIntent fresh, Guid claimId, byte[]? stamp,
        CancellationToken cancellationToken) =>
        new PppoeCreateClaimStore(session.DatabasePath).Claim(fresh, claimId, cancellationToken,
            CurrentBindingGuard(fresh.Target, stamp));

    private static InvalidOperationException ClaimConflict() =>
        new("Exact prepared, unclaimed PPPoE creation required; explicit review required.");

    private static void ValidatePreparation(Guid operationId, string accountName, string profileName)
    {
        if (operationId == Guid.Empty) throw new ArgumentException("Operation identity required.", nameof(operationId));
        PppoeRecords.ValidateName(accountName, nameof(accountName));
        PppoeRecords.ValidateName(profileName, nameof(profileName));
    }

    private async Task<PppoeCreateIntent> ObserveCreateAsync(OrdinaryApiTarget target, Guid operationId,
        ReadOnlyMemory<byte> username, ReadOnlyMemory<byte> password, string accountName,
        string profileName, CancellationToken cancellationToken)
    {
        var observation = await reviewCreate(target.Host, target.Port, username, password,
            accountName, profileName, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return PppoeCreateIntent.Prepare(operationId, target, accountName, profileName,
            observation with { ObservedTarget = target });
    }

    private PppoeCreateIntent PersistPreparation(PppoeCreateIntent intent, byte[]? stamp,
        CancellationToken cancellationToken)
    {
        // The outer managed generation lease remains held. The final receipt
        // check, when required, runs in the same write transaction as the insert.
        // No network I/O or cancellation check after a successful commit.
        return new PppoeCreateIntentStore(session.DatabasePath).Prepare(intent, cancellationToken,
            CurrentBindingGuard(intent.Target, stamp));
    }

    private static Action<SqliteConnection, SqliteTransaction>? CurrentBindingGuard(
        OrdinaryApiTarget target, byte[]? stamp) =>
        stamp is null ? null : (connection, tx) =>
        {
            ManagedOrdinaryApiCredentials.RequireExactTarget(connection, tx, target);
            var current = OrdinaryApiCredentialBinding.OpenBound(connection, tx, target)
                ?? throw BindingConflict();
            using var credential = current.Lease;
            if (!CryptographicOperations.FixedTimeEquals(stamp, current.Stamp)) throw BindingConflict();
        };

    private Task<T> RunSavedAsync<T>(Guid generation, OrdinaryApiTarget expected,
        Func<OrdinaryApiTarget, ReadOnlyMemory<byte>, ReadOnlyMemory<byte>, CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken, Func<T, byte[]?, CancellationToken, T>? complete = null) =>
        RunSavedCompletedAsync(generation, expected, operation, cancellationToken,
            complete ?? ((result, _, _) => result));

    private async Task<TResult> RunSavedCompletedAsync<T, TResult>(Guid generation, OrdinaryApiTarget expected,
        Func<OrdinaryApiTarget, ReadOnlyMemory<byte>, ReadOnlyMemory<byte>, CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken, Func<T, byte[]?, CancellationToken, TResult> complete)
    {
        ArgumentNullException.ThrowIfNull(expected);
        cancellationToken.ThrowIfCancellationRequested();
        using var generationLease = session.AcquireQualificationOperation(generation);
        var store = new OrdinaryApiTargetStore(session.DatabasePath);
        var retained = store.Read(expected.RouterId);
        if (retained is null || !retained.Equals(expected)) throw Conflict();
        cancellationToken.ThrowIfCancellationRequested();

        var bound = LoadBound(retained);
        using var credential = bound.Lease;
        cancellationToken.ThrowIfCancellationRequested();
        T result = await operation(retained, credential.UsernameMemory, credential.PasswordMemory,
            cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (!retained.Equals(store.Read(retained.RouterId))) throw Conflict();

        // Never publish a result for a credential replaced, removed or re-bound
        // during the read. No SQLite transaction is held across network I/O.
        var current = LoadBound(retained);
        using var currentCredential = current.Lease;
        if (!CryptographicOperations.FixedTimeEquals(bound.Stamp, current.Stamp))
            throw BindingConflict();
        cancellationToken.ThrowIfCancellationRequested();
        return complete(result, bound.Stamp, cancellationToken);
    }

    private (RouterCredentialLease Lease, byte[] Stamp) LoadBound(OrdinaryApiTarget target)
    {
        (RouterCredentialLease Lease, byte[] Stamp)? bound = null;
        try
        {
            using var connection = DatabaseBackup.OpenRaw(session.DatabasePath, SqliteOpenMode.ReadOnly);
            DatabaseBackup.RequireIdentity(connection);
            using var tx = connection.BeginTransaction(deferred: true);
            ManagedOrdinaryApiCredentials.RequireExactTarget(connection, tx, target);
            bound = OrdinaryApiCredentialBinding.OpenBound(connection, tx, target);
            return bound ?? throw BindingConflict();
        }
        catch
        {
            if (bound is { } value) value.Lease.Dispose();
            throw;
        }
    }

    private static InvalidOperationException BindingConflict() =>
        new("Explicit current ordinary API credential binding required; review saved credentials.");

    private Task<T> RunAsync<T>(Guid generation, OrdinaryApiTarget expected,
        ReadOnlyMemory<byte> username, ReadOnlyMemory<byte> password,
        Func<OrdinaryApiTarget, ReadOnlyMemory<byte>, ReadOnlyMemory<byte>, CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken, Func<T, byte[]?, CancellationToken, T>? complete = null) =>
        RunEnteredCompletedAsync(generation, expected, username, password, operation, cancellationToken,
            complete ?? ((result, _, _) => result));

    private async Task<TResult> RunEnteredCompletedAsync<T, TResult>(Guid generation, OrdinaryApiTarget expected,
        ReadOnlyMemory<byte> username, ReadOnlyMemory<byte> password,
        Func<OrdinaryApiTarget, ReadOnlyMemory<byte>, ReadOnlyMemory<byte>, CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken, Func<T, byte[]?, CancellationToken, TResult> complete)
    {
        ArgumentNullException.ThrowIfNull(expected);
        cancellationToken.ThrowIfCancellationRequested();
        RouterCredentialStore.ValidateInput(expected.RouterId, username.Span, password.Span);
        using var lease = session.AcquireQualificationOperation(generation);
        var store = new OrdinaryApiTargetStore(session.DatabasePath);
        var retained = store.Read(expected.RouterId);
        if (retained is null || !retained.Equals(expected)) throw Conflict();
        cancellationToken.ThrowIfCancellationRequested();

        // Own short-lived buffers; never modify the caller's memory. Copy only
        // after admission and keep the generation until transport and cleanup finish.
        byte[] user = username.ToArray();
        try
        {
            byte[] pass = password.ToArray();
            try
            {
                T result = await operation(retained, user, pass, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (!retained.Equals(store.Read(retained.RouterId))) throw Conflict();
                cancellationToken.ThrowIfCancellationRequested();
                return complete(result, null, cancellationToken);
            }
            finally { CryptographicOperations.ZeroMemory(pass); }
        }
        finally { CryptographicOperations.ZeroMemory(user); }
    }

    private static InvalidOperationException Conflict() =>
        new("Explicit matching ordinary API enrollment required; review target before connection.");
}
