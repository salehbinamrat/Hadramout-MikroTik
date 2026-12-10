using System.Security.Authentication;
using System.Security.Cryptography;
using Hadramout.Core;

namespace Hadramout.Infrastructure;

// One authenticated session, one in-flight command. No automatic retry or mutation API.
internal sealed class RouterOsSession : IDisposable
{
    private RouterOsTlsTransport? transport;
    private int busy;

    private RouterOsSession(RouterOsTlsTransport transport) => this.transport = transport;

    // Caller owns the input buffers and must keep them stable until this task completes.
    internal static Task<RouterOsSession> ConnectAsync(string host, string certificateName,
        ReadOnlyMemory<byte> username, ReadOnlyMemory<byte> password, int port = 8729,
        TimeSpan? timeout = null, ReadOnlyMemory<byte> trustedRootDer = default,
        CancellationToken cancellationToken = default) =>
        ConnectCoreAsync(host, certificateName, username, password, port, timeout, trustedRootDer,
            cancellationToken, expectedLeafSha256: null);

    // Explicit pin-required path for future verified target operations. No downgrade
    // to the ordinary read connection when pin validation fails.
    internal static Task<RouterOsSession> ConnectPinnedAsync(string host, string certificateName,
        string expectedLeafSha256, ReadOnlyMemory<byte> username, ReadOnlyMemory<byte> password,
        int port = 8729, TimeSpan? timeout = null, ReadOnlyMemory<byte> trustedRootDer = default,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedLeafSha256);
        return ConnectCoreAsync(host, certificateName, username, password, port, timeout, trustedRootDer,
            cancellationToken, expectedLeafSha256);
    }

    private static async Task<RouterOsSession> ConnectCoreAsync(string host, string certificateName,
        ReadOnlyMemory<byte> username, ReadOnlyMemory<byte> password, int port, TimeSpan? timeout,
        ReadOnlyMemory<byte> trustedRootDer, CancellationToken cancellationToken, string? expectedLeafSha256)
    {
        if (username.Length is < 1 or > 4096 || password.Length > 4096)
            throw new ArgumentException("RouterOS credential length is invalid.");
        TimeSpan limit = ValidateTimeout(timeout);
        cancellationToken.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(limit);
        RouterOsTlsTransport? connection = null;
        try
        {
            connection = await RouterOsTlsTransport.ConnectAsync(host, certificateName, port, limit,
                trustedRootDer, deadline.Token, expectedLeafSha256).ConfigureAwait(false);
            await AuthenticateAsync(connection.Stream, username, password, deadline.Token).ConfigureAwait(false);

            deadline.Token.ThrowIfCancellationRequested();
            var session = new RouterOsSession(connection);
            connection = null; // ownership transferred only after authenticated completion
            return session;
        }
        catch (Exception ex) when (deadline.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException("RouterOS connection and login deadline exceeded.", ex);
        }
        finally { connection?.Dispose(); }
    }

    // Synthetic qualification only. No DNS, remote endpoint, fallback or retry.
    // The existing pinned connection validates CA, name and leaf before login.
    // Consume the complete session on one operation and never expose a reusable
    // authenticated mutation stream.
    internal static async Task<T> RunPinnedLoopbackQualificationAsync<T>(RouterTarget target,
        RouterCredentialLease credential, TimeSpan timeout,
        Func<Stream, CancellationToken, Task<T>> operation, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(credential);
        ArgumentNullException.ThrowIfNull(operation);
        if (target.Host != "127.0.0.1" || target.TrustedRootDer.Length == 0)
            throw new InvalidOperationException("Synthetic qualification requires an explicitly pinned IPv4 loopback target.");
        token.ThrowIfCancellationRequested();
        using var session = await ConnectPinnedAsync(target.Host, target.CertificateName,
            target.LeafSha256, credential.UsernameMemory, credential.PasswordMemory,
            target.Port, timeout, target.TrustedRootDer, token).ConfigureAwait(false);
        return await session.ConsumeQualificationStreamAsync(operation, token).ConfigureAwait(false);
    }

    private async Task<T> ConsumeQualificationStreamAsync<T>(
        Func<Stream, CancellationToken, Task<T>> operation, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Interlocked.CompareExchange(ref busy, 1, 0) != 0)
            throw new InvalidOperationException("A RouterOS command is already running.");
        try
        {
            using var connection = Interlocked.Exchange(ref transport, null)
                ?? throw new ObjectDisposedException(nameof(RouterOsSession));
            return await operation(connection.Stream, token).ConfigureAwait(false);
        }
        finally { Volatile.Write(ref busy, 0); }
    }

    internal Task<string> ReadVersionAsync(TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        WithReadSessionAsync(ReadVersionCoreAsync, timeout, cancellationToken);

    internal Task<RouterOsResourceObservation> ReadResourcesAsync(TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        WithReadSessionAsync(ReadResourcesCoreAsync, timeout, cancellationToken);

    internal static async Task<RouterOsResourceObservation> ReadResourcesCoreAsync(Stream stream, CancellationToken token)
    {
        var rows = await ReadCommandAsync(stream,
            ["/system/resource/print"u8.ToArray(), "=.proplist=version,cpu-load,total-memory,free-memory,uptime"u8.ToArray()],
            RouterOsResourceObservation.Parse, 1, token).ConfigureAwait(false);
        if (rows.Count != 1)
            throw new InvalidDataException("RouterOS resource response must contain exactly one row.");
        return rows[0];
    }

    // Both reads share a session gate and a single deadline. Not an atomic remote snapshot.
    internal Task<RouterOsInventory> DiscoverAsync(TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        WithReadSessionAsync(DiscoverCoreAsync, timeout, cancellationToken);

    private async Task<RouterOsInventory> DiscoverCoreAsync(Stream stream, CancellationToken token)
    {
        string version = await ReadVersionCoreAsync(stream, token).ConfigureAwait(false);
        if (RouterOsInventory.ClassifyVersion(version) == RouterOsFamily.Unsupported)
            return RouterOsInventory.Classify(version, [], inventoryRead: false);
        var packages = await ReadCommandAsync(stream,
            ["/system/package/print"u8.ToArray(), "=.proplist=name,version,disabled,scheduled"u8.ToArray()],
            RouterOsInventory.ParsePackage, 256, token).ConfigureAwait(false);
        return RouterOsInventory.Classify(version, packages, inventoryRead: true);
    }

    internal Task<UserManager7LabReleaseObservation> ObserveUm7LabReleaseAsync(
        string expectedSystem, string expectedPackage, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        UserManager7SignedLabEvidence.RequireCompatibleRelease(expectedSystem, expectedPackage);
        return WithReadSessionAsync(async (stream, token) =>
        {
            var first = UserManager7LabReleaseObservation.RequireMatch(
                await DiscoverCoreAsync(stream, token).ConfigureAwait(false), expectedSystem, expectedPackage);
            var second = UserManager7LabReleaseObservation.RequireMatch(
                await DiscoverCoreAsync(stream, token).ConfigureAwait(false), expectedSystem, expectedPackage);
            if (first != second)
                throw new InvalidDataException("UM7 release observation changed during review.");
            token.ThrowIfCancellationRequested();
            return second;
        }, timeout, cancellationToken);
    }

    // Probe one account menu per call. A rejected or terminated command invalidates this
    // session; probing a different menu then requires a new authenticated connection.
    internal Task<RouterOsServiceProbe> ProbeServiceAsync(BackendKind backend, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(backend)) throw new ArgumentOutOfRangeException(nameof(backend));
        return WithReadSessionAsync(async (stream, token) =>
        {
            string version = await ReadVersionCoreAsync(stream, token).ConfigureAwait(false);
            var family = RouterOsInventory.ClassifyVersion(version);
            if (family == RouterOsFamily.Unsupported ||
                (backend == BackendKind.UserManager6 && family != RouterOsFamily.V6) ||
                (backend == BackendKind.UserManager7 && family != RouterOsFamily.V7))
                return new RouterOsServiceProbe(backend, family, RouterOsServiceProbeState.NotApplicable);

            // Fixed allowlist only. PPP secrets filtered to PPPoE; no credentials or rows requested.
            ReadOnlyMemory<byte>[] command = backend switch
            {
                BackendKind.UserManager6 => ["/tool/user-manager/user/print"u8.ToArray(), "=count-only="u8.ToArray()],
                BackendKind.UserManager7 => ["/user-manager/user/print"u8.ToArray(), "=count-only="u8.ToArray()],
                BackendKind.Hotspot => ["/ip/hotspot/user/print"u8.ToArray(), "=count-only="u8.ToArray()],
                BackendKind.Pppoe => ["/ppp/secret/print"u8.ToArray(), "=count-only="u8.ToArray(),
                    "?service=pppoe"u8.ToArray(), "?service=any"u8.ToArray(), "?#|"u8.ToArray()],
                _ => throw new ArgumentOutOfRangeException(nameof(backend))
            };
            await RouterOsWireCodec.WriteSentenceAsync(stream, command, token).ConfigureAwait(false);
            var reply = await RouterOsReplyReader.ReadAsync(stream, _ => 0, 1, token, countOnly: true)
                .ConfigureAwait(false);
            if (reply.Outcome == RouterOsReplyOutcome.Completed)
                return new RouterOsServiceProbe(backend, family, RouterOsServiceProbeState.Readable,
                    reply.CompletionCount ?? throw new InvalidDataException("Missing RouterOS count."));
            Dispose();
            return new RouterOsServiceProbe(backend, family,
                reply.Outcome == RouterOsReplyOutcome.Rejected ? RouterOsServiceProbeState.Rejected :
                RouterOsServiceProbeState.ConnectionTerminated, TrapCategory: reply.TrapCategory);
        }, timeout, cancellationToken);
    }

    // Count-only session observation. No subscriber fields are collected.
    internal Task<RouterOsSessionCount> ReadSessionCountAsync(BackendKind backend,
        TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        if (backend is not (BackendKind.Hotspot or BackendKind.Pppoe))
            throw new ArgumentOutOfRangeException(nameof(backend));
        return WithReadSessionAsync(async (stream, token) =>
        {
            string version = await ReadVersionCoreAsync(stream, token).ConfigureAwait(false);
            var family = RouterOsInventory.ClassifyVersion(version);
            if (family == RouterOsFamily.Unsupported)
                return new RouterOsSessionCount(backend, family, RouterOsServiceProbeState.NotApplicable);
            ReadOnlyMemory<byte>[] command = backend == BackendKind.Hotspot
                ? ["/ip/hotspot/active/print"u8.ToArray(), "=count-only="u8.ToArray()]
                : ["/ppp/active/print"u8.ToArray(), "=count-only="u8.ToArray(), "?service=pppoe"u8.ToArray()];
            await RouterOsWireCodec.WriteSentenceAsync(stream, command, token).ConfigureAwait(false);
            var reply = await RouterOsReplyReader.ReadAsync(stream, _ => 0, 1, token, countOnly: true)
                .ConfigureAwait(false);
            if (reply.Outcome == RouterOsReplyOutcome.Completed)
                return new RouterOsSessionCount(backend, family, RouterOsServiceProbeState.Readable,
                    reply.CompletionCount ?? throw new InvalidDataException("Missing RouterOS session count."));
            Dispose();
            return new RouterOsSessionCount(backend, family,
                reply.Outcome == RouterOsReplyOutcome.Rejected ? RouterOsServiceProbeState.Rejected :
                RouterOsServiceProbeState.ConnectionTerminated);
        }, timeout, cancellationToken);
    }

    // P19a: independent read-only qualification. The session wrapper enforces
    // authenticated exclusive TLS and the existing bounded command deadline.
    internal Task<PppoeLocalAccount?> ReadPppoeLocalAccountAsync(string username,
        TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        PppoeRecords.ValidateName(username, nameof(username));
        return WithReadSessionAsync((stream, token) =>
            ReadPppoeLocalAccountCoreAsync(stream, username, token), timeout, cancellationToken);
    }

    // Caller owns the authenticated exclusive stream and closes it on failure.
    // Not exposed to the desktop or production command dispatch.
    internal static async Task<PppoeLocalAccount?> ReadPppoeLocalAccountCoreAsync(
        Stream stream, string username, CancellationToken token)
    {
        PppoeRecords.ValidateName(username, nameof(username));
        await RequirePppoeFamilyAsync(stream, token).ConfigureAwait(false);
        return await ReadPppoeLocalAccountRowsAsync(stream, username, token).ConfigureAwait(false);
    }

    private static async Task<PppoeLocalAccount?> ReadPppoeLocalAccountRowsAsync(
        Stream stream, string username, CancellationToken token)
    {
        var rows = await ReadCommandAsync(stream,
            ["/ppp/secret/print"u8.ToArray(), "=.proplist=.id,name,profile,service,disabled"u8.ToArray(),
                UserManager6Records.Query("name", username)],
            words => PppoeRecords.ParseAccount(words, username), 1, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return rows.Count == 0 ? null : rows[0];
    }

    internal Task<PppoeLocalProfile?> ReadPppoeProfileAsync(string name,
        TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        PppoeRecords.ValidateName(name, nameof(name));
        return WithReadSessionAsync((stream, token) =>
            ReadPppoeProfileCoreAsync(stream, name, token), timeout, cancellationToken);
    }

    internal static async Task<PppoeLocalProfile?> ReadPppoeProfileCoreAsync(
        Stream stream, string name, CancellationToken token)
    {
        PppoeRecords.ValidateName(name, nameof(name));
        await RequirePppoeFamilyAsync(stream, token).ConfigureAwait(false);
        return await ReadPppoeProfileRowsAsync(stream, name, token).ConfigureAwait(false);
    }

    internal static async Task<PppoeLocalProfile?> ReadPppoeProfileRowsAsync(
        Stream stream, string name, CancellationToken token)
    {
        var rows = await ReadCommandAsync(stream,
            ["/ppp/profile/print"u8.ToArray(),
                "=.proplist=.id,name,rate-limit,only-one,session-timeout,idle-timeout"u8.ToArray(),
                UserManager6Records.Query("name", name)],
            words => PppoeRecords.ParseProfile(words, name), 1, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return rows.Count == 0 ? null : rows[0];
    }

    internal Task<IReadOnlyList<PppoeActiveSession>> ReadPppoeActiveSessionsAsync(string username,
        TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        PppoeRecords.ValidateName(username, nameof(username));
        return WithReadSessionAsync((stream, token) =>
            ReadPppoeActiveSessionsCoreAsync(stream, username, token), timeout, cancellationToken);
    }

    internal static async Task<IReadOnlyList<PppoeActiveSession>> ReadPppoeActiveSessionsCoreAsync(
        Stream stream, string username, CancellationToken token)
    {
        PppoeRecords.ValidateName(username, nameof(username));
        await RequirePppoeFamilyAsync(stream, token).ConfigureAwait(false);
        return await ReadPppoeActiveSessionsRowsAsync(stream, username, token).ConfigureAwait(false);
    }

    internal static async Task<IReadOnlyList<PppoeActiveSession>> ReadPppoeActiveSessionsRowsAsync(
        Stream stream, string username, CancellationToken token)
    {
        var rows = await ReadCommandAsync(stream,
            ["/ppp/active/print"u8.ToArray(), "=.proplist=.id,name,service,uptime"u8.ToArray(),
                UserManager6Records.Query("name", username), "?service=pppoe"u8.ToArray(), "?#&"u8.ToArray()],
            words => PppoeRecords.ParseActiveSession(words, username), 128, token).ConfigureAwait(false);
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
            if (!ids.Add(row.RemoteId)) throw new InvalidDataException("Duplicate PPPoE session identity.");
        token.ThrowIfCancellationRequested();
        return rows;
    }

    internal Task<PppoeLocalReview?> ReviewPppoeLocalAccountAsync(string username,
        TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        PppoeRecords.ValidateName(username, nameof(username));
        return WithReadSessionAsync((stream, token) =>
            ReviewPppoeLocalAccountCoreAsync(stream, username, token), timeout, cancellationToken);
    }

    // A single supported-family check, exclusive stream and shared deadline.
    // Repeated configuration reads detect observed drift, not all possible races.
    // The caller must close the stream on failure.
    internal static async Task<PppoeLocalReview?> ReviewPppoeLocalAccountCoreAsync(
        Stream stream, string username, CancellationToken token)
    {
        PppoeRecords.ValidateName(username, nameof(username));
        await RequirePppoeFamilyAsync(stream, token).ConfigureAwait(false);
        var account = await ReadPppoeLocalAccountRowsAsync(stream, username, token).ConfigureAwait(false);
        if (account is null) return null;
        if (!account.IncludesPppoeService)
            throw new InvalidOperationException("Local PPP account is not configured for PPPoE.");
        var profile = await ReadPppoeProfileRowsAsync(stream, account.Profile, token).ConfigureAwait(false)
            ?? throw new InvalidDataException("PPP referenced profile is not visible.");
        var sessions = await ReadPppoeActiveSessionsRowsAsync(stream, username, token).ConfigureAwait(false);
        var afterProfile = await ReadPppoeProfileRowsAsync(stream, account.Profile, token).ConfigureAwait(false);
        if (afterProfile != profile)
            throw new InvalidDataException("PPP profile changed during review.");
        var afterAccount = await ReadPppoeLocalAccountRowsAsync(stream, username, token).ConfigureAwait(false);
        if (afterAccount != account)
            throw new InvalidDataException("PPP local account changed during review.");
        token.ThrowIfCancellationRequested();
        return new PppoeLocalReview(account, profile, sessions);
    }

    internal Task<PppoeCreatePreflight> ReviewPppoeCreateAsync(string username, string profileName,
        TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        PppoeRecords.ValidateName(username, nameof(username));
        PppoeRecords.ValidateName(profileName, nameof(profileName));
        return WithReadSessionAsync((stream, token) =>
            ReviewPppoeCreateCoreAsync(stream, username, profileName, token), timeout, cancellationToken);
    }

    // Read-only diagnostic: any visible local PPP name is a conflict, including
    // other services. Name-matched PPPoE sessions may be externally authenticated.
    // A clear observation is not a reservation, atomic snapshot or permission to write.
    internal static async Task<PppoeCreatePreflight> ReviewPppoeCreateCoreAsync(Stream stream,
        string username, string profileName, CancellationToken token)
    {
        PppoeRecords.ValidateName(username, nameof(username));
        PppoeRecords.ValidateName(profileName, nameof(profileName));
        await RequirePppoeFamilyAsync(stream, token).ConfigureAwait(false);
        if (await ReadPppoeLocalAccountRowsAsync(stream, username, token).ConfigureAwait(false) is not null)
            return new(PppoeCreatePreflightState.LocalNameVisible);
        var profile = await ReadPppoeProfileRowsAsync(stream, profileName, token).ConfigureAwait(false);
        if (profile is null) return new(PppoeCreatePreflightState.ProfileNotVisible);
        if ((await ReadPppoeActiveSessionsRowsAsync(stream, username, token).ConfigureAwait(false)).Count != 0)
            return new(PppoeCreatePreflightState.VisibleSessionConflict, profile);
        if (await ReadPppoeProfileRowsAsync(stream, profileName, token).ConfigureAwait(false) != profile)
            throw new InvalidDataException("PPP create profile changed during review.");
        if (await ReadPppoeLocalAccountRowsAsync(stream, username, token).ConfigureAwait(false) is not null)
            return new(PppoeCreatePreflightState.LocalNameVisible, profile);
        var sessions = await ReadPppoeActiveSessionsRowsAsync(stream, username, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return new(sessions.Count == 0 ? PppoeCreatePreflightState.NoVisibleLocalConflict
            : PppoeCreatePreflightState.VisibleSessionConflict, profile, username);
    }

    internal Task<PppoeDisablePreflight> ReviewPppoeDisableAsync(string username, string expectedRemoteId,
        TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        ValidatePppoeDisableTarget(username, expectedRemoteId);
        return WithReadSessionAsync((stream, token) =>
            ReviewPppoeDisableCoreAsync(stream, username, expectedRemoteId, token), timeout, cancellationToken);
    }

    private static void ValidatePppoeDisableTarget(string username, string expectedRemoteId)
    {
        PppoeRecords.ValidateName(username, nameof(username));
        if (!UserManager6Records.IsOpaqueRemoteId(expectedRemoteId))
            throw new ArgumentException("Exact previously observed PPP account identity required.", nameof(expectedRemoteId));
    }

    // A PPP secret scoped to any service can affect other services; do not
    // treat it as an exclusive PPPoE target. Never infer session disconnection.
    internal static async Task<PppoeDisablePreflight> ReviewPppoeDisableCoreAsync(Stream stream,
        string username, string expectedRemoteId, CancellationToken token)
    {
        ValidatePppoeDisableTarget(username, expectedRemoteId);
        await RequirePppoeFamilyAsync(stream, token).ConfigureAwait(false);
        var first = await ReadPppoeLocalAccountRowsAsync(stream, username, token).ConfigureAwait(false);
        if (first is null) return new(PppoeDisablePreflightState.LocalAccountNotVisible);
        if (first.RemoteId != expectedRemoteId)
            throw new InvalidDataException("PPP disable account identity differs.");
        if (first.Service != "pppoe")
            return new(PppoeDisablePreflightState.ServiceScopeConflict, first);
        if (first.Disabled)
            return new(PppoeDisablePreflightState.AlreadyDisabled, first);
        if ((await ReadPppoeActiveSessionsRowsAsync(stream, username, token).ConfigureAwait(false)).Count != 0)
            return new(PppoeDisablePreflightState.VisibleSessionConflict, first);
        var second = await ReadPppoeLocalAccountRowsAsync(stream, username, token).ConfigureAwait(false);
        if (second != first)
            throw new InvalidDataException("PPP disable account scope changed during review.");
        var sessions = await ReadPppoeActiveSessionsRowsAsync(stream, username, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return new(sessions.Count == 0 ? PppoeDisablePreflightState.NoVisibleSessionConflict
            : PppoeDisablePreflightState.VisibleSessionConflict, first);
    }

    // Readback on a caller-owned authenticated stream. Always complete both
    // account/session reads, even when the account is absent or disabled.
    // Scope labels come from the local intent, not authenticated router identity.
    internal static async Task<PppoeDisableReviewObservation> ReadPppoeDisableObservationCoreAsync(
        Stream stream, PppoeDisableIntent intent, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(intent);
        token.ThrowIfCancellationRequested();
        string version = await ReadVersionCoreAsync(stream, token).ConfigureAwait(false);
        if (RouterOsInventory.ClassifyVersion(version) is not (RouterOsFamily.V6 or RouterOsFamily.V7))
            throw new NotSupportedException("Unsupported RouterOS family for PPP reconciliation read.");
        string username = intent.ExpectedAccount.Username;
        var first = await ReadPppoeLocalAccountRowsAsync(stream, username, token).ConfigureAwait(false);
        var sessionsBefore = await ReadPppoeActiveSessionsRowsAsync(stream, username, token).ConfigureAwait(false);
        var second = await ReadPppoeLocalAccountRowsAsync(stream, username, token).ConfigureAwait(false);
        var sessionsAfter = await ReadPppoeActiveSessionsRowsAsync(stream, username, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return new(intent.RouterId, intent.Host, intent.Port, version, true, first, second,
            sessionsBefore.Count != 0 || sessionsAfter.Count != 0);
    }

    private static async Task RequirePppoeFamilyAsync(Stream stream, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var family = RouterOsInventory.ClassifyVersion(
            await ReadVersionCoreAsync(stream, token).ConfigureAwait(false));
        if (family is not (RouterOsFamily.V6 or RouterOsFamily.V7))
            throw new NotSupportedException("Unsupported RouterOS family for PPP local read.");
    }

    // UM7 uses its own menu and name identity; never fall back to the legacy menu.
    // Local Hotspot adapter; never queries RADIUS credentials or remote secrets.
    internal Task<HotspotLocalUser?> FindHotspotLocalUserAsync(string username,
        TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        HotspotRecords.ValidateName(username, nameof(username));
        return WithReadSessionAsync<HotspotLocalUser?>(async (stream, token) =>
        {
            await RequireHotspotFamilyAsync(stream, token).ConfigureAwait(false);
            return await FindHotspotLocalUserCoreAsync(stream, username, token).ConfigureAwait(false);
        }, timeout, cancellationToken);
    }

    private static async Task<HotspotLocalUser?> FindHotspotLocalUserCoreAsync(Stream stream,
        string username, CancellationToken token)
    {
        var rows = await ReadCommandAsync(stream,
            ["/ip/hotspot/user/print"u8.ToArray(),
                "=.proplist=.id,name,disabled,server,profile,bytes-in,bytes-out,uptime,limit-bytes-in,limit-bytes-out,limit-bytes-total,limit-uptime"u8.ToArray(),
                UserManager6Records.Query("name", username)],
            words => HotspotRecords.ParseUser(words, username), 1, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return rows.Count == 0 ? null : rows[0];
    }

    internal Task<HotspotLocalProfile?> FindHotspotLocalProfileAsync(string name,
        TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        HotspotRecords.ValidateName(name, nameof(name));
        return WithReadSessionAsync<HotspotLocalProfile?>(async (stream, token) =>
        {
            await RequireHotspotFamilyAsync(stream, token).ConfigureAwait(false);
            return await FindHotspotLocalProfileCoreAsync(stream, name, token).ConfigureAwait(false);
        }, timeout, cancellationToken);
    }

    private static async Task<HotspotLocalProfile?> FindHotspotLocalProfileCoreAsync(Stream stream,
        string name, CancellationToken token)
    {
        var rows = await ReadCommandAsync(stream,
            ["/ip/hotspot/user/profile/print"u8.ToArray(),
                "=.proplist=.id,name,rate-limit,shared-users,session-timeout,idle-timeout"u8.ToArray(),
                UserManager6Records.Query("name", name)],
            words => HotspotRecords.ParseProfile(words, name), 1, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return rows.Count == 0 ? null : rows[0];
    }

    internal Task<IReadOnlyList<HotspotActiveSession>> ReadHotspotActiveSessionsAsync(string username,
        TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        HotspotRecords.ValidateName(username, nameof(username));
        return WithReadSessionAsync(async (stream, token) =>
        {
            await RequireHotspotFamilyAsync(stream, token).ConfigureAwait(false);
            return await ReadHotspotActiveSessionsCoreAsync(stream, username, token).ConfigureAwait(false);
        }, timeout, cancellationToken);
    }

    private static async Task<IReadOnlyList<HotspotActiveSession>> ReadHotspotActiveSessionsCoreAsync(
        Stream stream, string username, CancellationToken token)
    {
        var rows = await ReadCommandAsync(stream,
            ["/ip/hotspot/active/print"u8.ToArray(),
                "=.proplist=.id,user,server,domain,login-by,uptime,session-time-left,idle-time"u8.ToArray(),
                UserManager6Records.Query("user", username)],
            words => HotspotRecords.ParseActiveSession(words, username), 128, token).ConfigureAwait(false);
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
            if (!ids.Add(row.RemoteId)) throw new InvalidDataException("Duplicate Hotspot active session identity.");
        token.ThrowIfCancellationRequested();
        return rows;
    }

    // Bracket a single session observation with repeated account and profile
    // reads. This is not an atomic snapshot or proof of local authentication.
    internal Task<HotspotLocalReview?> ReviewHotspotLocalUserAsync(string username,
        TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        HotspotRecords.ValidateName(username, nameof(username));
        return WithReadSessionAsync<HotspotLocalReview?>(async (stream, token) =>
        {
            await RequireHotspotFamilyAsync(stream, token).ConfigureAwait(false);
            var first = await FindHotspotLocalUserCoreAsync(stream, username, token).ConfigureAwait(false);
            if (first is null) return null;
            if (first.Profile is not string name || first.Disabled is null)
                throw new InvalidDataException("Hotspot local review scope is incomplete.");
            try { HotspotRecords.ValidateName(name, nameof(name)); }
            catch (ArgumentException ex) { throw new InvalidDataException("Invalid Hotspot profile identity.", ex); }
            var profile = await FindHotspotLocalProfileCoreAsync(stream, name, token).ConfigureAwait(false)
                ?? throw new InvalidDataException("Hotspot referenced profile is not visible.");
            var sessions = await ReadHotspotActiveSessionsCoreAsync(stream, username, token).ConfigureAwait(false);
            var secondProfile = await FindHotspotLocalProfileCoreAsync(stream, name, token).ConfigureAwait(false);
            var second = await FindHotspotLocalUserCoreAsync(stream, username, token).ConfigureAwait(false);
            if (secondProfile != profile || second is null || !HotspotRecords.SameUserScope(first, second))
                throw new InvalidDataException("Hotspot local account or profile changed during review.");
            token.ThrowIfCancellationRequested();
            return new(second, profile, sessions);
        }, timeout, cancellationToken);
    }

    // Conservative read-only preflight. A completed empty result is not a
    // reservation, a guarantee of global uniqueness, or permission to create.
    internal Task<HotspotCreatePreflight> ReviewHotspotCreateAsync(string username, string profileName,
        TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        HotspotRecords.ValidateName(username, nameof(username));
        HotspotRecords.ValidateName(profileName, nameof(profileName));
        return WithReadSessionAsync((stream, token) => ReviewHotspotCreateCoreAsync(stream, username, profileName, token),
            timeout, cancellationToken);
    }

    // Shared by the read-only session and isolated qualification orchestrator.
    // The stream owner must enforce authentication, exclusivity and deadline.
    internal static async Task<HotspotCreatePreflight> ReviewHotspotCreateCoreAsync(Stream stream,
        string username, string profileName, CancellationToken token)
    {
        HotspotRecords.ValidateName(username, nameof(username));
        HotspotRecords.ValidateName(profileName, nameof(profileName));
        await RequireHotspotFamilyAsync(stream, token).ConfigureAwait(false);
        if (await FindHotspotLocalUserCoreAsync(stream, username, token).ConfigureAwait(false) is not null)
            return new(HotspotCreatePreflightState.LocalNameVisible);
        var profile = await FindHotspotLocalProfileCoreAsync(stream, profileName, token).ConfigureAwait(false);
        if (profile is null) return new(HotspotCreatePreflightState.ProfileNotVisible);
        if ((await ReadHotspotActiveSessionsCoreAsync(stream, username, token).ConfigureAwait(false)).Count != 0)
            return new(HotspotCreatePreflightState.VisibleSessionConflict, profile);
        if (await FindHotspotLocalProfileCoreAsync(stream, profileName, token).ConfigureAwait(false) != profile)
            throw new InvalidDataException("Hotspot create profile changed during review.");
        if (await FindHotspotLocalUserCoreAsync(stream, username, token).ConfigureAwait(false) is not null)
            return new(HotspotCreatePreflightState.LocalNameVisible, profile);
        var sessions = await ReadHotspotActiveSessionsCoreAsync(stream, username, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return new(sessions.Count == 0 ? HotspotCreatePreflightState.NoVisibleLocalConflict
            : HotspotCreatePreflightState.VisibleSessionConflict, profile);
    }

    internal static async Task<string?> ReadQualificationHotspotServerIdAsync(Stream stream,
        string serverName, CancellationToken token)
    {
        HotspotRecords.ValidateName(serverName, nameof(serverName));
        if (string.Equals(serverName, "all", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("An explicit isolated Hotspot server is required.", nameof(serverName));
        var rows = await ReadCommandAsync(stream,
            ["/ip/hotspot/print"u8.ToArray(), "=.proplist=.id,name,disabled"u8.ToArray(),
                UserManager6Records.Query("name", serverName)],
            words =>
            {
                string? id = UserManager6Records.ReadText(words, ".id", 33);
                if (!UserManager6Records.IsOpaqueRemoteId(id) ||
                    UserManager6Records.ReadText(words, "name", 128) != serverName ||
                    UserManager6Records.ReadText(words, "disabled", 8) is not ("no" or "false"))
                    throw new InvalidDataException("Hotspot lab server identity or enabled state differs.");
                return id!;
            }, 1, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return rows.Count == 0 ? null : rows[0];
    }

    // Never infer that disabling an account disconnects a session. Refuse
    // observed name matches even when their actual authentication source is unknown.
    internal Task<HotspotDisablePreflight> ReviewHotspotDisableAsync(string username, string expectedRemoteId,
        TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        HotspotRecords.ValidateName(username, nameof(username));
        if (!UserManager6Records.IsOpaqueRemoteId(expectedRemoteId))
            throw new ArgumentException("Exact previously observed account identity required.", nameof(expectedRemoteId));
        return WithReadSessionAsync<HotspotDisablePreflight>(async (stream, token) =>
        {
            await RequireHotspotFamilyAsync(stream, token).ConfigureAwait(false);
            var first = await FindHotspotLocalUserCoreAsync(stream, username, token).ConfigureAwait(false);
            if (first is null) return new(HotspotDisablePreflightState.LocalUserNotVisible);
            if (first.RemoteId != expectedRemoteId || first.Disabled is null)
                throw new InvalidDataException("Hotspot disable identity or state differs.");
            if (first.Disabled == true) return new(HotspotDisablePreflightState.AlreadyDisabled, first);
            if ((await ReadHotspotActiveSessionsCoreAsync(stream, username, token).ConfigureAwait(false)).Count != 0)
                return new(HotspotDisablePreflightState.VisibleSessionConflict, first);
            var second = await FindHotspotLocalUserCoreAsync(stream, username, token).ConfigureAwait(false);
            if (second is null || !HotspotRecords.SameUserScope(first, second))
                throw new InvalidDataException("Hotspot disable account scope changed during review.");
            var sessions = await ReadHotspotActiveSessionsCoreAsync(stream, username, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return new(sessions.Count == 0 ? HotspotDisablePreflightState.NoVisibleSessionConflict
                : HotspotDisablePreflightState.VisibleSessionConflict, second);
        }, timeout, cancellationToken);
    }

    private static async Task RequireHotspotFamilyAsync(Stream stream, CancellationToken token)
    {
        var family = RouterOsInventory.ClassifyVersion(
            await ReadVersionCoreAsync(stream, token).ConfigureAwait(false));
        if (family is not (RouterOsFamily.V6 or RouterOsFamily.V7))
            throw new NotSupportedException("Unsupported RouterOS family for Hotspot local read.");
    }

    internal Task<UserManager7Account?> FindUserManager7AccountAsync(string username,
        TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        UserManager6Records.ValidateKey(username, nameof(username));
        return WithReadSessionAsync<UserManager7Account?>(async (stream, token) =>
        {
            await RequireUserManager7FamilyAsync(stream, token).ConfigureAwait(false);
            return await FindUm7AccountCoreAsync(stream, username, token).ConfigureAwait(false);
        }, timeout, cancellationToken);
    }

    internal Task<UserManager7AssignmentEvidence?> ReadUserManager7AssignmentsAsync(string username,
        TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        UserManager6Records.ValidateKey(username, nameof(username));
        return WithReadSessionAsync<UserManager7AssignmentEvidence?>(async (stream, token) =>
        {
            await RequireUserManager7FamilyAsync(stream, token).ConfigureAwait(false);
            var account = await FindUm7AccountCoreAsync(stream, username, token).ConfigureAwait(false);
            if (account is null) return null;
            var assignments = await ReadUm7AssignmentsCoreAsync(stream, username, token).ConfigureAwait(false);
            // Same session is not an atomic router snapshot. Reject observed drift,
            // including disappearance/recreation of an identically named account.
            var after = await FindUm7AccountCoreAsync(stream, username, token).ConfigureAwait(false);
            if (after != account)
                throw new InvalidDataException("User Manager v7 account changed during assignment read.");
            token.ThrowIfCancellationRequested();
            return new(account, assignments);
        }, timeout, cancellationToken);
    }

    // Separate service policy, account state and profile observations. Do not
    // query/interpret assignments when the policy is disabled or unknown.
    internal Task<UserManager7ProfileStatusEvidence?> ReadUserManager7ProfileStatusAsync(string username,
        TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        UserManager6Records.ValidateKey(username, nameof(username));
        return WithReadSessionAsync<UserManager7ProfileStatusEvidence?>(async (stream, token) =>
        {
            await RequireUserManager7FamilyAsync(stream, token).ConfigureAwait(false);
            var account = await FindUm7AccountCoreAsync(stream, username, token).ConfigureAwait(false);
            if (account is null) return null;
            var settings = await ReadUm7ServiceSettingsCoreAsync(stream, token).ConfigureAwait(false);
            IReadOnlyList<UserManager7Assignment>? assignments = null;
            if (settings.Enabled == true && settings.UseProfiles == true)
                assignments = await ReadUm7AssignmentsCoreAsync(stream, username, token).ConfigureAwait(false);
            if (await ReadUm7ServiceSettingsCoreAsync(stream, token).ConfigureAwait(false) != settings ||
                await FindUm7AccountCoreAsync(stream, username, token).ConfigureAwait(false) != account)
                throw new InvalidDataException("User Manager v7 service policy or account changed during review.");
            token.ThrowIfCancellationRequested();
            return new(account, settings, assignments);
        }, timeout, cancellationToken);
    }

    private static async Task<UserManager7ServiceSettings> ReadUm7ServiceSettingsCoreAsync(Stream stream,
        CancellationToken token)
    {
        var rows = await ReadCommandAsync(stream,
            ["/user-manager/print"u8.ToArray(), "=.proplist=enabled,use-profiles"u8.ToArray()],
            UserManager7Records.ParseServiceSettings, 1, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        // A singleton setting row is mandatory. No visible row is not a disabled service.
        if (rows.Count != 1) throw new InvalidDataException("Missing User Manager v7 service settings.");
        return rows[0];
    }

    private static async Task<IReadOnlyList<UserManager7Assignment>> ReadUm7AssignmentsCoreAsync(
        Stream stream, string username, CancellationToken token)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var assignments = await ReadCommandAsync(stream,
            ["/user-manager/user-profile/print"u8.ToArray(),
                "=.proplist=.id,user,profile,state,end-time"u8.ToArray(),
                UserManager6Records.Query("user", username)],
            words =>
            {
                var row = UserManager7Records.ParseAssignment(words, username);
                if (!ids.Add(row.RemoteId))
                    throw new InvalidDataException("Duplicate User Manager v7 assignment identity.");
                return row;
            }, 128, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return assignments;
    }

    internal Task<UserManager7ActiveSessionEvidence?> ReadUserManager7ActiveSessionsAsync(string username,
        TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        UserManager6Records.ValidateKey(username, nameof(username));
        return WithReadSessionAsync<UserManager7ActiveSessionEvidence?>(async (stream, token) =>
        {
            await RequireUserManager7FamilyAsync(stream, token).ConfigureAwait(false);
            var account = await FindUm7AccountCoreAsync(stream, username, token).ConfigureAwait(false);
            if (account is null) return null;
            var sessions = await ReadUm7ActiveSessionsCoreAsync(stream, username, token).ConfigureAwait(false);
            if (await FindUm7AccountCoreAsync(stream, username, token).ConfigureAwait(false) != account)
                throw new InvalidDataException("User Manager v7 account changed during session read.");
            token.ThrowIfCancellationRequested();
            return new(account, sessions);
        }, timeout, cancellationToken);
    }

    // Read both observations under one deadline and one authenticated session.
    // Do not mix independently fetched profile and accounting results.
    internal Task<UserManager7CombinedObservation?> ReadUserManager7CombinedObservationAsync(string username,
        TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        UserManager6Records.ValidateKey(username, nameof(username));
        return WithReadSessionAsync<UserManager7CombinedObservation?>(async (stream, token) =>
        {
            await RequireUserManager7FamilyAsync(stream, token).ConfigureAwait(false);
            var account = await FindUm7AccountCoreAsync(stream, username, token).ConfigureAwait(false);
            if (account is null) return null;
            var settings = await ReadUm7ServiceSettingsCoreAsync(stream, token).ConfigureAwait(false);
            IReadOnlyList<UserManager7Assignment>? assignments = null;
            IReadOnlyList<UserManager7ActiveSession>? sessions = null;
            if (settings.Enabled == true)
            {
                if (settings.UseProfiles == true)
                    assignments = await ReadUm7AssignmentsCoreAsync(stream, username, token).ConfigureAwait(false);
                sessions = await ReadUm7ActiveSessionsCoreAsync(stream, username, token).ConfigureAwait(false);
            }
            if (await ReadUm7ServiceSettingsCoreAsync(stream, token).ConfigureAwait(false) != settings ||
                await FindUm7AccountCoreAsync(stream, username, token).ConfigureAwait(false) != account)
                throw new InvalidDataException("User Manager v7 policy or account changed during combined read.");
            token.ThrowIfCancellationRequested();
            return new(new(account, settings, assignments), sessions);
        }, timeout, cancellationToken);
    }

    private static async Task<IReadOnlyList<UserManager7ActiveSession>> ReadUm7ActiveSessionsCoreAsync(
        Stream stream, string username, CancellationToken token)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sessions = await ReadCommandAsync(stream,
            ["/user-manager/session/print"u8.ToArray(),
                "=.proplist=.id,user,active,download,upload,uptime,started,ended,last-accounting-packet,status"u8.ToArray(),
                UserManager6Records.Query("user", username), "?active=yes"u8.ToArray()],
            words =>
            {
                var row = UserManager7Records.ParseActiveSession(words, username);
                if (!ids.Add(row.RemoteId))
                    throw new InvalidDataException("Duplicate User Manager v7 active session identity.");
                return row;
            }, 128, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return sessions;
    }

    // For a profile-backed voucher with an explicit group, check only visible
    // conflicts on the same read session. No write path or claim is created.
    // Qualification-only readback. A receipt must come from a qualified caller;
    // this method does not authenticate or persist the receipt or authorize writes.
    internal Task<UserManager7DisabledCreationObservation?> ReadUserManager7DisabledCreationAsync(
        Guid reservationId, string username, string groupName, UserManager7CreateWireReceipt receipt,
        TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        ValidateUm7DisabledCreationScope(reservationId, username, groupName, receipt);
        return WithReadSessionAsync((stream, token) => ReadUm7DisabledCreationCoreAsync(
            stream, reservationId, username, groupName, receipt, token), timeout, cancellationToken);
    }

    private static void ValidateUm7DisabledCreationScope(Guid reservationId, string username,
        string groupName, UserManager7CreateWireReceipt receipt)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        if (reservationId == Guid.Empty)
            throw new ArgumentException("Reservation identity required.", nameof(reservationId));
        UserManager6Records.ValidateKey(username, nameof(username));
        UserManager6Records.ValidateKey(groupName, nameof(groupName));
        if (receipt.Outcome != UserManager7CreateWireOutcome.Acknowledged ||
            (receipt.ReturnedId is not null && !UserManager6Records.IsOpaqueRemoteId(receipt.ReturnedId)))
            throw new InvalidOperationException("Valid UM7 acknowledgement required for readback.");
    }

    internal static async Task<UserManager7DisabledCreationObservation?> ReadUm7DisabledCreationCoreAsync(
        Stream stream, Guid reservationId, string username, string groupName,
        UserManager7CreateWireReceipt receipt, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ValidateUm7DisabledCreationScope(reservationId, username, groupName, receipt);
        return await ReadUm7DisabledIdentityCoreAsync(stream, reservationId, username, groupName,
            receipt.ReturnedId, token).ConfigureAwait(false);
    }

    // Recovery uses the same exact marker and identity checks without fabricating
    // a successful receipt. A missing row is not proof that creation failed.
    internal Task<UserManager7DisabledCreationObservation?> ReadUm7UncertainCreationAsync(
        UserManager7UncertainCreationScope scope, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var intent = scope.Intent;
        if (intent.ReservationId == Guid.Empty ||
            scope.State is not (UserManager7CreateClaimState.DispatchStarted or UserManager7CreateClaimState.Indeterminate))
            throw new ArgumentException("Valid uncertain UM7 scope required.", nameof(scope));
        UserManager6Records.ValidateKey(intent.Username, nameof(intent.Username));
        UserManager6Records.ValidateKey(intent.GroupName, nameof(intent.GroupName));
        return WithReadSessionAsync((stream, token) => ReadUm7DisabledIdentityCoreAsync(
            stream, intent.ReservationId, intent.Username, intent.GroupName, null, token), timeout, cancellationToken);
    }

    private static async Task<UserManager7DisabledCreationObservation?> ReadUm7DisabledIdentityCoreAsync(
        Stream stream, Guid reservationId, string username, string groupName, string? expectedId,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        await RequireUserManager7FamilyAsync(stream, token).ConfigureAwait(false);
        return await ReadUm7DisabledIdentityOnV7Async(stream, reservationId, username, groupName,
            expectedId, token).ConfigureAwait(false);
    }

    private static async Task<UserManager7DisabledCreationObservation?> ReadUm7DisabledIdentityOnV7Async(
        Stream stream, Guid reservationId, string username, string groupName, string? expectedId,
        CancellationToken token)
    {
        var rows = await ReadCommandAsync(stream,
            ["/user-manager/user/print"u8.ToArray(), "=.proplist=.id,name,group,disabled,comment"u8.ToArray(),
                UserManager6Records.Query("name", username)],
            words => UserManager7Records.ParseDisabledCreationObservation(
                words, reservationId, username, groupName, expectedId), 1, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return rows.Count == 0 ? null : rows[0];
    }

    // A completed empty assignment read is not proof of full visibility.
    // This read-only preflight never grants dispatch permission or infers entitlement.
    internal Task<UserManager7ProfileLinkPreflightEvidence> ReadUm7ProfileLinkPreflightAsync(
        UserManager7ProfileLinkScope scope, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var intent = scope.Intent;
        if (intent.ReservationId == Guid.Empty || !UserManager6Records.IsOpaqueRemoteId(scope.RemoteId) ||
            scope.ClaimState is not (UserManager7CreateClaimState.DispatchStarted or UserManager7CreateClaimState.Indeterminate) ||
            (!scope.FromRecovery && scope.ClaimState != UserManager7CreateClaimState.DispatchStarted))
            throw new ArgumentException("Valid positive UM7 creation scope required.", nameof(scope));
        UserManager6Records.ValidateKey(intent.Username, nameof(intent.Username));
        UserManager6Records.ValidateKey(intent.ProfileName, nameof(intent.ProfileName));
        UserManager6Records.ValidateKey(intent.GroupName, nameof(intent.GroupName));
        return WithReadSessionAsync<UserManager7ProfileLinkPreflightEvidence>(async (stream, token) =>
        {
            await RequireUserManager7FamilyAsync(stream, token).ConfigureAwait(false);
            var settings = await ReadUm7ServiceSettingsCoreAsync(stream, token).ConfigureAwait(false);
            if (settings.Enabled == false) return new(UserManager7ProfileLinkPreflightState.ServiceDisabled);
            if (settings.Enabled != true || settings.UseProfiles is null)
                return new(UserManager7ProfileLinkPreflightState.PolicyUnknown);
            if (settings.UseProfiles == false) return new(UserManager7ProfileLinkPreflightState.ProfilesNotUsed);
            var account = await ReadUm7DisabledIdentityOnV7Async(stream, intent.ReservationId,
                intent.Username, intent.GroupName, scope.RemoteId, token).ConfigureAwait(false);
            if (account is null) return new(UserManager7ProfileLinkPreflightState.AccountNotVisible);
            var profile = await ReadUm7ProfileCoreAsync(stream, intent.ProfileName, token).ConfigureAwait(false);
            if (profile is null) return new(UserManager7ProfileLinkPreflightState.ProfileNotVisible);
            var group = await ReadUm7GroupCoreAsync(stream, intent.GroupName, token).ConfigureAwait(false);
            if (group is null) return new(UserManager7ProfileLinkPreflightState.GroupNotVisible, profile);
            var assignments = await ReadUm7AssignmentsCoreAsync(stream, intent.Username, token).ConfigureAwait(false);
            if (assignments.Count != 0)
                return new(UserManager7ProfileLinkPreflightState.AssignmentsVisible, profile, group, assignments);
            if (await ReadUm7ServiceSettingsCoreAsync(stream, token).ConfigureAwait(false) != settings ||
                await ReadUm7ProfileCoreAsync(stream, intent.ProfileName, token).ConfigureAwait(false) != profile ||
                await ReadUm7GroupCoreAsync(stream, intent.GroupName, token).ConfigureAwait(false) != group ||
                await ReadUm7DisabledIdentityOnV7Async(stream, intent.ReservationId, intent.Username,
                    intent.GroupName, scope.RemoteId, token).ConfigureAwait(false) != account)
                throw new InvalidDataException("UM7 profile link scope changed during read.");
            assignments = await ReadUm7AssignmentsCoreAsync(stream, intent.Username, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return new(assignments.Count == 0 ? UserManager7ProfileLinkPreflightState.NoVisibleConflict :
                UserManager7ProfileLinkPreflightState.AssignmentsVisible, profile, group, assignments);
        }, timeout, cancellationToken);
    }

    // Read-only qualification evidence. A missing row is not proof that linking failed.
    internal Task<UserManager7Assignment?> ReadUm7AcknowledgedLinkAsync(
        UserManager7AcknowledgedLinkScope scope, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return ReadUm7LinkIdentityAsync(scope.Creation, scope.Claim, scope.Acknowledgement.ReturnedId,
            acknowledged: true, timeout, cancellationToken);
    }

    // No synthetic acknowledgement and no automatic retry or claim transition.
    internal Task<UserManager7Assignment?> ReadUm7UncertainLinkAsync(
        UserManager7UncertainLinkScope scope, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return ReadUm7LinkIdentityAsync(scope.Creation, scope.Claim, null,
            acknowledged: false, timeout, cancellationToken);
    }

    // Revalidate the exact retained assignment, not just its username/profile.
    // Neither a historical row nor a fresh read grants activation authority.
    internal async Task<UserManager7Assignment> AuditUm7PositiveLinkAsync(
        UserManager7PositiveLinkScope scope, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ValidateUm7PositiveLinkScope(scope);
        var observation = await ReadUm7LinkIdentityAsync(scope.Creation, scope.Claim, scope.AssignmentRemoteId,
            acknowledged: scope.Acknowledgement is not null, timeout, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return observation ?? throw new InvalidDataException("Retained UM7 assignment is not visible.");
    }

    private static void ValidateUm7PositiveLinkScope(UserManager7PositiveLinkScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (!UserManager6Records.IsOpaqueRemoteId(scope.AssignmentRemoteId) ||
            (scope.Acknowledgement is null) == (scope.Recovery is null) ||
            (scope.Acknowledgement?.ReturnedId is string returned && returned != scope.AssignmentRemoteId) ||
            (scope.Recovery is { } r && (r.RemoteId != scope.AssignmentRemoteId ||
                r.StateAtObservation is not (UserManager7ProfileLinkClaimState.DispatchStarted or UserManager7ProfileLinkClaimState.Indeterminate) ||
                (r.StateAtObservation == UserManager7ProfileLinkClaimState.Indeterminate &&
                    scope.Claim.State != UserManager7ProfileLinkClaimState.Indeterminate))))
            throw new ArgumentException("Valid positive UM7 link provenance required.", nameof(scope));
    }

    // Raw policy observations only. No effective allowance or authorization inference.
    internal Task<UserManager7PositiveLinkPolicyAudit> AuditUm7PositiveLinkPolicyAsync(
        UserManager7PositiveLinkScope scope, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        AuditUm7PositiveLinkPolicyCoreAsync(scope, null, timeout, cancellationToken);

    // The caller supplies independently reviewed raw group policy, not a live
    // observation promoted to expected policy. No authorization is inferred.
    internal Task<UserManager7GroupPolicyAudit> AuditUm7GroupPolicyAsync(
        UserManager7PositiveLinkScope scope, UserManager7GroupPolicy expected,
        TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        AuditUm7GroupPolicyCoreAsync(scope, expected, null, timeout, cancellationToken);

    // Conservative qualification subset: one explicitly expected canonical
    // shared-users value; no individual caller lock or extra RADIUS attributes.
    // Profile override semantics and effective NAS rights remain unqualified.
    internal Task<UserManager7IndividualPolicyAudit> AuditUm7IndividualPolicyAsync(
        UserManager7PositiveLinkScope scope, UserManager7GroupPolicy expectedGroup,
        string expectedSharedUsers, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        AuditUm7IndividualPolicyCoreAsync(scope, expectedGroup, expectedSharedUsers, false, timeout, cancellationToken);

    // No write, dispatch claim or eligibility decision is returned.
    internal Task<UserManager7IndividualPolicyAudit> ReviewUm7PreactivationAsync(
        UserManager7PositiveLinkScope scope, UserManager7GroupPolicy expectedGroup,
        string expectedSharedUsers, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        AuditUm7IndividualPolicyCoreAsync(scope, expectedGroup, expectedSharedUsers, true, timeout, cancellationToken);

    // Read-only qualification: bracket the full policy audit with exact release
    // observations on the same session and deadline, not separate connections.
    internal Task<UserManager7IndividualPolicyAudit> ReviewUm7ReleaseBoundPreactivationAsync(
        UserManager7PositiveLinkScope scope, UserManager7GroupPolicy expectedGroup,
        string expectedSharedUsers, string expectedSystem, string expectedPackage,
        TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        UserManager7SignedLabEvidence.RequireCompatibleRelease(expectedSystem, expectedPackage);
        UserManager7LabReleaseObservation? first = null;
        async Task Observe(Stream stream, CancellationToken token)
        {
            var current = UserManager7LabReleaseObservation.RequireMatch(
                await DiscoverCoreAsync(stream, token).ConfigureAwait(false), expectedSystem, expectedPackage);
            if (first is not null && first != current)
                throw new InvalidDataException("UM7 release changed across preactivation review.");
            first = current;
        }
        return AuditUm7IndividualPolicyCoreAsync(scope, expectedGroup, expectedSharedUsers,
            true, timeout, cancellationToken, Observe);
    }

    private async Task<UserManager7IndividualPolicyAudit> AuditUm7IndividualPolicyCoreAsync(
        UserManager7PositiveLinkScope scope, UserManager7GroupPolicy expectedGroup,
        string expectedSharedUsers, bool preactivation, TimeSpan? timeout, CancellationToken cancellationToken,
        Func<Stream, CancellationToken, Task>? observeRelease = null)
    {
        ValidateUm7PositiveLinkScope(scope);
        _ = UserManager7ExpectedIndividualPolicyStore.ParseSharedUsers(expectedSharedUsers);
        var intent = scope.Creation.Intent;
        UserManager7IndividualPolicy? first = null;
        async Task InspectUser(Stream stream, CancellationToken token)
        {
            var rows = await ReadCommandAsync(stream,
                ["/user-manager/user/print"u8.ToArray(),
                    "=.proplist=.id,name,group,disabled,comment,shared-users,caller-id,attributes"u8.ToArray(),
                    UserManager6Records.Query("name", intent.Username)],
                words => UserManager7Records.ParseIndividualPolicy(words, scope), 1, token).ConfigureAwait(false);
            if (rows.Count != 1 || rows[0].SharedUsersRaw != expectedSharedUsers ||
                rows[0].CallerIdRaw != "" || rows[0].AttributesRaw != "" ||
                (first is not null && rows[0] != first))
                throw new InvalidDataException("UM7 individual policy differs from supported expected policy.");
            first = rows[0];
            if (preactivation)
                UserManager7PreactivationChecks.RequireNoVisibleActiveSessions(
                    await ReadUm7ActiveSessionsCoreAsync(stream, intent.Username, token).ConfigureAwait(false));
        }
        var audit = await AuditUm7GroupPolicyCoreAsync(scope, expectedGroup, InspectUser,
            timeout, cancellationToken, preactivation ? expectedSharedUsers : null, observeRelease).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return new(audit, first ?? throw new InvalidDataException("Missing UM7 individual policy observation."));
    }

    private async Task<UserManager7GroupPolicyAudit> AuditUm7GroupPolicyCoreAsync(
        UserManager7PositiveLinkScope scope, UserManager7GroupPolicy expected,
        Func<Stream, CancellationToken, Task>? inspectUser,
        TimeSpan? timeout, CancellationToken cancellationToken, string? preactivationSharedUsers = null,
        Func<Stream, CancellationToken, Task>? observeRelease = null)
    {
        ValidateUm7PositiveLinkScope(scope);
        UserManager7ExpectedGroupPolicyStore.Validate(expected);
        if (expected.RemoteId != scope.Claim.GroupRemoteId ||
            expected.Name != scope.Creation.Intent.GroupName)
            throw new ArgumentException("Valid scope-bound explicit UM7 group policy required.", nameof(expected));
        UserManager7GroupPolicy? first = null;
        async Task InspectGroup(Stream stream, CancellationToken token)
        {
            var rows = await ReadCommandAsync(stream,
                ["/user-manager/user/group/print"u8.ToArray(),
                    "=.proplist=.id,name,outer-auths,inner-auths,attributes"u8.ToArray(),
                    UserManager6Records.Query("name", expected.Name)],
                words => UserManager7Records.ParseGroupPolicy(words, expected.Name), 1, token).ConfigureAwait(false);
            if (rows.Count != 1 || rows[0] != expected || (first is not null && rows[0] != first))
                throw new InvalidDataException("UM7 group policy differs from expected raw policy.");
            first = rows[0];
            if (inspectUser is not null)
                await inspectUser(stream, token).ConfigureAwait(false);
        }
        var audit = await AuditUm7PositiveLinkPolicyCoreAsync(scope, InspectGroup, timeout,
            cancellationToken, preactivationSharedUsers, observeRelease).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return new(audit, first ?? throw new InvalidDataException("Missing UM7 group policy observation."));
    }

    private async Task<UserManager7PositiveLinkPolicyAudit> AuditUm7PositiveLinkPolicyCoreAsync(
        UserManager7PositiveLinkScope scope, Func<Stream, CancellationToken, Task>? inspectGroup,
        TimeSpan? timeout, CancellationToken cancellationToken, string? preactivationSharedUsers = null,
        Func<Stream, CancellationToken, Task>? observeRelease = null)
    {
        ValidateUm7PositiveLinkScope(scope);
        UserManager7LinkedPolicy? first = null;
        async Task Inspect(Stream stream, UserManager7Profile profile, CancellationToken token)
        {
            var links = await ReadUm7ProfileLinksCoreAsync(stream, profile.Name, token).ConfigureAwait(false);
            if (links.Count == 0)
                throw new InvalidDataException("No visible UM7 limitation mapping.");
            var limitations = new List<UserManager7Limitation>();
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var name in links.Select(x => x.LimitationName).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal))
            {
                var limitation = await ReadUm7LimitationCoreAsync(stream, name, token).ConfigureAwait(false);
                if (limitation is null || !ids.Add(limitation.RemoteId))
                    throw new InvalidDataException("Missing or ambiguous UM7 limitation identity.");
                limitations.Add(limitation);
            }
            if (inspectGroup is not null)
                await inspectGroup(stream, token).ConfigureAwait(false);
            var sample = new UserManager7LinkedPolicy(profile,
                links.OrderBy(x => x.RemoteId, StringComparer.Ordinal).ToArray(), limitations.AsReadOnly());
            if (first is null) first = sample;
            else if (first.Profile != sample.Profile || !first.Links.SequenceEqual(sample.Links) ||
                !first.Limitations.SequenceEqual(sample.Limitations))
                throw new InvalidDataException("UM7 linked policy changed during audit.");
        }
        var observation = await ReadUm7LinkIdentityAsync(scope.Creation, scope.Claim, scope.AssignmentRemoteId,
            acknowledged: scope.Acknowledgement is not null, timeout, cancellationToken, Inspect,
            preactivationSharedUsers, observeRelease).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (observation is null || first is null)
            throw new InvalidDataException("Retained UM7 assignment policy is not visible.");
        return new(scope, observation, first);
    }

    private Task<UserManager7Assignment?> ReadUm7LinkIdentityAsync(
        UserManager7ProfileLinkScope creation, UserManager7ProfileLinkClaim claim,
        string? returned, bool acknowledged, TimeSpan? timeout, CancellationToken cancellationToken,
        Func<Stream, UserManager7Profile, CancellationToken, Task>? inspectPolicy = null,
        string? preactivationSharedUsers = null,
        Func<Stream, CancellationToken, Task>? observeRelease = null)
    {
        var intent = creation.Intent;
        UserManager6Records.ValidateKey(intent.Username, nameof(intent.Username));
        UserManager6Records.ValidateKey(intent.ProfileName, nameof(intent.ProfileName));
        UserManager6Records.ValidateKey(intent.GroupName, nameof(intent.GroupName));
        if (intent.ReservationId == Guid.Empty ||
            intent.Username.StartsWith('*') || intent.ProfileName.StartsWith('*') ||
            creation.ClaimState is not (UserManager7CreateClaimState.DispatchStarted or UserManager7CreateClaimState.Indeterminate) ||
            (!creation.FromRecovery && creation.ClaimState != UserManager7CreateClaimState.DispatchStarted) ||
            claim.State is not (UserManager7ProfileLinkClaimState.DispatchStarted or UserManager7ProfileLinkClaimState.Indeterminate) ||
            (acknowledged && claim.State != UserManager7ProfileLinkClaimState.DispatchStarted) ||
            claim.AccountRemoteId != creation.RemoteId ||
            !UserManager6Records.IsOpaqueRemoteId(claim.AccountRemoteId) ||
            !UserManager6Records.IsOpaqueRemoteId(claim.ProfileRemoteId) ||
            !UserManager6Records.IsOpaqueRemoteId(claim.GroupRemoteId) ||
            (returned is not null && !UserManager6Records.IsOpaqueRemoteId(returned)))
            throw new ArgumentException("Valid UM7 link review scope required.", nameof(creation));
        return WithReadSessionAsync<UserManager7Assignment?>(async (stream, token) =>
        {
            if (observeRelease is null)
                await RequireUserManager7FamilyAsync(stream, token).ConfigureAwait(false);
            else await observeRelease(stream, token).ConfigureAwait(false);
            var settings = await ReadUm7ServiceSettingsCoreAsync(stream, token).ConfigureAwait(false);
            if (settings.Enabled != true || settings.UseProfiles != true)
                throw new InvalidDataException("UM7 service policy not explicitly enabled.");
            var account = await ReadUm7DisabledIdentityOnV7Async(stream, intent.ReservationId,
                intent.Username, intent.GroupName, claim.AccountRemoteId, token).ConfigureAwait(false);
            if (account is null) throw new InvalidDataException("UM7 disabled account not visible.");
            var profile = await ReadUm7ProfileCoreAsync(stream, intent.ProfileName, token).ConfigureAwait(false);
            if (profile is null || profile.RemoteId != claim.ProfileRemoteId || profile.StartsWhenRaw != "first-auth")
                throw new InvalidDataException("UM7 profile identity or start policy changed.");
            var group = await ReadUm7GroupCoreAsync(stream, intent.GroupName, token).ConfigureAwait(false);
            if (group is null || group.RemoteId != claim.GroupRemoteId)
                throw new InvalidDataException("UM7 group identity changed.");
            var first = RequireExactUm7Link(await ReadUm7AssignmentsCoreAsync(stream, intent.Username, token)
                .ConfigureAwait(false), intent.Username, intent.ProfileName, returned);
            if (preactivationSharedUsers is not null)
            {
                UserManager7PreactivationChecks.RequireCompatibleProfile(profile, preactivationSharedUsers);
                UserManager7PreactivationChecks.RequireReadyAssignment(first);
            }
            if (inspectPolicy is not null) await inspectPolicy(stream, profile, token).ConfigureAwait(false);
            if (await ReadUm7ServiceSettingsCoreAsync(stream, token).ConfigureAwait(false) != settings ||
                await ReadUm7ProfileCoreAsync(stream, intent.ProfileName, token).ConfigureAwait(false) != profile ||
                await ReadUm7GroupCoreAsync(stream, intent.GroupName, token).ConfigureAwait(false) != group ||
                await ReadUm7DisabledIdentityOnV7Async(stream, intent.ReservationId, intent.Username,
                    intent.GroupName, claim.AccountRemoteId, token).ConfigureAwait(false) != account)
                throw new InvalidDataException("UM7 link scope changed during read.");
            var second = RequireExactUm7Link(await ReadUm7AssignmentsCoreAsync(stream, intent.Username, token)
                .ConfigureAwait(false), intent.Username, intent.ProfileName, returned);
            if (preactivationSharedUsers is not null)
                UserManager7PreactivationChecks.RequireReadyAssignment(second);
            if (inspectPolicy is not null) await inspectPolicy(stream, profile, token).ConfigureAwait(false);
            if (first != second) throw new InvalidDataException("UM7 assignment changed during read.");
            if (observeRelease is not null) await observeRelease(stream, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return second;
        }, timeout, cancellationToken);
    }

    internal static UserManager7Assignment? RequireExactUm7Link(
        IReadOnlyList<UserManager7Assignment> rows, string username, string profileName, string? returnedId)
    {
        if (rows.Count == 0) return null;
        if (rows.Count != 1) throw new InvalidDataException("Ambiguous UM7 assignment readback.");
        var row = rows[0];
        if (row.Username != username || row.ProfileName != profileName ||
            !UserManager6Records.IsOpaqueRemoteId(row.RemoteId) ||
            (returnedId is not null && row.RemoteId != returnedId))
            throw new InvalidDataException("UM7 assignment identity mismatch.");
        return row;
    }

    internal Task<UserManager7CreatePreflightEvidence> ReadUserManager7CreationPreflightAsync(
        string username, string profileName, string groupName, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        UserManager6Records.ValidateKey(username, nameof(username));
        UserManager6Records.ValidateKey(profileName, nameof(profileName));
        UserManager6Records.ValidateKey(groupName, nameof(groupName));
        return WithReadSessionAsync<UserManager7CreatePreflightEvidence>(async (stream, token) =>
        {
            await RequireUserManager7FamilyAsync(stream, token).ConfigureAwait(false);
            var settings = await ReadUm7ServiceSettingsCoreAsync(stream, token).ConfigureAwait(false);
            if (settings.Enabled == false)
                return new(UserManager7CreatePreflightState.ServiceDisabled, settings);
            if (settings.Enabled != true || settings.UseProfiles is null)
                return new(UserManager7CreatePreflightState.PolicyUnknown, settings);
            if (settings.UseProfiles == false)
                return new(UserManager7CreatePreflightState.ProfilesNotUsed, settings);

            var account = await FindUm7AccountCoreAsync(stream, username, token).ConfigureAwait(false);
            if (account is not null)
                return new(UserManager7CreatePreflightState.UsernameAlreadyVisible, settings, ExistingAccount: account);
            var profile = await ReadUm7ProfileCoreAsync(stream, profileName, token).ConfigureAwait(false);
            if (profile is null)
                return new(UserManager7CreatePreflightState.ProfileNotVisible, settings);
            var group = await ReadUm7GroupCoreAsync(stream, groupName, token).ConfigureAwait(false);
            if (group is null)
                return new(UserManager7CreatePreflightState.GroupNotVisible, settings, profile);

            if (await ReadUm7ServiceSettingsCoreAsync(stream, token).ConfigureAwait(false) != settings ||
                await ReadUm7ProfileCoreAsync(stream, profileName, token).ConfigureAwait(false) != profile ||
                await ReadUm7GroupCoreAsync(stream, groupName, token).ConfigureAwait(false) != group)
                throw new InvalidDataException("User Manager v7 creation preflight scope changed.");
            account = await FindUm7AccountCoreAsync(stream, username, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return account is null
                ? new(UserManager7CreatePreflightState.NoVisibleConflict, settings, profile, group)
                : new(UserManager7CreatePreflightState.UsernameAlreadyVisible, settings, profile, group, account);
        }, timeout, cancellationToken);
    }

    private static async Task<UserManager7GroupIdentity?> ReadUm7GroupCoreAsync(Stream stream,
        string name, CancellationToken token)
    {
        var rows = await ReadCommandAsync(stream,
            ["/user-manager/user/group/print"u8.ToArray(), "=.proplist=.id,name"u8.ToArray(),
                UserManager6Records.Query("name", name)],
            words => UserManager7Records.ParseGroupIdentity(words, name), 1, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return rows.Count == 0 ? null : rows[0];
    }

    internal Task<UserManager7ProfileMappingEvidence?> ReadUserManager7ProfileMappingAsync(string name,
        TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        UserManager6Records.ValidateKey(name, nameof(name));
        return WithReadSessionAsync<UserManager7ProfileMappingEvidence?>(async (stream, token) =>
        {
            await RequireUserManager7FamilyAsync(stream, token).ConfigureAwait(false);
            var profile = await ReadUm7ProfileCoreAsync(stream, name, token).ConfigureAwait(false);
            if (profile is null) return null;
            var links = await ReadUm7ProfileLinksCoreAsync(stream, name, token).ConfigureAwait(false);
            if (await ReadUm7ProfileCoreAsync(stream, name, token).ConfigureAwait(false) != profile)
                throw new InvalidDataException("User Manager v7 profile changed during mapping read.");
            token.ThrowIfCancellationRequested();
            return new(profile, links);
        }, timeout, cancellationToken);
    }

    private static async Task<IReadOnlyList<UserManager7ProfileLink>> ReadUm7ProfileLinksCoreAsync(
        Stream stream, string name, CancellationToken token)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var links = await ReadCommandAsync(stream,
            ["/user-manager/profile-limitation/print"u8.ToArray(),
                "=.proplist=.id,profile,limitation,from-time,till-time,weekdays"u8.ToArray(),
                UserManager6Records.Query("profile", name)],
            words =>
            {
                var row = UserManager7Records.ParseProfileLink(words, name);
                if (!ids.Add(row.RemoteId))
                    throw new InvalidDataException("Duplicate User Manager v7 profile limitation identity.");
                return row;
            }, 32, token).ConfigureAwait(false);
        return links;
    }

    private static async Task<UserManager7Profile?> ReadUm7ProfileCoreAsync(Stream stream,
        string name, CancellationToken token)
    {
        var rows = await ReadCommandAsync(stream,
            ["/user-manager/profile/print"u8.ToArray(),
                "=.proplist=.id,name,validity,starts-when,override-shared-users"u8.ToArray(),
                UserManager6Records.Query("name", name)],
            words => UserManager7Records.ParseProfile(words, name), 1, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return rows.Count == 0 ? null : rows[0];
    }

    internal Task<UserManager7Limitation?> FindUserManager7LimitationAsync(string name,
        TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        UserManager6Records.ValidateKey(name, nameof(name));
        return WithReadSessionAsync<UserManager7Limitation?>(async (stream, token) =>
        {
            await RequireUserManager7FamilyAsync(stream, token).ConfigureAwait(false);
            return await ReadUm7LimitationCoreAsync(stream, name, token).ConfigureAwait(false);
        }, timeout, cancellationToken);
    }

    private static async Task<UserManager7Limitation?> ReadUm7LimitationCoreAsync(
        Stream stream, string name, CancellationToken token)
    {
        var rows = await ReadCommandAsync(stream,
            ["/user-manager/limitation/print"u8.ToArray(),
                "=.proplist=.id,name,download-limit,upload-limit,transfer-limit,uptime-limit,rate-limit-rx,rate-limit-tx,reset-counters-interval,reset-counters-start-time"u8.ToArray(),
                UserManager6Records.Query("name", name)],
            words => UserManager7Records.ParseLimitation(words, name), 1, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return rows.Count == 0 ? null : rows[0];
    }

    private static async Task RequireUserManager7FamilyAsync(Stream stream, CancellationToken token)
    {
        string version = await ReadVersionCoreAsync(stream, token).ConfigureAwait(false);
        if (RouterOsInventory.ClassifyVersion(version) != RouterOsFamily.V7)
            throw new NotSupportedException("User Manager v7 requires a supported RouterOS v7 release.");
    }

    private static async Task<UserManager7Account?> FindUm7AccountCoreAsync(Stream stream,
        string username, CancellationToken token)
    {
        var rows = await ReadCommandAsync(stream,
            ["/user-manager/user/print"u8.ToArray(),
                "=.proplist=.id,name,disabled,group,shared-users"u8.ToArray(),
                UserManager6Records.Query("name", username)],
            words => UserManager7Records.ParseAccount(words, username), 1, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return rows.Count == 0 ? null : rows[0];
    }

    internal Task<UserManager6Account?> FindUserManager6AccountAsync(string customer, string username,
        TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        UserManager6Records.ValidateKey(customer, nameof(customer));
        UserManager6Records.ValidateKey(username, nameof(username));
        return WithReadSessionAsync<UserManager6Account?>(async (stream, token) =>
        {
            await RequireUserManager6FamilyAsync(stream, token).ConfigureAwait(false);
            var rows = await ReadCommandAsync(stream,
                ["/tool/user-manager/user/print"u8.ToArray(),
                    "=.proplist=customer,username,disabled,actual-profile,download-used,upload-used,uptime-used,active,incomplete,last-seen,active-sessions"u8.ToArray(),
                    UserManager6Records.Query("customer", customer), UserManager6Records.Query("username", username)],
                words => UserManager6Records.ParseAccount(words, customer, username), 1, token).ConfigureAwait(false);
            return rows.Count == 0 ? null : rows[0];
        }, timeout, cancellationToken);
    }

    internal Task<UserManager6Profile?> FindUserManager6ProfileAsync(string owner, string name,
        TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        UserManager6Records.ValidateKey(owner, nameof(owner));
        UserManager6Records.ValidateKey(name, nameof(name));
        return WithReadSessionAsync<UserManager6Profile?>(async (stream, token) =>
        {
            await RequireUserManager6FamilyAsync(stream, token).ConfigureAwait(false);
            var rows = await ReadCommandAsync(stream,
                ["/tool/user-manager/profile/print"u8.ToArray(),
                    "=.proplist=owner,name,validity,starts-at"u8.ToArray(),
                    UserManager6Records.Query("owner", owner), UserManager6Records.Query("name", name)],
                words => UserManager6Records.ParseProfile(words, owner, name), 1, token).ConfigureAwait(false);
            return rows.Count == 0 ? null : rows[0];
        }, timeout, cancellationToken);
    }

    internal Task<UserManager6Limitation?> FindUserManager6LimitationAsync(string owner, string name,
        TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        UserManager6Records.ValidateKey(owner, nameof(owner));
        UserManager6Records.ValidateKey(name, nameof(name));
        return WithReadSessionAsync<UserManager6Limitation?>(async (stream, token) =>
        {
            await RequireUserManager6FamilyAsync(stream, token).ConfigureAwait(false);
            var rows = await ReadCommandAsync(stream,
                ["/tool/user-manager/profile/limitation/print"u8.ToArray(),
                    "=.proplist=owner,name,download-limit,upload-limit,transfer-limit,uptime-limit,rate-limit-rx,rate-limit-tx"u8.ToArray(),
                    UserManager6Records.Query("owner", owner), UserManager6Records.Query("name", name)],
                words => UserManager6Records.ParseLimitation(words, owner, name), 1, token).ConfigureAwait(false);
            return rows.Count == 0 ? null : rows[0];
        }, timeout, cancellationToken);
    }

    // Completed read observations only; no reservation or write authorization.
    internal Task<UserManager6PreflightEvidence> ReadUserManager6CreationPreflightAsync(
        string owner, string profile, string username, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        UserManager6Records.ValidateKey(owner, nameof(owner));
        UserManager6Records.ValidateKey(profile, nameof(profile));
        UserManager6Records.ValidateKey(username, nameof(username));
        return WithReadSessionAsync((stream, token) => ReadUm6PreflightCoreAsync(stream, owner, profile, username, token),
            timeout, cancellationToken);
    }

    // Shared completed-read protocol; caller owns exclusive authenticated stream.
    internal static async Task<UserManager6PreflightEvidence> ReadUm6PreflightCoreAsync(
        Stream stream, string owner, string profile, string username, CancellationToken token)
    {
        UserManager6Records.ValidateKey(owner, nameof(owner));
        UserManager6Records.ValidateKey(profile, nameof(profile));
        UserManager6Records.ValidateKey(username, nameof(username));
        await RequireUserManager6FamilyAsync(stream, token).ConfigureAwait(false);
        var profiles = await ReadUniqueVisibleUm6ProfileAsync(stream, owner, profile, token).ConfigureAwait(false);
        if (profiles.Count == 0)
            return new UserManager6PreflightEvidence(UserManager6PreflightState.ProfileNotVisible, null, null);
        // No customer filter: any visible same-name account blocks creation.
        var customers = await ReadCommandAsync(stream,
            ["/tool/user-manager/user/print"u8.ToArray(),
                "=.proplist=customer,username"u8.ToArray(),
                UserManager6Records.Query("username", username)],
            words => UserManager6Records.ParseVisibleUsernameCustomer(words, username), 1, token).ConfigureAwait(false);
        return customers.Count == 0
            ? new UserManager6PreflightEvidence(UserManager6PreflightState.NoVisibleUsernameMatch, profiles[0], null)
            : new UserManager6PreflightEvidence(UserManager6PreflightState.UsernameAlreadyVisible, profiles[0], customers[0]);
    }

    // First verify a unique visible profile name and its owner. Legacy mapping rows
    // expose profile names but not owners; return explicitly non-authoritative evidence.
    internal Task<UserManager6ProfileMappingEvidence?> ReadUserManager6ProfileMappingAsync(
        string owner, string name, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        UserManager6Records.ValidateKey(owner, nameof(owner));
        UserManager6Records.ValidateKey(name, nameof(name));
        return WithReadSessionAsync<UserManager6ProfileMappingEvidence?>(async (stream, token) =>
        {
            await RequireUserManager6FamilyAsync(stream, token).ConfigureAwait(false);
            // Do not filter by owner here: that could hide a visible same-name collision.
            // Only the expected owner's exact row may pass the projector.
            var profiles = await ReadUniqueVisibleUm6ProfileAsync(stream, owner, name, token).ConfigureAwait(false);
            if (profiles.Count == 0) return null;
            var links = await ReadCommandAsync(stream,
                ["/tool/user-manager/profile/profile-limitation/print"u8.ToArray(),
                    "=.proplist=profile,limitation,from-time,till-time,weekdays"u8.ToArray(),
                    UserManager6Records.Query("profile", name)],
                words => UserManager6Records.ParseProfileLink(words, name), 32, token).ConfigureAwait(false);
            return new UserManager6ProfileMappingEvidence(profiles[0], links);
        }, timeout, cancellationToken);
    }

    // Qualification only. Call on an exclusively held, authenticated stream after
    // an acknowledged creation exchange. Never reconnect, retry, mutate or mark a
    // journal confirmed here; an absent row is only absence of visible evidence.
    internal static async Task<UserManager6DisabledCreationObservation?> ReadUm6DisabledCreationObservationAsync(
        Stream stream, Guid reservationId, string customer, string username,
        UserManager6CreateWireReceipt receipt, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(receipt);
        if (reservationId == Guid.Empty)
            throw new ArgumentException("Reservation identity required.", nameof(reservationId));
        UserManager6Records.ValidateKey(customer, nameof(customer));
        UserManager6Records.ValidateKey(username, nameof(username));
        if (receipt.Outcome != UserManager6CreateWireOutcome.Acknowledged ||
            (receipt.ReturnedId is not null && !UserManager6Records.IsOpaqueRemoteId(receipt.ReturnedId)))
            throw new InvalidOperationException("A valid acknowledged creation receipt is required.");
        return await ReadUm6DisabledIdentityCoreAsync(stream, reservationId, customer, username,
            receipt.ReturnedId, token).ConfigureAwait(false);
    }

    // Recovery has no fabricated acknowledgement: use only the retained expected ID, if any.
    internal Task<UserManager6DisabledCreationObservation?> ReadUm6RecoveryObservationAsync(
        UserManager6RecoveryScope scope, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return WithReadSessionAsync((stream, token) => ReadUm6DisabledIdentityCoreAsync(stream,
            scope.ReservationId, scope.Customer, scope.Username, scope.ExpectedRemoteId, token),
            timeout, cancellationToken);
    }

    // Read only, on one exclusive authenticated session. This is not evidence of
    // an assigned profile or permission to perform an add/activate/enable command.
    internal Task<UserManager6ProfileLinkReadEvidence> ReadUm6ProfileLinkPreflightAsync(
        UserManager6ProfileLinkScope scope, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var creation = scope.Creation;
        UserManager6Records.ValidateKey(scope.ProfileOwner, nameof(scope.ProfileOwner));
        UserManager6Records.ValidateKey(scope.ProfileName, nameof(scope.ProfileName));
        if ((creation.Recovery is null && creation.Evidence?.ObservedId is null) ||
            !UserManager6Records.IsOpaqueRemoteId(creation.ExpectedRemoteId))
            throw new InvalidOperationException("Prior exact disabled-account evidence required.");
        return WithReadSessionAsync<UserManager6ProfileLinkReadEvidence>(async (stream, token) =>
        {
            var accounts = await ReadProfileLinkAccountsAsync(stream, creation, token).ConfigureAwait(false);
            if (accounts.Count == 0)
                return new(UserManager6ProfileLinkReadState.AccountNotVisible, null, null);
            var (account, actualProfile) = accounts[0];
            // Missing/whitespace is unknown, never an empty-profile observation.
            // Any named profile (even the intended one) blocks a new link claim.
            if (actualProfile != string.Empty)
                return new(string.IsNullOrWhiteSpace(actualProfile)
                    ? UserManager6ProfileLinkReadState.AccountProfileUnknown
                    : UserManager6ProfileLinkReadState.AccountProfileAlreadyVisible, account, null, actualProfile);
            var profiles = await ReadUniqueVisibleUm6ProfileAsync(stream,
                scope.ProfileOwner, scope.ProfileName, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return profiles.Count == 0
                ? new(UserManager6ProfileLinkReadState.ProfileNotVisible, account, null, actualProfile)
                : new(UserManager6ProfileLinkReadState.BothVisible, account, profiles[0], actualProfile);
        }, timeout, cancellationToken);
    }

    // Review only: a named actual-profile and visible owner are not authoritative
    // assignment, activation, entitlement or print eligibility.
    internal Task<UserManager6ProfileLinkReviewEvidence> ReadUm6ProfileLinkReviewAsync(
        UserManager6ProfileLinkReviewScope scope, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var intent = scope.Intent;
        var creation = intent.Creation;
        UserManager6Records.ValidateKey(intent.ProfileOwner, nameof(intent.ProfileOwner));
        UserManager6Records.ValidateKey(intent.ProfileName, nameof(intent.ProfileName));
        if (scope.Entry.ReservationId != creation.ReservationId ||
            !Enum.IsDefined(scope.Entry.State) ||
            creation.State is not (UserManager6CreateState.Indeterminate or UserManager6CreateState.Acknowledged) ||
            (creation.Recovery is null && creation.Evidence?.ObservedId is null) ||
            !UserManager6Records.IsOpaqueRemoteId(creation.ExpectedRemoteId) ||
            scope.Entry.RemoteId != creation.ExpectedRemoteId)
            throw new InvalidOperationException("Matching retained profile link claim required.");
        return WithReadSessionAsync<UserManager6ProfileLinkReviewEvidence>(async (stream, token) =>
        {
            var accounts = await ReadProfileLinkAccountsAsync(stream, creation, token).ConfigureAwait(false);
            if (accounts.Count == 0)
                return new(scope, UserManager6ProfileLinkReviewState.AccountNotVisible, null, null, null);
            var (account, actualProfile) = accounts[0];
            if (actualProfile == string.Empty)
                return new(scope, UserManager6ProfileLinkReviewState.EmptyProfileReported, account, actualProfile, null);
            if (string.IsNullOrWhiteSpace(actualProfile))
                return new(scope, UserManager6ProfileLinkReviewState.ActualProfileUnknown, account, actualProfile, null);
            if (actualProfile != intent.ProfileName)
                return new(scope, UserManager6ProfileLinkReviewState.OtherProfileReported, account, actualProfile, null);
            var profiles = await ReadUniqueVisibleUm6ProfileAsync(stream,
                intent.ProfileOwner, intent.ProfileName, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return profiles.Count == 0
                ? new(scope, UserManager6ProfileLinkReviewState.IntendedNameProfileNotVisible, account, actualProfile, null)
                : new(scope, UserManager6ProfileLinkReviewState.IntendedNameAndOwnerVisible, account, actualProfile, profiles[0]);
        }, timeout, cancellationToken);
    }

    private static async Task<IReadOnlyList<(UserManager6DisabledCreationObservation Account, string? ActualProfile)>>
        ReadProfileLinkAccountsAsync(Stream stream, UserManager6RecoveryScope creation, CancellationToken token)
    {
        await RequireUserManager6FamilyAsync(stream, token).ConfigureAwait(false);
        var accounts = await ReadCommandAsync(stream,
            ["/tool/user-manager/user/print"u8.ToArray(),
                "=.proplist=.id,customer,username,disabled,comment,actual-profile"u8.ToArray(),
                UserManager6Records.Query("username", creation.Username)],
            words => UserManager6Records.ParseProfileLinkAccount(words, creation.ReservationId,
                creation.Customer, creation.Username, creation.ExpectedRemoteId!), 1, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return accounts;
    }

    private static async Task<UserManager6DisabledCreationObservation?> ReadUm6DisabledIdentityCoreAsync(
        Stream stream, Guid reservationId, string customer, string username, string? expectedId,
        CancellationToken token)
    {
        if (reservationId == Guid.Empty) throw new ArgumentException("Reservation identity required.", nameof(reservationId));
        UserManager6Records.ValidateKey(customer, nameof(customer));
        UserManager6Records.ValidateKey(username, nameof(username));
        if (expectedId is not null && !UserManager6Records.IsOpaqueRemoteId(expectedId))
            throw new ArgumentException("Invalid expected RouterOS identity.", nameof(expectedId));
        token.ThrowIfCancellationRequested();
        await RequireUserManager6FamilyAsync(stream, token).ConfigureAwait(false);
        // Global visible username match, not a customer-filtered query that could
        // conceal a conflicting account. More than one row fails closed.
        var rows = await ReadCommandAsync(stream,
            ["/tool/user-manager/user/print"u8.ToArray(),
                "=.proplist=.id,customer,username,disabled,comment"u8.ToArray(),
                UserManager6Records.Query("username", username)],
            words => UserManager6Records.ParseDisabledCreationObservation(words,
                reservationId, customer, username, expectedId), 1, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return rows.Count == 0 ? null : rows[0];
    }

    private static Task<IReadOnlyList<UserManager6Profile>> ReadUniqueVisibleUm6ProfileAsync(
        Stream stream, string owner, string name, CancellationToken token) =>
        ReadCommandAsync(stream,
            ["/tool/user-manager/profile/print"u8.ToArray(),
                "=.proplist=owner,name,validity,starts-at"u8.ToArray(),
                UserManager6Records.Query("name", name)],
            words => UserManager6Records.ParseProfile(words, owner, name), 1, token);

    private static async Task RequireUserManager6FamilyAsync(Stream stream, CancellationToken token)
    {
        string version = await ReadVersionCoreAsync(stream, token).ConfigureAwait(false);
        if (RouterOsInventory.ClassifyVersion(version) != RouterOsFamily.V6)
            throw new NotSupportedException("User Manager v6 requires a supported RouterOS v6 release.");
    }

    private async Task<T> WithReadSessionAsync<T>(Func<Stream, CancellationToken, Task<T>> read,
        TimeSpan? timeout, CancellationToken cancellationToken)
    {
        TimeSpan limit = ValidateTimeout(timeout);
        cancellationToken.ThrowIfCancellationRequested();
        if (Interlocked.CompareExchange(ref busy, 1, 0) != 0)
            throw new InvalidOperationException("A RouterOS command is already running.");
        try
        {
            RouterOsTlsTransport connection = Volatile.Read(ref transport)
                ?? throw new ObjectDisposedException(nameof(RouterOsSession));
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(limit);
            try
            {
                T result = await read(connection.Stream, deadline.Token).ConfigureAwait(false);
                deadline.Token.ThrowIfCancellationRequested();
                return result;
            }
            catch (Exception ex)
            {
                Dispose();
                if (deadline.IsCancellationRequested)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    throw new TimeoutException("RouterOS read command deadline exceeded.", ex);
                }
                throw;
            }
        }
        finally { Volatile.Write(ref busy, 0); }
    }

    // Shared fixed login framing for TLS and explicitly selected local API reads.
    internal static async Task AuthenticateAsync(Stream stream, ReadOnlyMemory<byte> username,
        ReadOnlyMemory<byte> password, CancellationToken token)
    {
        if (username.Length is < 1 or > 4096 || password.Length > 4096)
            throw new ArgumentException("RouterOS credential length is invalid.");
        byte[] nameWord = new byte[6 + username.Length];
        byte[] passwordWord = new byte[10 + password.Length];
        try
        {
            "=name="u8.CopyTo(nameWord);
            username.Span.CopyTo(nameWord.AsSpan(6));
            "=password="u8.CopyTo(passwordWord);
            password.Span.CopyTo(passwordWord.AsSpan(10));
            await RouterOsWireCodec.WriteSentenceAsync(stream,
                ["/login"u8.ToArray(), nameWord, passwordWord], token).ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(nameWord);
            CryptographicOperations.ZeroMemory(passwordWord);
        }

        byte[][] reply = await RouterOsWireCodec.ReadSentenceAsync(stream, token)
            .ConfigureAwait(false);
        try
        {
            // Post-v6.43 success is a bare !done. A challenge, trap, data or
            // an unexpected attribute must never be interpreted as authentication.
            if (reply.Length != 1 || !reply[0].AsSpan().SequenceEqual("!done"u8))
                throw new AuthenticationException("RouterOS login was rejected or returned an unsupported reply.");
        }
        finally { ClearWords(reply); }
    }

    internal static async Task<string> ReadVersionCoreAsync(Stream stream, CancellationToken token)
    {
        var rows = await ReadCommandAsync(stream,
            ["/system/resource/print"u8.ToArray(), "=.proplist=version"u8.ToArray()],
            words => RouterOsInventory.ReadAscii(words, "version", 128, required: true)!, 1, token)
            .ConfigureAwait(false);
        if (rows.Count != 1 || string.IsNullOrWhiteSpace(rows[0]))
            throw new InvalidDataException("RouterOS version response must contain exactly one valid row.");
        return rows[0];
    }

    private static async Task<IReadOnlyList<T>> ReadCommandAsync<T>(Stream stream,
        IReadOnlyList<ReadOnlyMemory<byte>> command, Func<byte[][], T> project,
        int maxRows, CancellationToken token)
    {
        await RouterOsWireCodec.WriteSentenceAsync(stream, command, token).ConfigureAwait(false);
        var reply = await RouterOsReplyReader.ReadAsync(stream, project, maxRows, token).ConfigureAwait(false);
        if (reply.Outcome != RouterOsReplyOutcome.Completed)
            throw new InvalidDataException(reply.Outcome == RouterOsReplyOutcome.Rejected
                ? "RouterOS rejected the read command." : "RouterOS closed the command session.");
        return reply.Rows;
    }

    private static TimeSpan ValidateTimeout(TimeSpan? timeout)
    {
        TimeSpan limit = timeout ?? TimeSpan.FromSeconds(15);
        if (limit <= TimeSpan.Zero || limit > TimeSpan.FromMinutes(2))
            throw new ArgumentOutOfRangeException(nameof(timeout));
        return limit;
    }

    private static void ClearWords(byte[][] words)
    {
        foreach (byte[] word in words) CryptographicOperations.ZeroMemory(word);
    }

    public void Dispose() => Interlocked.Exchange(ref transport, null)?.Dispose();
}
