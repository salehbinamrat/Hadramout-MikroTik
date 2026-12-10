using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using Hadramout.Core;

namespace Hadramout.Infrastructure;

// Recovery is intentionally exposed only for known read-only operations.
// Never replay an authentication failure, protocol failure or mutation.
internal static class RouterOsReadRecovery
{
    private static readonly RouterOsReadAdmission Admission = new(8);

    // Share the process-local endpoint lease with managed synthetic qualification.
    // A rejected operation never queues or opens another socket.
    internal static IDisposable AcquireEndpoint(string host, int port, CancellationToken cancellationToken) =>
        Admission.Acquire(host, port, cancellationToken);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(250);

    // The desktop qualification check is read-only, pin-required and shares admission/deadline.
    internal static Task<string> ReadPinnedVersionAsync(string host, string certificateName,
        string leafSha256, ReadOnlyMemory<byte> username, ReadOnlyMemory<byte> password,
        int port, ReadOnlyMemory<byte> trustedRootDer, CancellationToken cancellationToken,
        IProgress<RouterReadPhase>? progress = null) =>
        ReadAsync(host, certificateName, username, password, port, null, trustedRootDer,
            (session, token) => session.ReadVersionAsync(cancellationToken: token),
            cancellationToken, expectedLeafSha256: leafSha256, progress: progress);

    // Explicit stored-target reads only. Reuse admission, TLS pin and bounded retry.
    [SupportedOSPlatform("windows")]
    internal static Task<RouterOsInventory> DiscoverPinnedAsync(RouterTarget target,
        RouterCredentialLease credential, CancellationToken cancellationToken,
        IProgress<RouterReadPhase>? progress = null) =>
        ReadAsync(target.Host, target.CertificateName, credential.UsernameMemory, credential.PasswordMemory,
            target.Port, null, target.TrustedRootDer,
            (session, token) => session.DiscoverAsync(cancellationToken: token),
            cancellationToken, expectedLeafSha256: target.LeafSha256, progress: progress);

    [SupportedOSPlatform("windows")]
    internal static Task<RouterOsResourceObservation> ReadResourcesPinnedAsync(RouterTarget target,
        RouterCredentialLease credential, CancellationToken cancellationToken,
        IProgress<RouterReadPhase>? progress = null) =>
        ReadAsync(target.Host, target.CertificateName, credential.UsernameMemory, credential.PasswordMemory,
            target.Port, null, target.TrustedRootDer,
            (session, token) => session.ReadResourcesAsync(cancellationToken: token),
            cancellationToken, expectedLeafSha256: target.LeafSha256, progress: progress);

    [SupportedOSPlatform("windows")]
    internal static Task<RouterOsSessionCount> ReadSessionCountPinnedAsync(BackendKind backend, RouterTarget target,
        RouterCredentialLease credential, CancellationToken cancellationToken,
        IProgress<RouterReadPhase>? progress = null) =>
        ReadAsync(target.Host, target.CertificateName, credential.UsernameMemory, credential.PasswordMemory,
            target.Port, null, target.TrustedRootDer,
            (session, token) => session.ReadSessionCountAsync(backend, cancellationToken: token),
            cancellationToken, expectedLeafSha256: target.LeafSha256, progress: progress);

    [SupportedOSPlatform("windows")]
    internal static Task<RouterOsServiceProbe> ProbePinnedAsync(BackendKind backend, RouterTarget target,
        RouterCredentialLease credential, CancellationToken cancellationToken,
        IProgress<RouterReadPhase>? progress = null)
    {
        if (!Enum.IsDefined(backend)) throw new ArgumentOutOfRangeException(nameof(backend));
        return ReadAsync(target.Host, target.CertificateName, credential.UsernameMemory, credential.PasswordMemory,
            target.Port, null, target.TrustedRootDer,
            (session, token) => session.ProbeServiceAsync(backend, cancellationToken: token),
            cancellationToken, expectedLeafSha256: target.LeafSha256, progress: progress);
    }

    internal static Task<string> ReadVersionAsync(string host, string certificateName,
        ReadOnlyMemory<byte> username, ReadOnlyMemory<byte> password, int port = 8729,
        TimeSpan? timeout = null, ReadOnlyMemory<byte> trustedRootDer = default,
        CancellationToken cancellationToken = default) =>
        ReadAsync(host, certificateName, username, password, port, timeout, trustedRootDer,
            (session, token) => session.ReadVersionAsync(timeout, token), cancellationToken);

    internal static Task<RouterOsInventory> DiscoverAsync(string host, string certificateName,
        ReadOnlyMemory<byte> username, ReadOnlyMemory<byte> password, int port = 8729,
        TimeSpan? timeout = null, ReadOnlyMemory<byte> trustedRootDer = default,
        CancellationToken cancellationToken = default) =>
        ReadAsync(host, certificateName, username, password, port, timeout, trustedRootDer,
            (session, token) => session.DiscoverAsync(timeout, token), cancellationToken);

