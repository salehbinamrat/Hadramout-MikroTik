using System.Runtime.Versioning;
using Hadramout.Core;
using Hadramout.Infrastructure;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed partial class DatabaseDurabilityTests
{
    [Theory]
    [InlineData(BackendKind.Hotspot)]
    [InlineData(BackendKind.UserManager6)]
    [InlineData(BackendKind.UserManager7)]
    [InlineData(BackendKind.Pppoe)]
    [SupportedOSPlatform("windows")]
    public void LocalPlanAdministrationPreservesScopeAndDoesNotDuplicate(BackendKind kind)
    {
        using var file = new TestFile();
        using var session = ManagedDatabase.OpenSession(Path.GetDirectoryName(file.Path)!);
        var (first, other) = SeedLocalAdminRouters(session);
        var generation = session.Generation;
        Guid plan = LocalWorkspaceAdministration.CreatePlan(session, generation, first, kind, "plan-one");
        Assert.Throws<SqliteException>(() => { LocalWorkspaceAdministration.CreatePlan(session, generation, first, kind, "plan-one"); });
        Guid otherPlan = LocalWorkspaceAdministration.CreatePlan(session, generation, other, kind, "plan-one");
        var rows = LocalWorkspaceCatalog.ReadPage(session, generation, false, 0, "plan-one").Rows;
        Assert.Equal(2, rows.Count);
        var row = Assert.Single(rows, x => x.PlanId == plan);
        var otherRow = Assert.Single(rows, x => x.PlanId == otherPlan);
        Assert.Equal(first, row.RouterId);
        Assert.Equal(other, otherRow.RouterId);
        Assert.NotEqual(row.BackendId, otherRow.BackendId);
        Assert.Throws<InvalidOperationException>(() => { LocalWorkspaceAdministration.CreateEmptyBatch(session, generation, other, row.BackendId, plan); });
        if (kind == BackendKind.Pppoe)
        {
            Assert.Throws<InvalidOperationException>(() => { LocalWorkspaceAdministration.CreateEmptyBatch(session, generation, first, row.BackendId, plan); });
            Assert.Empty(LocalWorkspaceCatalog.Read(session, generation, true));
        }
        else
        {
            Guid batch = LocalWorkspaceAdministration.CreateEmptyBatch(session, generation, first, row.BackendId, plan);
            var batchRow = Assert.Single(LocalWorkspaceCatalog.Read(session, generation, true));
            Assert.Equal(batch, Guid.Parse(batchRow.Batch));
            Assert.Equal(plan, batchRow.PlanId);
            Assert.Equal(0L, batchRow.Count);
        }
        Assert.Equal(0L, LocalWorkspaceInventory.Read(session, generation).ReservedNames);
    }

    [Theory]
    [InlineData("plan")]
    [InlineData("backend")]
    [SupportedOSPlatform("windows")]
    public void LocalPlanAdministrationRollsBackSuppressedInserts(string table)
    {
        using var file = new TestFile();
        using var session = ManagedDatabase.OpenSession(Path.GetDirectoryName(file.Path)!);
        var (first, _) = SeedLocalAdminRouters(session);
        using (var c = DatabaseStore.OpenExisting(session.DatabasePath))
            Execute(c, table == "plan"
                ? "CREATE TRIGGER synthetic_plan_ignore BEFORE INSERT ON plans BEGIN SELECT RAISE(IGNORE); END;"
                : "CREATE TRIGGER synthetic_backend_ignore BEFORE INSERT ON backends BEGIN SELECT RAISE(IGNORE); END;");
        Assert.Throws<InvalidOperationException>(() => { LocalWorkspaceAdministration.CreatePlan(session, session.Generation, first, BackendKind.Hotspot, "plan"); });
        var snapshot = LocalWorkspaceInventory.Read(session, session.Generation);
        Assert.Equal(0L, snapshot.Backends);
        Assert.Equal(0L, snapshot.Plans);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void LocalCatalogPaginationAndLiteralSearchDoNotLoseRows()
    {
        using var file = new TestFile();
        using var session = ManagedDatabase.OpenSession(Path.GetDirectoryName(file.Path)!);
        var (first, _) = SeedLocalAdminRouters(session);
        var generation = session.Generation;
        // Search matches site, router and plan names. Use a plan-only prefix
        // that does not also occur in the seeded site ("local-admin").
        var expected = Enumerable.Range(0, 101).Select(i => $"voucher-{i:D3}").ToArray();
        foreach (string name in expected)
            LocalWorkspaceAdministration.CreatePlan(session, generation, first, BackendKind.Hotspot, name);
        LocalWorkspaceAdministration.CreatePlan(session, generation, first, BackendKind.Hotspot, "literal-%");
        var firstPage = LocalWorkspaceCatalog.ReadPage(session, generation, false, 0, "voucher-");
        var secondPage = LocalWorkspaceCatalog.ReadPage(session, generation, false, 1, "voucher-");
        Assert.Equal(100, firstPage.Rows.Count);
        Assert.True(firstPage.HasNext);
        Assert.False(secondPage.HasNext);
        Assert.Equal("voucher-100", Assert.Single(secondPage.Rows).Plan);
        Assert.Equal(expected, firstPage.Rows.Concat(secondPage.Rows).Select(row => row.Plan).ToArray());
        Assert.Equal("literal-%", Assert.Single(LocalWorkspaceCatalog.ReadPage(session, generation, false, 0, "%").Rows).Plan);
        Assert.Empty(LocalWorkspaceCatalog.ReadPage(session, generation, false, 0, "not-found").Rows);

        // The original failure was a legitimate match in another search field.
        // Prove that site and router searches include the extra unrelated plan,
        // without gaps or duplicate rows across the page boundary.
        var allExpected = new[] { "literal-%" }.Concat(expected).ToArray();
        foreach (string filter in new[] { "local-", "first" })
        {
            var a = LocalWorkspaceCatalog.ReadPage(session, generation, false, 0, filter);
            var b = LocalWorkspaceCatalog.ReadPage(session, generation, false, 1, filter);
            Assert.Equal(100, a.Rows.Count);
            Assert.True(a.HasNext);
            Assert.Equal(2, b.Rows.Count);
            Assert.False(b.HasNext);
            Assert.Equal(allExpected, a.Rows.Concat(b.Rows).Select(row => row.Plan).ToArray());
        }
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void LocalPlanAdministrationRejectsMissingRouterInvalidNameAndStaleGeneration()
    {
        using var file = new TestFile();
        using var session = ManagedDatabase.OpenSession(Path.GetDirectoryName(file.Path)!);
        var (first, _) = SeedLocalAdminRouters(session);
        Assert.Throws<InvalidOperationException>(() => { LocalWorkspaceAdministration.CreatePlan(session, session.Generation, Guid.NewGuid(), BackendKind.Hotspot, "plan"); });
        Assert.Throws<ArgumentException>(() => { LocalWorkspaceAdministration.CreatePlan(session, session.Generation, first, BackendKind.Hotspot, " "); });
        Assert.Throws<InvalidOperationException>(() => { LocalWorkspaceAdministration.CreatePlan(session, Guid.NewGuid(), first, BackendKind.Hotspot, "plan"); });
        Assert.Empty(LocalWorkspaceCatalog.Read(session, session.Generation, false));
    }

    private static (Guid First, Guid Other) SeedLocalAdminRouters(ManagedDatabaseSession session)
    {
        var site = new Site { Name = "local-admin" };
        var first = new Router { SiteId = site.Id, Name = "first" };
        var other = new Router { SiteId = site.Id, Name = "other" };
        using (var c = DatabaseStore.OpenExisting(session.DatabasePath))
        using (var db = Context(c))
        {
            db.AddRange(site, first, other);
            db.SaveChanges();
        }
        return (first.Id, other.Id);
    }
}
