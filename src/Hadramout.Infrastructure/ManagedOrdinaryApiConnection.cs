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

    internal ManagedOrdinaryApiConnection(ManagedDatabaseSession session)
        : this(session, RouterLocalApiCheck.CheckAsync) { }

    // Fixed-result transport seam for synthetic qualification tests only.
    internal ManagedOrdinaryApiConnection(ManagedDatabaseSession session,
        Func<string, int, ReadOnlyMemory<byte>, ReadOnlyMemory<byte>, CancellationToken,
            IProgress<RouterReadPhase>?, Task<RouterConnectionResult>> check)
    {
        this.session = session ?? throw new ArgumentNullException(nameof(session));
        this.check = check ?? throw new ArgumentNullException(nameof(check));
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
            async (t, u, p, token) => (await RouterLocalApiCheck.ReviewPppoeCreateAsync(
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
            async (t, u, p, token) => (await RouterLocalApiCheck.ReviewPppoeCreateAsync(
                t.Host, t.Port, u, p, accountName, profileName, token).ConfigureAwait(false))
                with { ObservedTarget = t }, cancellationToken);

    internal Task<PppoeDisablePreflight> ReviewSavedDisableAsync(Guid generation, OrdinaryApiTarget expected,
        string accountName, string expectedRemoteId, CancellationToken cancellationToken = default) =>
        RunSavedAsync(generation, expected,
            (t, u, p, token) => RouterLocalApiCheck.ReviewPppoeDisableAsync(
                t.Host, t.Port, u, p, accountName, expectedRemoteId, token), cancellationToken);

    private async Task<T> RunSavedAsync<T>(Guid generation, OrdinaryApiTarget expected,
        Func<OrdinaryApiTarget, ReadOnlyMemory<byte>, ReadOnlyMemory<byte>, CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken)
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
        return result;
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

    private async Task<T> RunAsync<T>(Guid generation, OrdinaryApiTarget expected,
        ReadOnlyMemory<byte> username, ReadOnlyMemory<byte> password,
        Func<OrdinaryApiTarget, ReadOnlyMemory<byte>, ReadOnlyMemory<byte>, CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken)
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
                return result;
            }
            finally { CryptographicOperations.ZeroMemory(pass); }
        }
        finally { CryptographicOperations.ZeroMemory(user); }
    }

    private static InvalidOperationException Conflict() =>
        new("Explicit matching ordinary API enrollment required; review target before connection.");
}
