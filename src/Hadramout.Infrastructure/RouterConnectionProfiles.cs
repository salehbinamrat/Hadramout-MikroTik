using System.Runtime.Versioning;
using Microsoft.Data.Sqlite;
using Hadramout.Core;

namespace Hadramout.Infrastructure;

// Safe list projection only: no password, username, certificate bytes or raw credential envelope.
public sealed record SavedRouterProfile(Guid RouterId, string SiteName, string RouterName,
    string Host, int Port, bool HasStoredCredentials)
{
    public string DisplayName => $"{SiteName} / {RouterName} — {Host}:{Port}" +
        (HasStoredCredentials ? "" : " (لا توجد بيانات اعتماد)");
}

// Local enrollment slice. No network contact, automatic trust enrollment,
// replacement or rotation. A saved record does not prove reachability or authorization.
[SupportedOSPlatform("windows")]
public static class RouterConnectionProfiles
{
    public static Guid SaveNew(ManagedDatabaseSession session, Guid expectedGeneration,
        string siteName, string routerName, string host, int port, string certificateName,
        string leafSha256, ReadOnlySpan<byte> trustedRootDer, ReadOnlySpan<byte> username,
        ReadOnlySpan<byte> password)
    {
        ArgumentNullException.ThrowIfNull(session);
        ValidateName(siteName, nameof(siteName));
        ValidateName(routerName, nameof(routerName));
        Guid routerId = Guid.NewGuid();
        var target = RouterTargetStore.Validate(routerId, host, port, certificateName,
            leafSha256, trustedRootDer);
        if (target.LeafSha256.All(c => c == '0'))
            throw new ArgumentException("A nonzero independently verified fingerprint is required.", nameof(leafSha256));
        RouterCredentialStore.ValidateInput(routerId, username, password);

        using var gate = session.AcquireQualificationOperation(expectedGeneration);
        using var connection = DatabaseStore.OpenExisting(session.DatabasePath);
        using var tx = connection.BeginTransaction(deferred: false);
        InsertNewRouter(connection, tx, siteName, routerName, routerId);
        RouterTargetStore.Insert(connection, tx, target);
        RouterCredentialStore.WriteCredentials(connection, tx, routerId, username, password);
        tx.Commit();
        return routerId;
    }

    // Local-only enrollment. Ordinary API transport is not TLS; encryption
    // here protects the saved credential on disk, not its later transmission.
    public static Guid SaveNewOrdinary(ManagedDatabaseSession session, Guid expectedGeneration,
        string siteName, string routerName, string host, int port,
        ReadOnlySpan<byte> username, ReadOnlySpan<byte> password)
    {
        ArgumentNullException.ThrowIfNull(session);
        ValidateName(siteName, nameof(siteName));
        ValidateName(routerName, nameof(routerName));
        Guid routerId = Guid.NewGuid();
        var target = OrdinaryApiTargetContract.Create(routerId, host, port);
        RouterCredentialStore.ValidateInput(routerId, username, password);

        using var gate = session.AcquireQualificationOperation(expectedGeneration);
        using var connection = DatabaseStore.OpenExisting(session.DatabasePath);
        using var tx = connection.BeginTransaction(deferred: false);
        InsertNewRouter(connection, tx, siteName, routerName, routerId);
        if (!OrdinaryApiTargetStore.Enroll(connection, tx, target))
            throw new InvalidOperationException("A new ordinary API target is required.");
        RouterCredentialStore.WriteCredentials(connection, tx, routerId, username, password);
        OrdinaryApiCredentialBinding.Record(connection, tx, target);
        if (!OrdinaryApiCredentialBinding.HasBinding(connection, tx, target))
            throw new InvalidOperationException("Ordinary API credentials did not bind to the target.");
        tx.Commit();
        return routerId;
    }

