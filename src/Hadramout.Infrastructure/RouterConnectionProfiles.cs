using System.Runtime.Versioning;
using Microsoft.Data.Sqlite;

namespace Hadramout.Infrastructure;

// First local-only enrollment slice. No network contact, automatic trust enrollment,
// replacement or rotation. A saved record does not prove reachability or authorization.
[SupportedOSPlatform("windows")]
internal static class RouterConnectionProfiles
{
    internal static Guid SaveNew(ManagedDatabaseSession session, Guid expectedGeneration,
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
                addSite.ExecuteNonQuery();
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
            addRouter.ExecuteNonQuery();
        }
        RouterTargetStore.Insert(connection, tx, target);
        RouterCredentialStore.WriteCredentials(connection, tx, routerId, username, password);
        tx.Commit();
        return routerId;
    }

    // Explicit read-only check with independently provisioned stored trust. Hold the
    // managed generation gate and plaintext lease through every awaited read/retry.
    internal static async Task<RouterConnectionResult> CheckSavedAsync(ManagedDatabaseSession session,
        Guid expectedGeneration, Guid routerId, CancellationToken cancellationToken = default)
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
            cancellationToken).ConfigureAwait(false);
    }

    private static void ValidateName(string name, string parameter)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 128 || name != name.Trim() ||
            name.Any(char.IsControl))
            throw new ArgumentException("A canonical site or router name is required.", parameter);
    }
}