    internal static Task<RouterOsServiceProbe> ProbeServiceAsync(BackendKind backend,
        string host, string certificateName, ReadOnlyMemory<byte> username, ReadOnlyMemory<byte> password,
        int port = 8729, TimeSpan? timeout = null, ReadOnlyMemory<byte> trustedRootDer = default,
        CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(backend)) throw new ArgumentOutOfRangeException(nameof(backend));
        return ReadAsync(host, certificateName, username, password, port, timeout, trustedRootDer,
            (session, token) => session.ProbeServiceAsync(backend, timeout, token), cancellationToken);
    }

    internal static Task<UserManager6Account?> FindUserManager6AccountAsync(string customer, string username,
        string host, string certificateName, ReadOnlyMemory<byte> login, ReadOnlyMemory<byte> password,
        int port = 8729, TimeSpan? timeout = null, ReadOnlyMemory<byte> trustedRootDer = default,
        CancellationToken cancellationToken = default)
    {
        UserManager6Records.ValidateKey(customer, nameof(customer));
        UserManager6Records.ValidateKey(username, nameof(username));
        return ReadAsync(host, certificateName, login, password, port, timeout, trustedRootDer,
            (session, token) => session.FindUserManager6AccountAsync(customer, username, timeout, token),
            cancellationToken);
    }

    internal static Task<UserManager6Profile?> FindUserManager6ProfileAsync(string owner, string name,
        string host, string certificateName, ReadOnlyMemory<byte> login, ReadOnlyMemory<byte> password,
        int port = 8729, TimeSpan? timeout = null, ReadOnlyMemory<byte> trustedRootDer = default,
        CancellationToken cancellationToken = default)
    {
        UserManager6Records.ValidateKey(owner, nameof(owner));
        UserManager6Records.ValidateKey(name, nameof(name));
        return ReadAsync(host, certificateName, login, password, port, timeout, trustedRootDer,
            (session, token) => session.FindUserManager6ProfileAsync(owner, name, timeout, token),
            cancellationToken);
    }

    internal static Task<UserManager6Limitation?> FindUserManager6LimitationAsync(string owner, string name,
        string host, string certificateName, ReadOnlyMemory<byte> login, ReadOnlyMemory<byte> password,
        int port = 8729, TimeSpan? timeout = null, ReadOnlyMemory<byte> trustedRootDer = default,
        CancellationToken cancellationToken = default)
    {
        UserManager6Records.ValidateKey(owner, nameof(owner));
        UserManager6Records.ValidateKey(name, nameof(name));
        return ReadAsync(host, certificateName, login, password, port, timeout, trustedRootDer,
            (session, token) => session.FindUserManager6LimitationAsync(owner, name, timeout, token),
            cancellationToken);
    }

    internal static Task<UserManager6ProfileMappingEvidence?> ReadUserManager6ProfileMappingAsync(
        string owner, string name, string host, string certificateName, ReadOnlyMemory<byte> login,
        ReadOnlyMemory<byte> password, int port = 8729, TimeSpan? timeout = null,
        ReadOnlyMemory<byte> trustedRootDer = default, CancellationToken cancellationToken = default)
    {
        UserManager6Records.ValidateKey(owner, nameof(owner));
        UserManager6Records.ValidateKey(name, nameof(name));
        return ReadAsync(host, certificateName, login, password, port, timeout, trustedRootDer,
            (session, token) => session.ReadUserManager6ProfileMappingAsync(owner, name, timeout, token),
            cancellationToken);
    }

    // Only known reads can enter the bound path. The caller must keep its managed
    // database session alive and quiesce configuration/credential edits during the operation.
    [SupportedOSPlatform("windows")]
    internal static Task<string> ReadBoundVersionAsync(string databasePath, Guid routerId,
        TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        ReadBoundAsync(databasePath, routerId, timeout,
            (session, token) => session.ReadVersionAsync(timeout, token), cancellationToken);

    // Independent pinned release observation; not a signed statement or an
    // authorization. Caller must hold managed generation and quiesce edits.
    [SupportedOSPlatform("windows")]
    internal static async Task<UserManager7LabReleaseObservation> ObserveBoundUm7LabReleaseAsync(
        string databasePath, UserManager7LabEvidenceScope expected,
        TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        UserManager7SignedLabEvidence.RequireCompatibleRelease(expected.RouterOsVersion, expected.UserManagerVersion);
        cancellationToken.ThrowIfCancellationRequested();
        var journal = new UserManager7ProfileLinkJournal(databasePath);
        var scope = journal.ReadPositiveLinkScope(expected.ReservationId);
        var intent = scope.Creation.Intent;
        if (intent.RouterId != expected.RouterId || intent.LeafSha256 != expected.LeafSha256 ||
            scope.Claim.AccountRemoteId != expected.AccountRemoteId ||
            scope.AssignmentRemoteId != expected.AssignmentRemoteId)
            throw new InvalidOperationException("UM7 lab release scope does not match retained identity.");
        var observed = await ReadBoundAsync(databasePath, intent.RouterId, timeout,
            (session, token) => session.ObserveUm7LabReleaseAsync(expected.RouterOsVersion,
                expected.UserManagerVersion, timeout, token), cancellationToken,
            requiredPin: intent.LeafSha256).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (journal.ReadPositiveLinkScope(expected.ReservationId) != scope)
            throw new InvalidOperationException("UM7 retained identity changed during release review.");
        return observed;
    }

    [SupportedOSPlatform("windows")]
    internal static Task<HotspotLocalUser?> FindBoundHotspotLocalUserAsync(string databasePath,
        Guid routerId, string username, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        HotspotRecords.ValidateName(username, nameof(username));
        return ReadBoundAsync(databasePath, routerId, timeout,
            (session, token) => session.FindHotspotLocalUserAsync(username, timeout, token), cancellationToken);
    }

    [SupportedOSPlatform("windows")]
    internal static Task<HotspotLocalProfile?> FindBoundHotspotLocalProfileAsync(string databasePath,
        Guid routerId, string name, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        HotspotRecords.ValidateName(name, nameof(name));
        return ReadBoundAsync(databasePath, routerId, timeout,
            (session, token) => session.FindHotspotLocalProfileAsync(name, timeout, token), cancellationToken);
    }

    [SupportedOSPlatform("windows")]
    internal static Task<IReadOnlyList<HotspotActiveSession>> ReadBoundHotspotActiveSessionsAsync(
        string databasePath, Guid routerId, string username, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        HotspotRecords.ValidateName(username, nameof(username));
        return ReadBoundAsync(databasePath, routerId, timeout,
            (session, token) => session.ReadHotspotActiveSessionsAsync(username, timeout, token), cancellationToken);
    }

    [SupportedOSPlatform("windows")]
    internal static Task<HotspotLocalReview?> ReviewBoundHotspotLocalUserAsync(
        string databasePath, Guid routerId, string username, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        HotspotRecords.ValidateName(username, nameof(username));
        return ReadBoundAsync(databasePath, routerId, timeout,
            (session, token) => session.ReviewHotspotLocalUserAsync(username, timeout, token), cancellationToken);
    }

    // Read-only review of the retained local intent. The target can be reached
    // over LAN or an administrator-established VPN; trust is identical.
    [SupportedOSPlatform("windows")]
    internal static async Task<HotspotCreatePreflight> ReviewPreparedHotspotCreateAsync(
        string databasePath, Guid reservationId, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var store = new HotspotCreateIntentStore(databasePath);
        var intent = store.Read(reservationId)
            ?? throw new InvalidOperationException("Prepared Hotspot creation intent required.");
        var result = await ReadBoundAsync(databasePath, intent.RouterId, timeout,
            (session, token) => session.ReviewHotspotCreateAsync(intent.Username,
                intent.ProfileName, timeout, token), cancellationToken,
            requiredPin: intent.LeafSha256).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (store.Read(reservationId) != intent)
            throw new InvalidOperationException("Retained Hotspot intent changed during review.");
        return result;
    }

    [SupportedOSPlatform("windows")]
    internal static Task<HotspotCreatePreflight> ReviewBoundHotspotCreateAsync(
        string databasePath, Guid routerId, string username, string profileName,
        TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        HotspotRecords.ValidateName(username, nameof(username));
        HotspotRecords.ValidateName(profileName, nameof(profileName));
        return ReadBoundAsync(databasePath, routerId, timeout,
            (session, token) => session.ReviewHotspotCreateAsync(username, profileName, timeout, token), cancellationToken);
    }

    [SupportedOSPlatform("windows")]
    internal static Task<HotspotDisablePreflight> ReviewBoundHotspotDisableAsync(
        string databasePath, Guid routerId, string username, string expectedRemoteId,
        TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        HotspotRecords.ValidateName(username, nameof(username));
        if (!UserManager6Records.IsOpaqueRemoteId(expectedRemoteId))
            throw new ArgumentException("Exact previously observed account identity required.", nameof(expectedRemoteId));
        return ReadBoundAsync(databasePath, routerId, timeout,
            (session, token) => session.ReviewHotspotDisableAsync(username, expectedRemoteId, timeout, token), cancellationToken);
    }

    internal static Task<UserManager7Account?> FindUserManager7AccountAsync(string username,
        string host, string certificateName, ReadOnlyMemory<byte> login, ReadOnlyMemory<byte> password,
        int port = 8729, TimeSpan? timeout = null, ReadOnlyMemory<byte> trustedRootDer = default,
        CancellationToken cancellationToken = default)
    {
        UserManager6Records.ValidateKey(username, nameof(username));
        return ReadAsync(host, certificateName, login, password, port, timeout, trustedRootDer,
            (session, token) => session.FindUserManager7AccountAsync(username, timeout, token), cancellationToken);
    }

    [SupportedOSPlatform("windows")]
    internal static Task<UserManager7Account?> FindBoundUserManager7AccountAsync(string databasePath,
        Guid routerId, string username, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        UserManager6Records.ValidateKey(username, nameof(username));
        return ReadBoundAsync(databasePath, routerId, timeout,
            (session, token) => session.FindUserManager7AccountAsync(username, timeout, token), cancellationToken);
    }

    internal static Task<UserManager7AssignmentEvidence?> ReadUserManager7AssignmentsAsync(string username,
        string host, string certificateName, ReadOnlyMemory<byte> login, ReadOnlyMemory<byte> password,
        int port = 8729, TimeSpan? timeout = null, ReadOnlyMemory<byte> trustedRootDer = default,
        CancellationToken cancellationToken = default)
    {
        UserManager6Records.ValidateKey(username, nameof(username));
        return ReadAsync(host, certificateName, login, password, port, timeout, trustedRootDer,
            (session, token) => session.ReadUserManager7AssignmentsAsync(username, timeout, token), cancellationToken);
    }

    [SupportedOSPlatform("windows")]
    internal static Task<UserManager7AssignmentEvidence?> ReadBoundUserManager7AssignmentsAsync(
        string databasePath, Guid routerId, string username, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        UserManager6Records.ValidateKey(username, nameof(username));
        return ReadBoundAsync(databasePath, routerId, timeout,
            (session, token) => session.ReadUserManager7AssignmentsAsync(username, timeout, token), cancellationToken);
    }

    [SupportedOSPlatform("windows")]
    internal static Task<UserManager7ProfileStatusEvidence?> ReadBoundUserManager7ProfileStatusAsync(
        string databasePath, Guid routerId, string username, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        UserManager6Records.ValidateKey(username, nameof(username));
        return ReadBoundAsync(databasePath, routerId, timeout,
            (session, token) => session.ReadUserManager7ProfileStatusAsync(username, timeout, token), cancellationToken);
    }

    [SupportedOSPlatform("windows")]
    internal static Task<UserManager7CombinedObservation?> ReadBoundUserManager7CombinedObservationAsync(
        string databasePath, Guid routerId, string username, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        UserManager6Records.ValidateKey(username, nameof(username));
        return ReadBoundAsync(databasePath, routerId, timeout,
            (session, token) => session.ReadUserManager7CombinedObservationAsync(username, timeout, token), cancellationToken);
    }

    [SupportedOSPlatform("windows")]
    internal static Task<UserManager7ActiveSessionEvidence?> ReadBoundUserManager7ActiveSessionsAsync(
        string databasePath, Guid routerId, string username, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        UserManager6Records.ValidateKey(username, nameof(username));
        return ReadBoundAsync(databasePath, routerId, timeout,
            (session, token) => session.ReadUserManager7ActiveSessionsAsync(username, timeout, token), cancellationToken);
    }

    // Caller holds managed generation and quiesces configuration changes.
    [SupportedOSPlatform("windows")]
    internal static async Task<UserManager7ReadbackEvidence> ReadBoundUm7DisabledCreationAsync(
        string databasePath, Guid reservationId, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var journal = new UserManager7CreateClaimStore(databasePath);
        var scope = journal.ReadAcknowledgedScope(reservationId);
        var receipt = new UserManager7CreateWireReceipt(UserManager7CreateWireOutcome.Acknowledged,
            scope.Acknowledgement.ReturnedId);
        var observed = await ReadBoundAsync(databasePath, scope.Intent.RouterId, timeout,
            (session, token) => session.ReadUserManager7DisabledCreationAsync(reservationId,
                scope.Intent.Username, scope.Intent.GroupName, receipt, timeout, token),
            cancellationToken, requiredPin: scope.Intent.LeafSha256).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (journal.ReadAcknowledgedScope(reservationId) != scope)
            throw new InvalidOperationException("Local UM7 creation scope changed during readback.");
        return new(scope, observed);
    }

    // Caller holds managed generation and quiesces creation/configuration changes.
    // Review only; no claim transition, receipt synthesis or observation persistence.
    [SupportedOSPlatform("windows")]
    internal static async Task<UserManager7UncertainCreationReview> ReadBoundUm7UncertainCreationAsync(
        string databasePath, Guid reservationId, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var journal = new UserManager7CreateClaimStore(databasePath);
        var scope = journal.ReadUncertainCreationScope(reservationId);
        var observed = await ReadBoundAsync(databasePath, scope.Intent.RouterId, timeout,
            (session, token) => session.ReadUm7UncertainCreationAsync(scope, timeout, token),
            cancellationToken, requiredPin: scope.Intent.LeafSha256).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (journal.ReadUncertainCreationScope(reservationId) != scope)
            throw new InvalidOperationException("Local UM7 uncertain creation scope changed during review.");
        return new(scope, observed);
    }

    // Caller holds managed generation and quiesces creation/configuration.
    [SupportedOSPlatform("windows")]
    internal static async Task<UserManager7ProfileLinkPreflightEvidence> ReadBoundUm7ProfileLinkPreflightAsync(
        string databasePath, Guid reservationId, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        (await ReadBoundUm7ProfileLinkReviewAsync(databasePath, reservationId, timeout, cancellationToken)
            .ConfigureAwait(false)).Evidence;

    // The review is bound to the retained creation scope. It is not a production
    // authorization token and the caller must quiesce configuration.
    [SupportedOSPlatform("windows")]
    internal static async Task<UserManager7ProfileLinkReview> ReadBoundUm7ProfileLinkReviewAsync(
        string databasePath, Guid reservationId, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var journal = new UserManager7CreateClaimStore(databasePath);
        var scope = journal.ReadProfileLinkScope(reservationId);
        var evidence = await ReadBoundAsync(databasePath, scope.Intent.RouterId, timeout,
            (session, token) => session.ReadUm7ProfileLinkPreflightAsync(scope, timeout, token),
            cancellationToken, requiredPin: scope.Intent.LeafSha256).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (journal.ReadProfileLinkScope(reservationId) != scope)
            throw new InvalidOperationException("Local UM7 profile link scope changed during review.");
        return new(scope, evidence);
    }

    // Caller holds managed generation and quiesces configuration. No persistence or mutation.
    [SupportedOSPlatform("windows")]
    internal static async Task<UserManager7LinkReadbackEvidence> ReadBoundUm7AcknowledgedLinkAsync(
        string databasePath, Guid reservationId, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var journal = new UserManager7ProfileLinkJournal(databasePath);
        var scope = journal.ReadAcknowledgedLinkScope(reservationId);
        var intent = scope.Creation.Intent;
        var observation = await ReadBoundAsync(databasePath, intent.RouterId, timeout,
            (session, token) => session.ReadUm7AcknowledgedLinkAsync(scope, timeout, token),
            cancellationToken, requiredPin: intent.LeafSha256).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (journal.ReadAcknowledgedLinkScope(reservationId) != scope)
            throw new InvalidOperationException("Local UM7 acknowledged link scope changed during readback.");
        return new(scope, observation);
    }

    // No write, claim transition, synthetic receipt or persistence.
    // Caller holds managed generation and quiesces configuration.
    [SupportedOSPlatform("windows")]
    internal static async Task<UserManager7UncertainLinkReview> ReadBoundUm7UncertainLinkAsync(
        string databasePath, Guid reservationId, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var journal = new UserManager7ProfileLinkJournal(databasePath);
        var scope = journal.ReadUncertainLinkScope(reservationId);
        var intent = scope.Creation.Intent;
        var observation = await ReadBoundAsync(databasePath, intent.RouterId, timeout,
            (session, token) => session.ReadUm7UncertainLinkAsync(scope, timeout, token),
            cancellationToken, requiredPin: intent.LeafSha256).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (journal.ReadUncertainLinkScope(reservationId) != scope)
            throw new InvalidOperationException("Local UM7 uncertain link scope changed during review.");
        return new(scope, observation);
    }

    // Qualification-only audit. Caller holds managed generation and quiesces configuration.
    [SupportedOSPlatform("windows")]
    internal static async Task<UserManager7PositiveLinkAudit> AuditBoundUm7PositiveLinkAsync(
        string databasePath, Guid reservationId, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var journal = new UserManager7ProfileLinkJournal(databasePath);
        var scope = journal.ReadPositiveLinkScope(reservationId);
        var intent = scope.Creation.Intent;
        var observation = await ReadBoundAsync(databasePath, intent.RouterId, timeout,
            (session, token) => session.AuditUm7PositiveLinkAsync(scope, timeout, token),
            cancellationToken, requiredPin: intent.LeafSha256).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (journal.ReadPositiveLinkScope(reservationId) != scope)
            throw new InvalidOperationException("Local UM7 positive link scope changed during audit.");
        return new(scope, observation);
    }

    // Qualification-only raw policy audit; same local scope before and after pinned read.
    [SupportedOSPlatform("windows")]
    internal static async Task<UserManager7PositiveLinkPolicyAudit> AuditBoundUm7PositiveLinkPolicyAsync(
        string databasePath, Guid reservationId, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var journal = new UserManager7ProfileLinkJournal(databasePath);
        var scope = journal.ReadPositiveLinkScope(reservationId);
        var intent = scope.Creation.Intent;
        var audit = await ReadBoundAsync(databasePath, intent.RouterId, timeout,
            (session, token) => session.AuditUm7PositiveLinkPolicyAsync(scope, timeout, token),
            cancellationToken, requiredPin: intent.LeafSha256).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (journal.ReadPositiveLinkScope(reservationId) != scope)
            throw new InvalidOperationException("Local UM7 positive link scope changed during policy audit.");
        return audit;
    }

    // Qualification-only comparison with independently supplied expected policy.
    // No persistence or activation. The caller retains the managed generation.
    [SupportedOSPlatform("windows")]
    internal static async Task<UserManager7PositiveLinkPolicyAudit> CompareBoundUm7ExpectedPolicyAsync(
        string databasePath, Guid reservationId, UserManager7ExpectedPolicy expected,
        TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var snapshot = UserManager7PolicyComparison.Snapshot(expected);
        var journal = new UserManager7ProfileLinkJournal(databasePath);
        var scope = journal.ReadPositiveLinkScope(reservationId);
        UserManager7PolicyComparison.RequireBoundScope(snapshot, scope);
        var audit = await AuditBoundUm7PositiveLinkPolicyAsync(databasePath, reservationId, timeout,
            cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (audit.Scope != scope)
            throw new InvalidOperationException("Local UM7 scope changed during expected policy comparison.");
        UserManager7PolicyComparison.RequireMatch(snapshot, audit);
        return audit;
    }

    // Read only the independently registered baseline; never auto-enroll live values.
    [SupportedOSPlatform("windows")]
    internal static async Task<UserManager7PositiveLinkPolicyAudit> CompareRegisteredUm7ExpectedPolicyAsync(
        string databasePath, Guid reservationId, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var journal = new UserManager7ProfileLinkJournal(databasePath);
        var scope = journal.ReadPositiveLinkScope(reservationId);
        var store = new UserManager7ExpectedPolicyStore(databasePath);
        var expected = store.Read(scope.Creation.Intent.PlanId)
            ?? throw new InvalidOperationException("Registered UM7 expected policy required.");
        var audit = await CompareBoundUm7ExpectedPolicyAsync(databasePath, reservationId, expected,
            timeout, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var retained = store.Read(expected.PlanId);
        if (audit.Scope != scope || retained is null || !UserManager7ExpectedPolicyStore.Same(expected, retained))
            throw new InvalidOperationException("Registered UM7 policy scope changed during audit.");
        return audit;
    }

    // Caller holds managed generation and quiesces router configuration.
    // Group values are independently supplied; no group enrollment or write.
    [SupportedOSPlatform("windows")]
    internal static async Task<UserManager7GroupPolicyAudit> CompareRegisteredUm7GroupPolicyAsync(
        string databasePath, Guid reservationId, UserManager7GroupPolicy expectedGroup,
        TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var journal = new UserManager7ProfileLinkJournal(databasePath);
        var scope = journal.ReadPositiveLinkScope(reservationId);
        var intent = scope.Creation.Intent;
        var store = new UserManager7ExpectedPolicyStore(databasePath);
        var expected = store.Read(intent.PlanId)
            ?? throw new InvalidOperationException("Registered UM7 expected policy required.");
        UserManager7PolicyComparison.RequireBoundScope(expected, scope);
        var audit = await ReadBoundAsync(databasePath, intent.RouterId, timeout,
            (session, token) => session.AuditUm7GroupPolicyAsync(scope, expectedGroup, timeout, token),
            cancellationToken, requiredPin: intent.LeafSha256).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var retained = store.Read(intent.PlanId);
        if (journal.ReadPositiveLinkScope(reservationId) != scope || audit.LinkAudit.Scope != scope ||
            retained is null || !UserManager7ExpectedPolicyStore.Same(expected, retained))
            throw new InvalidOperationException("Local UM7 policy scope changed during group audit.");
        UserManager7PolicyComparison.RequireMatch(expected, audit.LinkAudit);
        return audit;
    }

    // Require both independently registered plan and group baselines.
    [SupportedOSPlatform("windows")]
    internal static async Task<UserManager7GroupPolicyAudit> CompareRetainedUm7GroupPolicyAsync(
        string databasePath, Guid reservationId, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var journal = new UserManager7ProfileLinkJournal(databasePath);
        var scope = journal.ReadPositiveLinkScope(reservationId);
        var planId = scope.Creation.Intent.PlanId;
        var store = new UserManager7ExpectedGroupPolicyStore(databasePath);
        var group = store.Read(planId)
            ?? throw new InvalidOperationException("Registered UM7 group policy required.");
        var audit = await CompareRegisteredUm7GroupPolicyAsync(databasePath, reservationId, group,
            timeout, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (audit.LinkAudit.Scope != scope || audit.Group != group ||
            journal.ReadPositiveLinkScope(reservationId) != scope || store.Read(planId) != group)
            throw new InvalidOperationException("Retained UM7 group policy scope changed during audit.");
        return audit;
    }

    // Qualification only; all three retained policy baselines must exist.
    [SupportedOSPlatform("windows")]
    internal static Task<UserManager7IndividualPolicyAudit> CompareRetainedUm7IndividualPolicyAsync(
        string databasePath, Guid reservationId,
        TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        CompareRetainedUm7IndividualPolicyCoreAsync(databasePath, reservationId, false, timeout, cancellationToken);

    // Caller retains the managed generation. A successful review is not
    // activation permission or proof of complete accounting visibility.
    [SupportedOSPlatform("windows")]
    internal static Task<UserManager7IndividualPolicyAudit> ReviewRetainedUm7PreactivationAsync(
        string databasePath, Guid reservationId,
        TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        CompareRetainedUm7IndividualPolicyCoreAsync(databasePath, reservationId, true, timeout, cancellationToken);

    // One pinned read of current releases and the full policy review.
    // The caller-supplied scope is independently expected, not a trust token.
    [SupportedOSPlatform("windows")]
    internal static Task<UserManager7IndividualPolicyAudit> ReviewRetainedUm7ReleaseBoundPreactivationAsync(
        string databasePath, UserManager7LabEvidenceScope expected,
        TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        UserManager7SignedLabEvidence.RequireCompatibleRelease(expected.RouterOsVersion, expected.UserManagerVersion);
        return CompareRetainedUm7IndividualPolicyCoreAsync(databasePath, expected.ReservationId,
            true, timeout, cancellationToken, expected);
    }

    [SupportedOSPlatform("windows")]
    private static async Task<UserManager7IndividualPolicyAudit> CompareRetainedUm7IndividualPolicyCoreAsync(
        string databasePath, Guid reservationId, bool preactivation,
        TimeSpan? timeout, CancellationToken cancellationToken,
        UserManager7LabEvidenceScope? releaseScope = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var journal = new UserManager7ProfileLinkJournal(databasePath);
        var scope = journal.ReadPositiveLinkScope(reservationId);
        var intent = scope.Creation.Intent;
        if (releaseScope is not null &&
            (releaseScope.ReservationId != reservationId || releaseScope.RouterId != intent.RouterId ||
             releaseScope.LeafSha256 != intent.LeafSha256 || releaseScope.AccountRemoteId != scope.Claim.AccountRemoteId ||
             releaseScope.AssignmentRemoteId != scope.AssignmentRemoteId))
            throw new InvalidOperationException("UM7 release-bound preactivation scope differs from retained identity.");
        var plans = new UserManager7ExpectedPolicyStore(databasePath);
        var groups = new UserManager7ExpectedGroupPolicyStore(databasePath);
        var expected = plans.Read(intent.PlanId)
            ?? throw new InvalidOperationException("Registered UM7 expected policy required.");
        var group = groups.Read(intent.PlanId)
            ?? throw new InvalidOperationException("Registered UM7 group policy required.");
        var individuals = new UserManager7ExpectedIndividualPolicyStore(databasePath);
        int shared = individuals.Read(intent.PlanId)
            ?? throw new InvalidOperationException("Registered UM7 individual policy required.");
        string expectedSharedUsers = shared.ToString(System.Globalization.CultureInfo.InvariantCulture);
        UserManager7PolicyComparison.RequireBoundScope(expected, scope);
        if (preactivation)
            UserManager7PreactivationChecks.RequireCompatibleProfile(expected.Policy.Profile, expectedSharedUsers);
        var audit = await ReadBoundAsync(databasePath, intent.RouterId, timeout,
            (session, token) => releaseScope is not null
                ? session.ReviewUm7ReleaseBoundPreactivationAsync(scope, group, expectedSharedUsers,
                    releaseScope.RouterOsVersion, releaseScope.UserManagerVersion, timeout, token)
                : preactivation
                    ? session.ReviewUm7PreactivationAsync(scope, group, expectedSharedUsers, timeout, token)
                    : session.AuditUm7IndividualPolicyAsync(scope, group, expectedSharedUsers, timeout, token),
            cancellationToken, requiredPin: intent.LeafSha256).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var retained = plans.Read(intent.PlanId);
        if (audit.GroupAudit.LinkAudit.Scope != scope || audit.GroupAudit.Group != group ||
            journal.ReadPositiveLinkScope(reservationId) != scope || groups.Read(intent.PlanId) != group ||
            individuals.Read(intent.PlanId) != shared ||
            retained is null || !UserManager7ExpectedPolicyStore.Same(expected, retained))
            throw new InvalidOperationException("Retained UM7 policy scope changed during individual audit.");
        UserManager7PolicyComparison.RequireMatch(expected, audit.GroupAudit.LinkAudit);
        return audit;
    }

    // Explicit recovery recording; caller holds managed generation and quiesces configuration.
    [SupportedOSPlatform("windows")]
    internal static async Task<bool> RecordBoundUm7LinkRecoveryAsync(string databasePath,
        Guid reservationId, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        var review = await ReadBoundUm7UncertainLinkAsync(databasePath, reservationId, timeout,
            cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return new UserManager7ProfileLinkJournal(databasePath).TryRecordLinkRecovery(review);
    }

    // Explicit qualification-only read then record. Caller retains managed generation.
    [SupportedOSPlatform("windows")]
    internal static async Task<bool> RecordBoundUm7LinkObservationAsync(string databasePath,
        Guid reservationId, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        var evidence = await ReadBoundUm7AcknowledgedLinkAsync(databasePath, reservationId, timeout,
            cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return new UserManager7ProfileLinkJournal(databasePath).TryRecordLinkObservation(evidence);
    }

    [SupportedOSPlatform("windows")]
    internal static async Task<bool> RecordBoundUm7RecoveryAsync(string databasePath,
        Guid reservationId, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        var review = await ReadBoundUm7UncertainCreationAsync(databasePath, reservationId, timeout,
            cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return new UserManager7CreateClaimStore(databasePath).TryRecordRecoveryObservation(review);
    }

    [SupportedOSPlatform("windows")]
    internal static async Task<bool> RecordBoundUm7DisabledCreationAsync(string databasePath,
        Guid reservationId, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        var evidence = await ReadBoundUm7DisabledCreationAsync(databasePath, reservationId, timeout,
            cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return new UserManager7CreateClaimStore(databasePath).TryRecordDisabledObservation(evidence);
    }

    [SupportedOSPlatform("windows")]
    internal static Task<UserManager7CreatePreflightEvidence> ReadBoundUserManager7CreationPreflightAsync(
        string databasePath, Guid routerId, string username, string profileName, string groupName,
        TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        UserManager6Records.ValidateKey(username, nameof(username));
        UserManager6Records.ValidateKey(profileName, nameof(profileName));
        UserManager6Records.ValidateKey(groupName, nameof(groupName));
        return ReadBoundAsync(databasePath, routerId, timeout,
            (session, token) => session.ReadUserManager7CreationPreflightAsync(
                username, profileName, groupName, timeout, token), cancellationToken);
    }

    [SupportedOSPlatform("windows")]
    internal static Task<UserManager7ProfileMappingEvidence?> ReadBoundUserManager7ProfileMappingAsync(
        string databasePath, Guid routerId, string name, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        UserManager6Records.ValidateKey(name, nameof(name));
        return ReadBoundAsync(databasePath, routerId, timeout,
            (session, token) => session.ReadUserManager7ProfileMappingAsync(name, timeout, token), cancellationToken);
    }

    [SupportedOSPlatform("windows")]
    internal static Task<UserManager7Limitation?> FindBoundUserManager7LimitationAsync(
        string databasePath, Guid routerId, string name, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        UserManager6Records.ValidateKey(name, nameof(name));
        return ReadBoundAsync(databasePath, routerId, timeout,
            (session, token) => session.FindUserManager7LimitationAsync(name, timeout, token), cancellationToken);
    }

    [SupportedOSPlatform("windows")]
    internal static Task<UserManager6Account?> FindBoundUserManager6AccountAsync(string databasePath,
        Guid routerId, string customer, string username, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        UserManager6Records.ValidateKey(customer, nameof(customer));
        UserManager6Records.ValidateKey(username, nameof(username));
        return ReadBoundAsync(databasePath, routerId, timeout,
            (session, token) => session.FindUserManager6AccountAsync(customer, username, timeout, token),
            cancellationToken);
    }

    [SupportedOSPlatform("windows")]
    internal static Task<UserManager6PreflightEvidence> ReadPreparedUm6PreflightAsync(
        string databasePath, Guid reservationId, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var scope = new UserManager6CreateJournal(databasePath).ReadPreparedPreflightScope(reservationId);
        return ReadBoundAsync(databasePath, scope.RouterId, timeout,
            (session, token) => session.ReadUserManager6CreationPreflightAsync(
                scope.ProfileOwner, scope.ProfileName, scope.Username, timeout, token),
            cancellationToken, requiredPin: scope.LeafSha256);
    }

    // Read-only recovery; no mutation, no inferred acknowledgement and no replay.
    // Caller must hold the managed generation and quiesce creation/configuration changes.
    [SupportedOSPlatform("windows")]
    internal static async Task<UserManager6RecoveryObservation> ReadBoundUm6RecoveryAsync(
        string databasePath, Guid reservationId, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var journal = new UserManager6CreateJournal(databasePath);
        var scope = journal.ReadBoundRecoveryScope(reservationId);
        var observed = await ReadBoundAsync(databasePath, scope.RouterId, timeout,
            (session, token) => session.ReadUm6RecoveryObservationAsync(scope, timeout, token),
            cancellationToken, requiredPin: scope.LeafSha256).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (journal.ReadBoundRecoveryScope(reservationId) != scope)
            throw new InvalidOperationException("Local creation evidence changed during review.");
        return new(scope, observed);
    }

    // Explicit review action; the only router operation remains the pinned read.
    // Do not promote journal state, synthesize an acknowledgement or authorize activation.
    [SupportedOSPlatform("windows")]
    internal static async Task<bool> RecordBoundUm6RecoveryAsync(string databasePath,
        Guid reservationId, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        var observation = await ReadBoundUm6RecoveryAsync(databasePath, reservationId, timeout,
            cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return new UserManager6CreateJournal(databasePath).TryRecordRecoveryObservation(observation);
    }

    // The entire read may retry only through the existing read-only recovery path.
    // The caller must hold the managed generation and quiesce configuration changes.
    [SupportedOSPlatform("windows")]
    internal static async Task<UserManager6ProfileLinkReadEvidence> ReadBoundUm6ProfileLinkPreflightAsync(
        string databasePath, Guid reservationId, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var journal = new UserManager6CreateJournal(databasePath);
        var scope = journal.ReadProfileLinkScope(reservationId);
        var evidence = await ReadBoundAsync(databasePath, scope.Creation.RouterId, timeout,
            (session, token) => session.ReadUm6ProfileLinkPreflightAsync(scope, timeout, token),
            cancellationToken, requiredPin: scope.Creation.LeafSha256).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (journal.ReadProfileLinkScope(reservationId) != scope)
            throw new InvalidOperationException("Local profile intent or creation evidence changed during review.");
        return evidence;
    }

    // Review a retained link claim, never recreate it or alter its state.
    // Caller holds managed generation and quiesces creation/configuration changes.
    [SupportedOSPlatform("windows")]
    internal static async Task<UserManager6ProfileLinkReviewEvidence> ReadBoundUm6ProfileLinkReviewAsync(
        string databasePath, Guid reservationId, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var journal = new UserManager6CreateJournal(databasePath);
        var scope = journal.ReadProfileLinkReviewScope(reservationId);
        var evidence = await ReadBoundAsync(databasePath, scope.Intent.Creation.RouterId, timeout,
            (session, token) => session.ReadUm6ProfileLinkReviewAsync(scope, timeout, token),
            cancellationToken, requiredPin: scope.Intent.Creation.LeafSha256).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (journal.ReadProfileLinkReviewScope(reservationId) != scope)
            throw new InvalidOperationException("Local profile link scope changed during review.");
        return evidence;
    }

    [SupportedOSPlatform("windows")]
    private static async Task<T> ReadBoundAsync<T>(string databasePath, Guid routerId, TimeSpan? timeout,
        Func<RouterOsSession, CancellationToken, Task<T>> operation, CancellationToken cancellationToken,
        string? requiredPin = null)
    {
        TimeSpan limit = timeout ?? TimeSpan.FromSeconds(15);
        if (limit <= TimeSpan.Zero || limit > TimeSpan.FromMinutes(2))
            throw new ArgumentOutOfRangeException(nameof(timeout));
        cancellationToken.ThrowIfCancellationRequested();
        var target = new RouterTargetStore(databasePath).Read(routerId)
            ?? throw new InvalidOperationException("Router target is not enrolled.");
        if (requiredPin is not null && !string.Equals(requiredPin, target.LeafSha256, StringComparison.Ordinal))
            throw new InvalidOperationException("Prepared creation target no longer matches.");
        cancellationToken.ThrowIfCancellationRequested();
        using var credential = new RouterCredentialStore(databasePath).LoadReadOnly(routerId)
            ?? throw new InvalidOperationException("Router credentials are not configured.");
        cancellationToken.ThrowIfCancellationRequested();
        return await ReadAsync(target.Host, target.CertificateName, credential.UsernameMemory,
            credential.PasswordMemory, target.Port, limit, target.TrustedRootDer, operation,
            cancellationToken, expectedLeafSha256: target.LeafSha256).ConfigureAwait(false);
    }

    private static async Task<T> ReadAsync<T>(string host, string certificateName,
        ReadOnlyMemory<byte> username, ReadOnlyMemory<byte> password, int port,
        TimeSpan? timeout, ReadOnlyMemory<byte> trustedRootDer,
        Func<RouterOsSession, CancellationToken, Task<T>> operation, CancellationToken cancellationToken,
        string? expectedLeafSha256 = null, IProgress<RouterReadPhase>? progress = null)
    {
        TimeSpan limit = timeout ?? TimeSpan.FromSeconds(15);
        if (limit <= TimeSpan.Zero || limit > TimeSpan.FromMinutes(2))
            throw new ArgumentOutOfRangeException(nameof(timeout));
        cancellationToken.ThrowIfCancellationRequested();
        // Hold admission across the complete operation, including reconnect and delay.
        using var admission = AcquireEndpoint(host, port, cancellationToken);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(limit);
        try
        {
            progress?.Report(RouterReadPhase.Connecting);
            for (int attempt = 0; ; attempt++)
            {
                deadline.Token.ThrowIfCancellationRequested();
                // Outside the read-retry catch: TLS, login and initial connection failures
                // are terminal even if they happen while establishing a replacement session.
                using (var session = expectedLeafSha256 is null
                    ? await RouterOsSession.ConnectAsync(host, certificateName,
                        username, password, port, limit, trustedRootDer, deadline.Token).ConfigureAwait(false)
                    : await RouterOsSession.ConnectPinnedAsync(host, certificateName, expectedLeafSha256,
                        username, password, port, limit, trustedRootDer, deadline.Token).ConfigureAwait(false))
                {
                    // Observer callbacks are outside the retry catch and never count as transport errors.
                    progress?.Report(RouterReadPhase.Reading);
                    deadline.Token.ThrowIfCancellationRequested();
                    try
                    {
                        T result = await operation(session, deadline.Token).ConfigureAwait(false);
                        deadline.Token.ThrowIfCancellationRequested();
                        return result;
                    }
                    catch (Exception ex) when (attempt == 0 && !deadline.IsCancellationRequested &&
                        IsTransientReadDisconnect(ex))
                    {
                        // The session also closes itself after a failed read. Leave its scope
                        // before reconnecting. Partial rows are never returned or reused.
                    }
                }
                // Old transport is disposed; endpoint lease and original deadline remain held.
                progress?.Report(RouterReadPhase.Reconnecting);
                await Task.Delay(RetryDelay, deadline.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (deadline.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException("RouterOS read recovery deadline exceeded.", ex);
        }
    }

    // Only explicit end-of-stream or narrowly classified socket disconnects.
    // An arbitrary IOException (including TLS errors) is not a retry signal.
    internal static bool IsTransientReadDisconnect(Exception error)
    {
        if (error is EndOfStreamException) return true;
        SocketException? socket = error switch
        {
            SocketException direct => direct,
            IOException { InnerException: SocketException inner } => inner,
            _ => null
        };
        return socket?.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionAborted
            or SocketError.NetworkReset or SocketError.Shutdown;
    }
}

internal enum RouterOsReadBusyReason { EndpointBusy, CapacityReached }

internal sealed class RouterOsReadBusyException(RouterOsReadBusyReason reason)
    : InvalidOperationException("RouterOS read admission limit reached.")
{
    internal RouterOsReadBusyReason Reason { get; } = reason;
}

// No queued waiters, no unbounded per-router state. A lease covers one complete
// logical read and its possible reconnect. Host aliases are not resolved here.
internal sealed class RouterOsReadAdmission(int capacity)
{
    private readonly int limit = capacity is >= 1 and <= 64 ? capacity :
        throw new ArgumentOutOfRangeException(nameof(capacity));
    private readonly object sync = new();
    private readonly HashSet<(string Host, int Port)> active = [];

    internal IDisposable Acquire(string host, int port, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        var key = (NormalizeHost(host), port);
        lock (sync)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (active.Contains(key))
                throw new RouterOsReadBusyException(RouterOsReadBusyReason.EndpointBusy);
            if (active.Count >= limit)
                throw new RouterOsReadBusyException(RouterOsReadBusyReason.CapacityReached);
            var lease = new Lease(this, key);
            active.Add(key);
            return lease;
        }
    }

    internal static string NormalizeHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host) || host != host.Trim() ||
            Uri.CheckHostName(host) == UriHostNameType.Unknown)
            throw new ArgumentException("A DNS name or IP address is required.", nameof(host));
        if (IPAddress.TryParse(host, out var address))
            return (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).ToString();
        return new IdnMapping().GetAscii(host.TrimEnd('.')).ToLowerInvariant();
    }

    private void Release((string Host, int Port) key)
    {
        lock (sync) active.Remove(key);
    }

    private sealed class Lease(RouterOsReadAdmission owner, (string Host, int Port) key) : IDisposable
    {
        private RouterOsReadAdmission? admission = owner;
        public void Dispose() => Interlocked.Exchange(ref admission, null)?.Release(key);
    }
}
