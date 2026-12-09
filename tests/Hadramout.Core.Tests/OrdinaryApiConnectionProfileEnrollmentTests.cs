using System.Runtime.Versioning;
using Hadramout.Infrastructure;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed partial class DatabaseDurabilityTests
{
    [Theory]
    [InlineData("duplicate-endpoint")]
    [InlineData("public-address")]
    [InlineData("target-ignored")]
    [InlineData("binding-ignored")]
    [InlineData("success")]
    [SupportedOSPlatform("windows")]
    public void NewOrdinaryProfileSavesExactLocalBindingOrLeavesNoNewRows(string scenario)
    {
        using var file = new TestFile();
        using var session = ManagedDatabase.OpenSession(Path.GetDirectoryName(file.Path)!);
        var path = session.DatabasePath;
        Guid prior = Guid.Empty;
        if (scenario == "duplicate-endpoint")
            prior = RouterConnectionProfiles.SaveNewOrdinary(session, session.Generation,
                "prior", "prior", "192.168.77.250", 8728, "fixture"u8, "synthetic"u8);
        string? table = scenario switch
        {
            "target-ignored" => "ordinary_api_targets",
            "binding-ignored" => "ordinary_api_credential_bindings",
            _ => null
        };
        if (table is not null)
        {
            using var connection = DatabaseStore.OpenExisting(path);
            Execute(connection, $"CREATE TRIGGER ignore_ordinary_profile BEFORE INSERT ON {table} BEGIN SELECT RAISE(IGNORE); END;");
        }

        bool successful = scenario == "success";
        Guid Save() => RouterConnectionProfiles.SaveNewOrdinary(session, session.Generation,
            "lab-site", "lab-router", scenario == "public-address" ? "203.0.113.1" : "192.168.77.250",
            8728, "fixture"u8, "synthetic"u8);
        if (successful)
        {
            Guid id = Save();
            var target = new OrdinaryApiTargetStore(path).Read(id);
            Assert.NotNull(target);
            Assert.Equal("192.168.77.250", target.Host);
            Assert.Equal(8728, target.Port);
            Assert.True(new ManagedOrdinaryApiCredentials(session).HasBinding(session.Generation, target));
            using var connection = DatabaseStore.OpenExisting(path);
            using var tx = connection.BeginTransaction(deferred: true);
            var bound = OrdinaryApiCredentialBinding.OpenBound(connection, tx, target);
            Assert.True(bound.HasValue);
            using var credential = bound.GetValueOrDefault().Lease;
            Assert.True(credential.UsernameMemory.Span.SequenceEqual("fixture"u8));
            Assert.True(credential.PasswordMemory.Span.SequenceEqual("synthetic"u8));
        }
        else if (scenario == "public-address")
            Assert.Throws<ArgumentException>(() => { Save(); });
        else
            Assert.Throws<InvalidOperationException>(() => { Save(); });

        if (prior != Guid.Empty)
        {
            var target = new OrdinaryApiTargetStore(path).Read(prior);
            Assert.NotNull(target);
            Assert.True(new ManagedOrdinaryApiCredentials(session).HasBinding(session.Generation, target));
        }
        using var conn = DatabaseStore.OpenExisting(path);
        long expected = successful || prior != Guid.Empty ? 1L : 0L;
        var ordinary = RouterConnectionProfiles.ListOrdinary(session, session.Generation);
        Assert.Empty(RouterConnectionProfiles.List(session, session.Generation));
        Assert.Equal(expected, (long)ordinary.Count);
        if (expected == 1)
        {
            var item = Assert.Single(ordinary);
            Assert.Equal("192.168.77.250", item.Host);
            Assert.Equal(8728, item.Port);
            Assert.True(item.HasStoredCredentials);
        }
        Assert.Equal(expected, Scalar(conn, "SELECT count(*) FROM sites;"));
        Assert.Equal(expected, Scalar(conn, "SELECT count(*) FROM routers;"));
        Assert.Equal(expected, Scalar(conn, "SELECT count(*) FROM ordinary_api_targets;"));
        Assert.Equal(expected, Scalar(conn, "SELECT count(*) FROM router_credentials;"));
        Assert.Equal(expected, Scalar(conn, "SELECT count(*) FROM ordinary_api_credential_bindings;"));
        Assert.Equal(0L, Scalar(conn, "SELECT count(*) FROM router_targets;"));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("cancelled")]
    [InlineData("endpoint-mismatch")]
    [InlineData("port-mismatch")]
    [SupportedOSPlatform("windows")]
    public async Task SavedOrdinaryCheckRejectsInvalidSelectionBeforeTransport(string scenario)
    {
        using var file = new TestFile();
        using var session = ManagedDatabase.OpenSession(Path.GetDirectoryName(file.Path)!);
        using var cancellation = new CancellationTokenSource();
        var id = scenario is "endpoint-mismatch" or "port-mismatch"
            ? RouterConnectionProfiles.SaveNewOrdinary(session, session.Generation,
                "lab-site", "lab-router", "192.168.77.250", 8728, "fixture"u8, "synthetic"u8)
            : Guid.NewGuid();
        if (scenario == "cancelled") cancellation.Cancel();

        Task CheckAsync() => RouterConnectionProfiles.CheckSavedOrdinaryAsync(session, session.Generation, id,
            scenario == "endpoint-mismatch" ? "192.168.77.251" : "192.168.77.250",
            scenario == "port-mismatch" ? 8729 : 8728, cancellation.Token);

        if (scenario == "cancelled") await Assert.ThrowsAnyAsync<OperationCanceledException>(CheckAsync);
        else await Assert.ThrowsAsync<InvalidOperationException>(CheckAsync);
    }
}
