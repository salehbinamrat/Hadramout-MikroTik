using System.Runtime.Versioning;
using Hadramout.Core;
using Hadramout.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed partial class DatabaseDurabilityTests
{
    [Theory]
    [InlineData("reserve")]
    [InlineData("collision")]
    [InlineData("other-batch-collision")]
    [InlineData("other-backend")]
    [InlineData("other-router")]
    [InlineData("repeat-id")]
    [InlineData("wrong-router")]
    [InlineData("wrong-backend")]
    [InlineData("wrong-kind")]
    [InlineData("wrong-plan")]
    [InlineData("wrong-batch")]
    [InlineData("wrong-generation")]
    [InlineData("busy")]
    [InlineData("disposed")]
    [InlineData("cancelled")]
    [InlineData("empty-id")]
    [InlineData("password-mode")]
    [InlineData("disposed-candidate")]
    [InlineData("insert-failure")]
    [InlineData("insert-suppressed")]
    [SupportedOSPlatform("windows")]
    public void GeneratedNameReservationIsScopedAtomicAndNeverOverwrites(string scenario)
    {
        using var file = new TestFile();
        using var session = ManagedDatabase.OpenSession(Path.GetDirectoryName(file.Path)!);
        var path = session.DatabasePath;
        var generation = session.Generation;
        var site = new Site { Name = "voucher-test" };
        var router = new Router { SiteId = site.Id, Name = "first" };
        var otherRouter = new Router { SiteId = site.Id, Name = "second" };
        var backend = new Backend { RouterId = router.Id, Kind = BackendKind.Hotspot };
        var otherBackend = new Backend { RouterId = router.Id, Kind = BackendKind.UserManager6 };
        var remoteBackend = new Backend { RouterId = otherRouter.Id, Kind = BackendKind.Hotspot };
        var plan = new Plan { BackendId = backend.Id, Name = "first-plan" };
        var otherPlan = new Plan { BackendId = otherBackend.Id, Name = "second-plan" };
        var remotePlan = new Plan { BackendId = remoteBackend.Id, Name = "third-plan" };
        var batch = new VoucherBatch { BackendId = backend.Id, PlanId = plan.Id };
        var sameBackendBatch = new VoucherBatch { BackendId = backend.Id, PlanId = plan.Id };
        var otherBatch = new VoucherBatch { BackendId = otherBackend.Id, PlanId = otherPlan.Id };
        var remoteBatch = new VoucherBatch { BackendId = remoteBackend.Id, PlanId = remotePlan.Id };

        using (var c = DatabaseStore.OpenExisting(path))
        using (var db = Context(c))
        {
            db.AddRange(site, router, otherRouter, backend, otherBackend, remoteBackend,
                plan, otherPlan, remotePlan, batch, sameBackendBatch, otherBatch, remoteBatch);
            db.SaveChanges();
        }

        var scope = new VoucherNameScope(router.Id, backend.Id, backend.Kind, plan.Id, batch.Id);
        var service = new ManagedVoucherNameReservation(session);
        var id = Guid.NewGuid();
        using var candidate = SecureVoucherGenerator.Generate(new(
            scenario == "password-mode" ? VoucherLoginMode.Identical : VoucherLoginMode.UsernameOnly,
            VoucherAlphabet.Digits, 8));
        using var cancel = new CancellationTokenSource();
        bool seeded = scenario is "collision" or "other-batch-collision" or "other-backend" or "other-router" or "repeat-id";
        if (seeded)
        {
            var first = service.TryReserve(generation, scope, id, candidate);
            Assert.Equal(VoucherNameReservationState.Reserved, first);
        }
        var requestedId = scenario == "repeat-id" ? id : Guid.NewGuid();
        switch (scenario)
        {
            case "other-batch-collision": scope = scope with { BatchId = sameBackendBatch.Id }; break;
            case "other-backend": scope = new(router.Id, otherBackend.Id, otherBackend.Kind, otherPlan.Id, otherBatch.Id); break;
            case "other-router": scope = new(otherRouter.Id, remoteBackend.Id, remoteBackend.Kind, remotePlan.Id, remoteBatch.Id); break;
            case "wrong-router": scope = scope with { RouterId = otherRouter.Id }; break;
            case "wrong-backend": scope = scope with { BackendId = otherBackend.Id }; break;
            case "wrong-kind": scope = scope with { Kind = BackendKind.Pppoe }; break;
            case "wrong-plan": scope = scope with { PlanId = otherPlan.Id }; break;
            case "wrong-batch": scope = scope with { BatchId = otherBatch.Id }; break;
            case "wrong-generation": generation = Guid.NewGuid(); break;
            case "disposed": session.Dispose(); break;
            case "cancelled": cancel.Cancel(); break;
            case "empty-id": requestedId = Guid.Empty; break;
            case "disposed-candidate": candidate.Dispose(); break;
            case "insert-suppressed":
                using (var c = DatabaseStore.OpenExisting(path))
                    Execute(c, """
                        CREATE TRIGGER synthetic_voucher_insert_ignore BEFORE INSERT ON voucher_reservations
                        BEGIN SELECT RAISE(IGNORE); END;
                        """);
                break;
            case "insert-failure":
                using (var c = DatabaseStore.OpenExisting(path))
                    Execute(c, """
                        CREATE TRIGGER synthetic_voucher_insert_failure BEFORE INSERT ON voucher_reservations
                        BEGIN SELECT RAISE(ABORT,'synthetic reservation failure'); END;
                        """);
                break;
        }
        VoucherNameReservationState Reserve() => service.TryReserve(generation, scope, requestedId, candidate, cancel.Token);
        switch (scenario)
        {
            case "reserve": case "other-backend": case "other-router":
                Assert.Equal(VoucherNameReservationState.Reserved, Reserve()); break;
            case "collision": case "other-batch-collision":
                Assert.Equal(VoucherNameReservationState.NameCollision, Reserve()); break;
            case "repeat-id":
                Assert.Equal(VoucherNameReservationState.ReservationIdAlreadyUsed, Reserve()); break;
            case "wrong-router": case "wrong-backend": case "wrong-kind": case "wrong-plan": case "wrong-batch":
                Assert.Equal(VoucherNameReservationState.ScopeMismatch, Reserve()); break;
            case "wrong-generation": case "insert-suppressed":
                Assert.Throws<InvalidOperationException>(() => { Reserve(); }); break;
            case "busy":
                using (session.AcquireQualificationOperation(generation))
                    Assert.Throws<InvalidOperationException>(() => { Reserve(); });
                break;
            case "disposed": case "disposed-candidate":
                Assert.Throws<ObjectDisposedException>(() => { Reserve(); }); break;
            case "cancelled":
                Assert.ThrowsAny<OperationCanceledException>(() => { Reserve(); }); break;
            case "empty-id": case "password-mode":
                Assert.ThrowsAny<ArgumentException>(() => { Reserve(); }); break;
            case "insert-failure":
                Assert.Throws<SqliteException>(() => { Reserve(); }); break;
        }

        using (var c = DatabaseStore.OpenExisting(path))
        using (var db = Context(c))
        {
            var rows = db.Reservations.AsNoTracking().ToArray();
            int expectedCount = scenario is "other-backend" or "other-router" ? 2 :
                seeded || scenario == "reserve" ? 1 : 0;
            Assert.Equal(expectedCount, rows.Length);
            if (seeded)
            {
                var original = Assert.Single(rows.Where(row => row.Id == id));
                Assert.Equal(batch.Id, original.BatchId);
                Assert.Equal(backend.Id, original.BackendId);
                Assert.Equal(candidate.Username, original.Username);
            }
            if (scenario is "reserve" or "other-backend" or "other-router")
            {
                var inserted = Assert.Single(rows.Where(row => row.Id == requestedId));
                Assert.Equal(scope.BackendId, inserted.BackendId);
                Assert.Equal(scope.BatchId, inserted.BatchId);
                Assert.Equal(candidate.Username, inserted.Username);
            }
        }
        if (scenario != "disposed")
        {
            using var released = session.AcquireQualificationOperation(session.Generation);
        }
    }
}
