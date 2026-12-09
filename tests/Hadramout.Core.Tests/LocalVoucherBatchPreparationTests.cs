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
    public void LocalNameBatchPreparationReservesOnlyExactLocalBatch(BackendKind kind)
    {
        using var file = new TestFile();
        using var session = ManagedDatabase.OpenSession(Path.GetDirectoryName(file.Path)!);
        var (first, other) = SeedLocalAdminRouters(session);
        Guid generation = session.Generation;
        var plan = LocalWorkspaceAdministration.CreatePlan(session, generation, first, kind, "batch-plan");
        var row = Assert.Single(LocalWorkspaceCatalog.Read(session, generation, false));
        var batch = LocalWorkspaceAdministration.CreateEmptyBatch(session, generation, first, row.BackendId, plan);
        var untouched = LocalWorkspaceAdministration.CreateEmptyBatch(session, generation, first, row.BackendId, plan);
        Assert.Equal(12, LocalVoucherBatchPreparation.PrepareNames(session, generation, first, row.BackendId, kind,
            plan, batch, 12, VoucherAlphabet.Digits, 12));
        Assert.Equal(3, LocalVoucherBatchPreparation.PrepareNames(session, generation, first, row.BackendId, kind,
            plan, batch, 3, VoucherAlphabet.UppercaseAlphanumeric, 12));
        var batches = LocalWorkspaceCatalog.Read(session, generation, true);
        Assert.Equal(15L, Assert.Single(batches, x => Guid.Parse(x.Batch) == batch).Count);
        Assert.Equal(0L, Assert.Single(batches, x => Guid.Parse(x.Batch) == untouched).Count);
        using (var c = DatabaseStore.OpenExisting(session.DatabasePath))
        using (var db = Context(c))
        {
            var names = db.Reservations.ToArray();
            Assert.Equal(15, names.Length);
            Assert.Equal(15, names.Select(x => x.Username).Distinct(StringComparer.Ordinal).Count());
            Assert.All(names, x => { Assert.Equal(batch, x.BatchId); Assert.Equal(12, x.Username.Length); });
        }
        Assert.Throws<InvalidOperationException>(() => LocalVoucherBatchPreparation.PrepareNames(session, generation,
            other, row.BackendId, kind, plan, batch, 1, VoucherAlphabet.Digits, 12));
        Assert.Equal(15L, LocalWorkspaceInventory.Read(session, generation).ReservedNames);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void LocalNameBatchPreparationRollsBackAllNamesOnSuppressedLaterInsert()
    {
        using var file = new TestFile();
        using var session = ManagedDatabase.OpenSession(Path.GetDirectoryName(file.Path)!);
        var (first, _) = SeedLocalAdminRouters(session);
        Guid generation = session.Generation;
        var plan = LocalWorkspaceAdministration.CreatePlan(session, generation, first, BackendKind.Hotspot, "batch-plan");
        var row = Assert.Single(LocalWorkspaceCatalog.Read(session, generation, false));
        var batch = LocalWorkspaceAdministration.CreateEmptyBatch(session, generation, first, row.BackendId, plan);
        using (var c = DatabaseStore.OpenExisting(session.DatabasePath))
            Execute(c, """
                CREATE TRIGGER synthetic_second_name_ignore BEFORE INSERT ON voucher_reservations
                WHEN (SELECT COUNT(*) FROM voucher_reservations) >= 1
                BEGIN SELECT RAISE(IGNORE); END;
                """);
        Assert.Throws<InvalidOperationException>(() => LocalVoucherBatchPreparation.PrepareNames(session, generation,
            first, row.BackendId, BackendKind.Hotspot, plan, batch, 3, VoucherAlphabet.Digits, 12));
        Assert.Equal(0L, LocalWorkspaceInventory.Read(session, generation).ReservedNames);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void LocalNameBatchPreparationRejectsInvalidCountKindAndCancelledRequests()
    {
        using var file = new TestFile();
        using var session = ManagedDatabase.OpenSession(Path.GetDirectoryName(file.Path)!);
        var (first, _) = SeedLocalAdminRouters(session);
        Guid generation = session.Generation;
        var plan = LocalWorkspaceAdministration.CreatePlan(session, generation, first, BackendKind.Hotspot, "batch-plan");
        var row = Assert.Single(LocalWorkspaceCatalog.Read(session, generation, false));
        var batch = LocalWorkspaceAdministration.CreateEmptyBatch(session, generation, first, row.BackendId, plan);
        Assert.Throws<ArgumentOutOfRangeException>(() => LocalVoucherBatchPreparation.PrepareNames(session, generation,
            first, row.BackendId, BackendKind.Hotspot, plan, batch, 101, VoucherAlphabet.Digits, 12));
        Assert.Throws<ArgumentException>(() => LocalVoucherBatchPreparation.PrepareNames(session, generation,
            first, row.BackendId, BackendKind.Pppoe, plan, batch, 1, VoucherAlphabet.Digits, 12));
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => LocalVoucherBatchPreparation.PrepareNames(session, generation,
            first, row.BackendId, BackendKind.Hotspot, plan, batch, 1, VoucherAlphabet.Digits, 12, cancel.Token));
        Assert.Equal(0L, LocalWorkspaceInventory.Read(session, generation).ReservedNames);
    }
}
