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
    public void LocalWorkspaceInventoryCountsOnlyLocalRows(bool populate)
    {
        using var file = new TestFile();
        using var session = ManagedDatabase.OpenSession(Path.GetDirectoryName(file.Path)!);
        if (populate)
        {
            var site = new Site { Name = "synthetic-site" };
            var router = new Router { SiteId = site.Id, Name = "synthetic-router" };
            var other = new Router { SiteId = site.Id, Name = "another-router" };
            var backend = new Backend { RouterId = router.Id, Kind = BackendKind.Hotspot };
            var plan = new Plan { BackendId = backend.Id, Name = "synthetic-plan" };
            var batch = new VoucherBatch { BackendId = backend.Id, PlanId = plan.Id };
            var otherBatch = new VoucherBatch { BackendId = backend.Id, PlanId = plan.Id };
            using (var connection = DatabaseStore.OpenExisting(session.DatabasePath))
            using (var db = Context(connection))
            {
                db.AddRange(site, router, other, backend, plan, batch, otherBatch);
                db.SaveChanges();
            }
            using var candidate = SecureVoucherGenerator.Generate(new(
                VoucherLoginMode.UsernameOnly, VoucherAlphabet.Digits, 8));
            Assert.Equal(VoucherNameReservationState.Reserved,
                new ManagedVoucherNameReservation(session).TryReserve(session.Generation,
                    new VoucherNameScope(router.Id, backend.Id, backend.Kind, plan.Id, batch.Id),
                    Guid.NewGuid(), candidate));
        }
        var before = DateTimeOffset.UtcNow;
        var result = LocalWorkspaceInventory.Read(session, session.Generation);
        Assert.Equal(populate ? 1L : 0L, result.Sites);
        Assert.Equal(populate ? 2L : 0L, result.Routers);
        Assert.Equal(populate ? 1L : 0L, result.Backends);
        Assert.Equal(populate ? 1L : 0L, result.Plans);
        Assert.Equal(populate ? 2L : 0L, result.Batches);
        Assert.Equal(populate ? 1L : 0L, result.ReservedNames);
        Assert.InRange(result.ObservedAtUtc, before, DateTimeOffset.UtcNow);
        var again = LocalWorkspaceInventory.Read(session, session.Generation);
        Assert.Equal(result with { ObservedAtUtc = again.ObservedAtUtc }, again);
    }

    [Theory]
    [InlineData("stale")]
    [InlineData("busy")]
    [InlineData("disposed")]
    [SupportedOSPlatform("windows")]
    public void LocalWorkspaceInventoryHonorsManagedGenerationAndLifetime(string scenario)
    {
        using var file = new TestFile();
        using var session = ManagedDatabase.OpenSession(Path.GetDirectoryName(file.Path)!);
        var generation = session.Generation;
        if (scenario == "disposed")
        {
            session.Dispose();
            Assert.Throws<ObjectDisposedException>(() => { LocalWorkspaceInventory.Read(session, generation); });
        }
        else if (scenario == "busy")
        {
            using var gate = session.AcquireQualificationOperation(generation);
            Assert.Throws<InvalidOperationException>(() => { LocalWorkspaceInventory.Read(session, generation); });
        }
        else
            Assert.Throws<InvalidOperationException>(() => { LocalWorkspaceInventory.Read(session, Guid.NewGuid()); });
    }
}
