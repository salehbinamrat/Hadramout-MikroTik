using System.Runtime.Versioning;
using Hadramout.Core;
using Hadramout.Infrastructure;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed partial class DatabaseDurabilityTests
{
    [Theory]
    [InlineData(BackendKind.Hotspot)]
    [InlineData(BackendKind.UserManager6)]
    [InlineData(BackendKind.UserManager7)]
    [SupportedOSPlatform("windows")]
    public void LocalCatalogScopesByServiceAndExactPlanAcrossSameNames(BackendKind kind)
    {
        using var file = new TestFile();
        using var session = ManagedDatabase.OpenSession(Path.GetDirectoryName(file.Path)!);
        var (first, other) = SeedLocalAdminRouters(session);
        var g = session.Generation;
        var unrelatedKind = kind == BackendKind.Hotspot ? BackendKind.UserManager7 : BackendKind.Hotspot;
        var plan = LocalWorkspaceAdministration.CreatePlan(session, g, first, kind, "same-%");
        var otherPlan = LocalWorkspaceAdministration.CreatePlan(session, g, other, kind, "same-%");
        var unrelatedPlan = LocalWorkspaceAdministration.CreatePlan(session, g, first, unrelatedKind, "same-%");
        var plans = LocalWorkspaceCatalog.ReadPage(session, g, false, 0, "%", kind);
        Assert.Equal(2, plans.Rows.Count);
        Assert.All(plans.Rows, row => Assert.Equal(kind.ToString(), row.Backend));
        var all = LocalWorkspaceCatalog.ReadPage(session, g, false, 0, "%").Rows;
        Assert.Equal(3, all.Count);
        foreach (var id in new[] { plan, otherPlan, unrelatedPlan })
        {
            var row = Assert.Single(all, r => r.PlanId == id);
            LocalWorkspaceAdministration.CreateEmptyBatch(session, g, row.RouterId, row.BackendId, row.PlanId);
        }
        var chosen = Assert.Single(plans.Rows, r => r.PlanId == plan);
        var scoped = LocalWorkspaceCatalog.ReadPage(session, g, true, 0, "%", kind, plan);
        var batch = Assert.Single(scoped.Rows);
        Assert.False(scoped.HasNext);
        Assert.Equal(chosen.RouterId, batch.RouterId);
        Assert.Equal(chosen.BackendId, batch.BackendId);
        Assert.Equal(plan, batch.PlanId);
        Assert.Equal(0L, batch.Count);
        Assert.Equal(2, LocalWorkspaceCatalog.ReadPage(session, g, true, 0, "%", kind).Rows.Count);
        Assert.Equal(3, LocalWorkspaceCatalog.ReadPage(session, g, true, 0, "%").Rows.Count);
        Assert.Empty(LocalWorkspaceCatalog.ReadPage(session, g, true, 0, "%", unrelatedKind, plan).Rows);
        Assert.Empty(LocalWorkspaceCatalog.ReadPage(session, g, true, 0, "not-found", kind, plan).Rows);
        Assert.Empty(LocalWorkspaceCatalog.ReadPage(session, g, true, 0, "", null, Guid.NewGuid()).Rows);
        Assert.Empty(LocalWorkspaceCatalog.ReadPage(session, g, true, 1, "", kind, plan).Rows);
        Assert.Equal(0L, LocalWorkspaceInventory.Read(session, g).ReservedNames);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void LocalCatalogRejectsInvalidServiceAndPlanFilters()
    {
        using var file = new TestFile();
        using var session = ManagedDatabase.OpenSession(Path.GetDirectoryName(file.Path)!);
        var g = session.Generation;
        Assert.Throws<ArgumentOutOfRangeException>(() => LocalWorkspaceCatalog.ReadPage(session, g, true, 0, "", (BackendKind)999));
        Assert.Throws<ArgumentException>(() => LocalWorkspaceCatalog.ReadPage(session, g, true, 0, "", null, Guid.Empty));
        Assert.Throws<ArgumentException>(() => LocalWorkspaceCatalog.ReadPage(session, g, false, 0, "", null, Guid.NewGuid()));
        Assert.Throws<InvalidOperationException>(() => LocalWorkspaceCatalog.ReadPage(session, Guid.NewGuid(), true, 0, "", BackendKind.Hotspot, Guid.NewGuid()));
    }
}