    private static void InsertNewRouter(SqliteConnection connection, SqliteTransaction tx,
        string siteName, string routerName, Guid routerId)
    {
        // Reuse only an exact existing site name; never replace a router or its trust.
        Guid siteId;
        using (var find = connection.CreateCommand())
        {
            find.Transaction = tx;
            find.CommandText = "SELECT Id FROM sites WHERE Name=$name COLLATE BINARY;";
            find.Parameters.AddWithValue("$name", siteName);
            object? found = find.ExecuteScalar();
            if (found is string existing)
                siteId = Guid.Parse(existing);
            else if (found is null)
            {
                siteId = Guid.NewGuid();
                using var addSite = connection.CreateCommand();
                addSite.Transaction = tx;
                addSite.CommandText = "INSERT INTO sites(Id,Name) VALUES($id,$name);";
                addSite.Parameters.AddWithValue("$id", siteId);
                addSite.Parameters.AddWithValue("$name", siteName);
                if (addSite.ExecuteNonQuery() != 1)
                    throw new InvalidOperationException("The new site was not saved.");
            }
            else throw new InvalidDataException("Invalid stored site identity.");
        }
        using (var addRouter = connection.CreateCommand())
        {
            addRouter.Transaction = tx;
            addRouter.CommandText = "INSERT INTO routers(Id,SiteId,Name) VALUES($id,$site,$name);";
            addRouter.Parameters.AddWithValue("$id", routerId);
            addRouter.Parameters.AddWithValue("$site", siteId);
            addRouter.Parameters.AddWithValue("$name", routerName);
            if (addRouter.ExecuteNonQuery() != 1)
                throw new InvalidOperationException("The new router was not saved.");
        }
    }

    // Explicit read-only check with independently provisioned stored trust. Hold the
    // managed generation gate and plaintext lease through every awaited read/retry.
    public static async Task<RouterConnectionResult> CheckSavedAsync(ManagedDatabaseSession session,
        Guid expectedGeneration, Guid routerId, CancellationToken cancellationToken = default,
        IProgress<RouterReadPhase>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        cancellationToken.ThrowIfCancellationRequested();
        using var gate = session.AcquireQualificationOperation(expectedGeneration);
        var target = new RouterTargetStore(session.DatabasePath).Read(routerId)
            ?? throw new InvalidOperationException("Router target is not enrolled.");
        using var credential = new RouterCredentialStore(session.DatabasePath).LoadReadOnly(routerId)
            ?? throw new InvalidOperationException("Router credentials are not configured.");
        return await RouterConnectionCheck.CheckAsync(target.Host, target.Port, target.CertificateName,
            target.LeafSha256, target.TrustedRootDer, credential.UsernameMemory, credential.PasswordMemory,
            cancellationToken, progress).ConfigureAwait(false);
    }


    // Scope is the explicitly selected saved row, not a new lookup that can
    // silently substitute another endpoint. The existing managed read rechecks
    // the exact enrollment and credential binding before and after transport.
    public static Task<RouterConnectionResult> CheckSavedOrdinaryAsync(ManagedDatabaseSession session,
        Guid expectedGeneration, Guid routerId, string expectedHost, int expectedPort,
        CancellationToken cancellationToken = default, IProgress<RouterReadPhase>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        cancellationToken.ThrowIfCancellationRequested();
        var expected = OrdinaryApiTargetContract.Create(routerId, expectedHost, expectedPort);
        return new ManagedOrdinaryApiConnection(session).CheckSavedAsync(expectedGeneration, expected,
            cancellationToken, progress);
    }

    // These results describe completed reads, not active sessions, service availability,
    // license state, global account totals or permission to modify a router.
    public static Task<RouterOsInventory> DiscoverSavedAsync(ManagedDatabaseSession session,
        Guid expectedGeneration, Guid routerId, CancellationToken cancellationToken = default,
        IProgress<RouterReadPhase>? progress = null) =>
        ReadSavedAsync<RouterOsInventory>(session, expectedGeneration, routerId,
            (target, credential, token) => RouterOsReadRecovery.DiscoverPinnedAsync(target, credential, token, progress),
            cancellationToken);

    public static Task<RouterOsResourceObservation> ReadSavedResourcesAsync(ManagedDatabaseSession session,
        Guid expectedGeneration, Guid routerId, CancellationToken cancellationToken = default,
        IProgress<RouterReadPhase>? progress = null) =>
        ReadSavedAsync<RouterOsResourceObservation>(session, expectedGeneration, routerId,
            (target, credential, token) => RouterOsReadRecovery.ReadResourcesPinnedAsync(target, credential, token, progress),
            cancellationToken);

