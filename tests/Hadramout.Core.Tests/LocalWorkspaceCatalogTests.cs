using System.Runtime.Versioning;
using Hadramout.Core;
using Hadramout.Infrastructure;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed partial class DatabaseDurabilityTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SupportedOSPlatform("windows")]
    public void LocalCatalogReturnsActualScopedRows(bool populate)
    {
        using var file = new TestFile();
        using var session = ManagedDatabase.OpenSession(Path.GetDirectoryName(file.Path)!);
        if (populate)
        {
            var site = new Site { Name = "synthetic-site" };
            var router = new Router { SiteId = site.Id, Name = "synthetic-router" };
            var backend = new Backend { RouterId = router.Id, Kind = BackendKind.Hotspot };
            var plan = new Plan { BackendId = backend.Id, Name = "synthetic-plan" };
            var batch = new VoucherBatch { BackendId = backend.Id, PlanId = plan.Id };
            using (var c = DatabaseStore.OpenExisting(session.DatabasePath))
            using (var db = Context(c)) { db.AddRange(site, router, backend, plan, batch); db.SaveChanges(); }
            using var candidate = SecureVoucherGenerator.Generate(new(VoucherLoginMode.UsernameOnly, VoucherAlphabet.Digits, 8));
            Assert.Equal(VoucherNameReservationState.Reserved, new ManagedVoucherNameReservation(session).TryReserve(session.Generation,
                new VoucherNameScope(router.Id, backend.Id, backend.Kind, plan.Id, batch.Id), Guid.NewGuid(), candidate));
        }
        var plans = LocalWorkspaceCatalog.Read(session, session.Generation, false);
        var batches = LocalWorkspaceCatalog.Read(session, session.Generation, true);
        if (!populate) { Assert.Empty(plans); Assert.Empty(batches); return; }
        var planRow = Assert.Single(plans);
        var batchRow = Assert.Single(batches);
        Assert.Equal("synthetic-site", planRow.Site);
        Assert.Equal("synthetic-router", batchRow.Router);
        Assert.Equal("synthetic-plan", batchRow.Plan);
        Assert.Equal("Hotspot", planRow.Backend);
        Assert.Equal(planRow.Backend, batchRow.Backend);
        Assert.Empty(planRow.Batch);
        Assert.NotEmpty(batchRow.Batch);
        Assert.Equal(1L, planRow.Count);
        Assert.Equal(1L, batchRow.Count);
    }

    [Theory]
    [InlineData("stale")]
    [InlineData("busy")]
    [InlineData("disposed")]
    [SupportedOSPlatform("windows")]
    public void LocalCatalogRejectsUnavailableManagedSession(string scenario)
    {
        using var file = new TestFile();
        using var session = ManagedDatabase.OpenSession(Path.GetDirectoryName(file.Path)!);
        var generation = session.Generation;
        if (scenario == "disposed")
        {
            session.Dispose();
            Assert.Throws<ObjectDisposedException>(() => { LocalWorkspaceCatalog.Read(session, generation, true); });
        }
        else if (scenario == "busy")
        {
            using var gate = session.AcquireQualificationOperation(generation);
            Assert.Throws<InvalidOperationException>(() => { LocalWorkspaceCatalog.Read(session, generation, false); });
        }
        else
            Assert.Throws<InvalidOperationException>(() => { LocalWorkspaceCatalog.Read(session, Guid.NewGuid(), true); });
    }
}
