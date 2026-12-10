using System.Runtime.Versioning;
using Hadramout.Core;
using Hadramout.Infrastructure;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed partial class DatabaseDurabilityTests
{
    [Theory]
    [InlineData(VoucherLoginMode.UsernameOnly, 1_000)]
    [InlineData(VoucherLoginMode.Different, 1_000)]
    [InlineData(VoucherLoginMode.UsernameOnly, 10_000)]
    [InlineData(VoucherLoginMode.Different, 10_000)]
    [SupportedOSPlatform("windows")]
    public void LocalHotspotBatchAccumulatesThroughBoundedOperations(VoucherLoginMode mode, int total)
    {
        using var file = new TestFile();
        using var session = ManagedDatabase.OpenSession(Path.GetDirectoryName(file.Path)!);
        var (router, _) = SeedLocalAdminRouters(session);
        var generation = session.Generation;
        var kind = BackendKind.Hotspot;
        var plan = LocalWorkspaceAdministration.CreatePlan(session, generation, router, kind, "scale-plan");
        var row = Assert.Single(LocalWorkspaceCatalog.Read(session, generation, false));
        var batch = LocalWorkspaceAdministration.CreateEmptyBatch(session, generation, router, row.BackendId, plan);
        bool protectedMode = mode == VoucherLoginMode.Different;
        if (protectedMode)
            EnrollIntentTarget(session.DatabasePath, router);

        const int perOperation = 100;
        for (int committed = 0; committed < total; committed += perOperation)
        {
            int prepared = protectedMode
                ? PrepareProtectedTestBatch(session, row, kind, batch,
                    new(mode, VoucherAlphabet.Digits, 12, VoucherAlphabet.UppercaseAlphanumeric, 14), perOperation)
                : LocalVoucherBatchPreparation.PrepareNames(session, generation, router, row.BackendId, kind,
                    plan, batch, perOperation, VoucherAlphabet.Digits, 12);
            Assert.Equal(perOperation, prepared);
            Assert.Equal((long)(committed + perOperation), LocalWorkspaceInventory.Read(session, generation).ReservedNames);
        }

        using var c = DatabaseStore.OpenExisting(session.DatabasePath);
        using var db = Context(c);
        var reservations = db.Reservations.ToArray();
        Assert.Equal(total, reservations.Length);
        Assert.All(reservations, x => Assert.Equal(batch, x.BatchId));
        Assert.Equal(total, reservations.Select(x => x.Username).Distinct(StringComparer.Ordinal).Count());
        long protectedCount = protectedMode ? total : 0;
        Assert.Equal(protectedCount, Scalar(c, "SELECT count(*) FROM hotspot_create_intents;"));
        Assert.Equal(protectedCount, Scalar(c, "SELECT count(*) FROM hotspot_voucher_credentials;"));
        Assert.Equal(0L, Scalar(c, "SELECT count(*) FROM hotspot_create_claims;"));
    }
}