    public static Task<RouterOsSessionCount> ReadSavedSessionCountAsync(ManagedDatabaseSession session,
        Guid expectedGeneration, Guid routerId, BackendKind backend, CancellationToken cancellationToken = default,
        IProgress<RouterReadPhase>? progress = null)
    {
        if (backend is not (BackendKind.Hotspot or BackendKind.Pppoe))
            throw new ArgumentOutOfRangeException(nameof(backend));
        return ReadSavedAsync(session, expectedGeneration, routerId,
            (target, credential, token) => RouterOsReadRecovery.ReadSessionCountPinnedAsync(backend, target, credential, token, progress),
            cancellationToken);
    }

    public static Task<RouterOsServiceProbe> ProbeSavedServiceAsync(ManagedDatabaseSession session,
        Guid expectedGeneration, Guid routerId, BackendKind backend, CancellationToken cancellationToken = default,
        IProgress<RouterReadPhase>? progress = null)
    {
        if (!Enum.IsDefined(backend)) throw new ArgumentOutOfRangeException(nameof(backend));
        return ReadSavedAsync(session, expectedGeneration, routerId,
            (target, credential, token) => RouterOsReadRecovery.ProbePinnedAsync(backend, target, credential, token, progress),
            cancellationToken);
    }

    private static async Task<T> ReadSavedAsync<T>(ManagedDatabaseSession session, Guid expectedGeneration,
        Guid routerId, Func<RouterTarget, RouterCredentialLease, CancellationToken, Task<T>> read,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        cancellationToken.ThrowIfCancellationRequested();
        using var gate = session.AcquireQualificationOperation(expectedGeneration);
        var target = new RouterTargetStore(session.DatabasePath).Read(routerId)
            ?? throw new InvalidOperationException("Router target is not enrolled.");
        if (target.LeafSha256.All(c => c == '0'))
            throw new InvalidOperationException("Stored target requires a nonzero independently verified pin.");
        using var credential = new RouterCredentialStore(session.DatabasePath).LoadReadOnly(routerId)
            ?? throw new InvalidOperationException("Router credentials are not configured.");
        cancellationToken.ThrowIfCancellationRequested();
        T result = await read(target, credential, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    public static IReadOnlyList<SavedRouterProfile> List(ManagedDatabaseSession session,
        Guid expectedGeneration) => ListProfiles(session, expectedGeneration, ordinary: false);

    public static IReadOnlyList<SavedRouterProfile> ListOrdinary(ManagedDatabaseSession session,
        Guid expectedGeneration) => ListProfiles(session, expectedGeneration, ordinary: true);

    private static IReadOnlyList<SavedRouterProfile> ListProfiles(ManagedDatabaseSession session,
        Guid expectedGeneration, bool ordinary)
    {
        ArgumentNullException.ThrowIfNull(session);
        using var gate = session.AcquireQualificationOperation(expectedGeneration);
        using var connection = DatabaseBackup.OpenRaw(session.DatabasePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(connection);
        using var cmd = connection.CreateCommand();
        // Both table names are fixed here; no UI or external input is used in SQL.
        string table = ordinary ? "ordinary_api_targets" : "router_targets";
        cmd.CommandText = $"""
            SELECT r.Id,s.Name,r.Name,t.Host,t.Port,
                EXISTS(SELECT 1 FROM router_credentials c WHERE c.RouterId=r.Id)
            FROM routers r
            JOIN sites s ON s.Id=r.SiteId
            JOIN {table} t ON t.RouterId=r.Id
            ORDER BY s.Name COLLATE BINARY,r.Name COLLATE BINARY,r.Id COLLATE BINARY
            LIMIT 1001;
            """;
        using var reader = cmd.ExecuteReader();
        var result = new List<SavedRouterProfile>();
        while (reader.Read())
        {
            if (result.Count == 1000)
                throw new InvalidOperationException("Saved router list exceeds this qualification UI limit.");
            result.Add(new SavedRouterProfile(reader.GetGuid(0), reader.GetString(1),
                reader.GetString(2), reader.GetString(3), reader.GetInt32(4), reader.GetInt64(5) == 1));
        }
        return result.AsReadOnly();
    }

    private static void ValidateName(string name, string parameter)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 128 || name != name.Trim() ||
            name.Any(char.IsControl))
            throw new ArgumentException("A canonical site or router name is required.", parameter);
    }
}
