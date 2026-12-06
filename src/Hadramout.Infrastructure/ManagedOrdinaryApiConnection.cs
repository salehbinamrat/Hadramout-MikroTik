using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace Hadramout.Infrastructure;

// Explicitly selected, enrolled ordinary API target; transient credentials
// only. No automatic saved credential reuse, mutation, fallback or retry.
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
            (t, u, p, token) => RouterLocalApiCheck.ReviewPppoeCreateAsync(
                t.Host, t.Port, u, p, accountName, profileName, token), cancellationToken);

    internal Task<PppoeDisablePreflight> ReviewDisableAsync(Guid generation, OrdinaryApiTarget expected,
        ReadOnlyMemory<byte> username, ReadOnlyMemory<byte> password, string accountName, string expectedRemoteId,
        CancellationToken cancellationToken = default) =>
        RunAsync(generation, expected, username, password,
            (t, u, p, token) => RouterLocalApiCheck.ReviewPppoeDisableAsync(
                t.Host, t.Port, u, p, accountName, expectedRemoteId, token), cancellationToken);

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
