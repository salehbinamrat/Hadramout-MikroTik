using System.Runtime.Versioning;

namespace Hadramout.Infrastructure;

// Explicit per-call synthetic target selection, not production authorization.
// Strings are exact enrolled values; no DNS or remote address is permitted.
internal sealed record HotspotLoopbackTarget(Guid Generation, Guid RouterId,
    int Port, string CertificateName, string LeafSha256);

[SupportedOSPlatform("windows")]
internal sealed class ManagedHotspotLoopbackQualification(ManagedDatabaseSession session)
{
    internal Task<HotspotQualificationCreateOutcome> CreateOnceAsync(HotspotLoopbackTarget selection,
        HotspotCreateIntent expected, string serverName, TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        HotspotRecords.ValidateName(serverName, nameof(serverName));
        if (string.Equals(serverName, "all", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("An explicit isolated Hotspot server is required.", nameof(serverName));
        return RunAsync(selection, expected, timeout, cancellationToken,
            path =>
            {
                if (new HotspotCreateClaimStore(path).Read(expected.ReservationId) is not null)
                    throw new InvalidOperationException("Hotspot claim already consumed.");
            },
            (path, stream, token) => new HotspotQualificationCreate(path)
                .CreateOnceAsync(expected, serverName, stream, token));
    }

    internal Task<HotspotReviewOutcome> ReviewOnceAsync(HotspotLoopbackTarget selection,
        HotspotReviewScope expected, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        return RunAsync(selection, expected.Scope.Intent, timeout, cancellationToken,
            path =>
            {
                if (new HotspotCreateClaimStore(path).ReadReviewScope(expected.Scope.Intent.ReservationId) != expected)
                    throw Conflict();
            },
            (path, stream, token) => new HotspotQualificationReview(path)
                .ReviewOnceAsync(expected, stream, token));
    }

    private async Task<T> RunAsync<T>(HotspotLoopbackTarget selection, HotspotCreateIntent expected,
        TimeSpan timeout, CancellationToken cancellationToken, Action<string> requireScope,
        Func<string, Stream, CancellationToken, Task<T>> operation)
    {
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(session);
        if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromMinutes(2))
            throw new ArgumentOutOfRangeException(nameof(timeout));
        cancellationToken.ThrowIfCancellationRequested();
        using var lease = session.AcquireQualificationOperation(selection.Generation);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        var token = deadline.Token;
        string path = session.DatabasePath;
        var intents = new HotspotCreateIntentStore(path);
        var targets = new RouterTargetStore(path);
        if (intents.Read(expected.ReservationId) != expected) throw Conflict();
        var target = targets.Read(expected.RouterId) ?? throw Conflict();
        if (target.Host != "127.0.0.1" || selection.RouterId != expected.RouterId ||
            selection.Port != target.Port || selection.CertificateName != target.CertificateName ||
            selection.LeafSha256 != target.LeafSha256 || expected.LeafSha256 != target.LeafSha256)
            throw Conflict();
        requireScope(path);
        token.ThrowIfCancellationRequested();
        using var admission = RouterOsReadRecovery.AcquireEndpoint(target.Host, target.Port, token);
        using var credential = new RouterCredentialStore(path).LoadReadOnly(expected.RouterId)
            ?? throw new InvalidOperationException("Synthetic qualification credentials are not configured.");
        token.ThrowIfCancellationRequested();
        return await RouterOsSession.RunPinnedLoopbackQualificationAsync(target, credential, timeout,
            async (stream, operationToken) =>
            {
                operationToken.ThrowIfCancellationRequested();
                var current = targets.Read(expected.RouterId);
                if (current is null || current.RouterId != target.RouterId ||
                    current.Host != target.Host || current.Port != target.Port ||
                    current.CertificateName != target.CertificateName || current.LeafSha256 != target.LeafSha256 ||
                    !current.TrustedRootDer.AsSpan().SequenceEqual(target.TrustedRootDer) ||
                    intents.Read(expected.ReservationId) != expected)
                    throw Conflict();
                requireScope(path);
                return await operation(path, stream, operationToken).ConfigureAwait(false);
            }, token).ConfigureAwait(false);
    }

    private static InvalidOperationException Conflict() =>
        new("Synthetic Hotspot qualification target or intent differs; review required.");
}
