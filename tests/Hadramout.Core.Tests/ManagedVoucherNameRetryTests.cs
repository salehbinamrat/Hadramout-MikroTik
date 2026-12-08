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
    [InlineData("success")]
    [InlineData("retry")]
    [InlineData("exhausted")]
    [InlineData("cancel-between")]
    [InlineData("used-id")]
    [InlineData("wrong-scope")]
    [InlineData("database-error")]
    [InlineData("password-mode")]
    [SupportedOSPlatform("windows")]
    public void GeneratedReservationRetriesOnlyConfirmedNameCollisions(string scenario)
    {
        using var file = new TestFile();
        using var session = ManagedDatabase.OpenSession(Path.GetDirectoryName(file.Path)!);
        var path = session.DatabasePath;
        var site = new Site { Name = "voucher-retry-test" };
        var router = new Router { SiteId = site.Id, Name = "router" };
        var backend = new Backend { RouterId = router.Id, Kind = BackendKind.Hotspot };
        var plan = new Plan { BackendId = backend.Id, Name = "plan" };
        var batch = new VoucherBatch { BackendId = backend.Id, PlanId = plan.Id };
        using (var c = DatabaseStore.OpenExisting(path))
        using (var db = Context(c))
        {
            db.AddRange(site, router, backend, plan, batch);
            db.SaveChanges();
        }

        var service = new ManagedVoucherNameReservation(session);
        var scope = new VoucherNameScope(router.Id, backend.Id, backend.Kind, plan.Id, batch.Id);
        var generation = session.Generation;
        var seedId = Guid.NewGuid();
        var options = new VoucherGenerationOptions(VoucherLoginMode.UsernameOnly, VoucherAlphabet.Digits, 8);
        var candidates = Enumerable.Range(0, ManagedVoucherNameReservation.MaximumNameAttempts)
            .Select(i => SecureVoucherGenerator.Generate(options with { UsernameLength = 8 + i }))
            .ToArray();
        try
        {
            int seeds = scenario switch
            {
                "exhausted" => candidates.Length,
                "retry" or "used-id" or "cancel-between" => 1,
                _ => 0
            };
            for (int i = 0; i < seeds; i++)
                Assert.Equal(VoucherNameReservationState.Reserved,
                    service.TryReserve(generation, scope, i == 0 ? seedId : Guid.NewGuid(), candidates[i]));

            if (scenario == "database-error")
            {
                using var c = DatabaseStore.OpenExisting(path);
                Execute(c, """
                    CREATE TRIGGER synthetic_retry_failure BEFORE INSERT ON voucher_reservations
                    BEGIN SELECT RAISE(ABORT,'synthetic reservation failure'); END;
                    """);
            }
            if (scenario == "wrong-scope")
                scope = scope with { BatchId = Guid.NewGuid() };
            if (scenario == "password-mode")
                options = options with { Mode = VoucherLoginMode.Identical };
            var id = scenario == "used-id" ? seedId : Guid.NewGuid();
            int generated = 0;
            using var cancel = new CancellationTokenSource();
            GeneratedVoucher Generate(VoucherGenerationOptions _)
            {
                int index = generated++;
                if (scenario == "cancel-between" && index == 1)
                    cancel.Cancel();
                return candidates[index];
            }

            var expected = scenario switch
            {
                "success" or "retry" => VoucherNameReservationState.Reserved,
                "exhausted" => VoucherNameReservationState.NameCollision,
                "used-id" => VoucherNameReservationState.ReservationIdAlreadyUsed,
                _ => VoucherNameReservationState.ScopeMismatch
            };
            (VoucherNameReservationState State, string? Username) Run() =>
                service.GenerateAndReserve(generation, scope, id, options, Generate, cancel.Token);

            if (scenario == "database-error")
                Assert.Throws<SqliteException>(() => { Run(); });
            else if (scenario == "cancel-between")
                Assert.ThrowsAny<OperationCanceledException>(() => { Run(); });
            else if (scenario == "password-mode")
                Assert.ThrowsAny<ArgumentException>(() => { Run(); });
            else
            {
                var result = Run();
                Assert.Equal(expected, result.State);
                if (expected == VoucherNameReservationState.Reserved)
                    Assert.Equal(candidates[scenario == "retry" ? 1 : 0].Username, result.Username);
                else
                    Assert.Null(result.Username);
            }
            Assert.Equal(scenario switch
            {
                "exhausted" => candidates.Length,
                "retry" or "cancel-between" => 2,
                "password-mode" => 0,
                _ => 1
            }, generated);
            foreach (var candidate in candidates.Take(generated))
                Assert.Throws<ObjectDisposedException>(() => { _ = candidate.Password; });

            using var connection = DatabaseStore.OpenExisting(path);
            using var db = Context(connection);
            var rows = db.Reservations.AsNoTracking().ToArray();
            Assert.Equal(seeds + (expected == VoucherNameReservationState.Reserved ? 1 : 0), rows.Length);
            if (seeds != 0)
                Assert.Equal(candidates[0].Username, Assert.Single(rows, r => r.Id == seedId).Username);
            if (expected == VoucherNameReservationState.Reserved)
                Assert.Equal(candidates[scenario == "retry" ? 1 : 0].Username,
                    Assert.Single(rows, r => r.Id == id).Username);
        }
        finally
        {
            foreach (var candidate in candidates)
                candidate.Dispose();
        }
    }
}
