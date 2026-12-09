using System.Runtime.Versioning;
using Hadramout.Core;
using Hadramout.Infrastructure;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed partial class DatabaseDurabilityTests
{
    [Theory]
    [InlineData("identical")]
    [InlineData("different")]
    [InlineData("ignored-credential")]
    [InlineData("missing-target")]
    [InlineData("duplicate-id")]
    [InlineData("collision")]
    [InlineData("cancelled")]
    [InlineData("wrong-mode")]
    [InlineData("wrong-backend")]
    [InlineData("wrong-scope")]
    [SupportedOSPlatform("windows")]
    public void GeneratedUm7AdmissionNeverSplitsNameIntentAndCredential(string scenario)
    {
        using var file = new TestFile();
        using var session = ManagedDatabase.OpenSession(Path.GetDirectoryName(file.Path)!);
        var path = session.DatabasePath;
        var site = new Site { Name = "generated-um7" };
        var router = new Router { SiteId = site.Id, Name = "router" };
        var backend = new Backend { RouterId = router.Id, Kind = BackendKind.UserManager7 };
        var plan = new Plan { BackendId = backend.Id, Name = "day" };
        var batch = new VoucherBatch { BackendId = backend.Id, PlanId = plan.Id };
        using var candidate = SecureVoucherGenerator.Generate(scenario switch
        {
            "different" => new(VoucherLoginMode.Different, VoucherAlphabet.Digits, 8, VoucherAlphabet.UppercaseAlphanumeric, 10),
            "wrong-mode" => new(VoucherLoginMode.UsernameOnly, VoucherAlphabet.Digits, 8),
            _ => new(VoucherLoginMode.Identical, VoucherAlphabet.Digits, 8)
        });
        bool seeded = scenario is "duplicate-id" or "collision";
        var seed = new VoucherReservation { BackendId = backend.Id, BatchId = batch.Id, Username = candidate.Username };
        using (var c = DatabaseStore.OpenExisting(path))
        using (var db = Context(c))
        {
            db.AddRange(site, router, backend, plan, batch);
            if (seeded) db.Add(seed);
            db.SaveChanges();
            if (scenario == "ignored-credential")
                Execute(c, """
                    CREATE TRIGGER test_ignore_generated_um7 BEFORE INSERT ON um7_voucher_secrets
                    BEGIN SELECT RAISE(IGNORE); END;
                    """);
        }
        if (scenario != "missing-target") EnrollIntentTarget(path, router.Id);
        var service = new ManagedVoucherNameReservation(session);
        var scope = new VoucherNameScope(router.Id, backend.Id, backend.Kind, plan.Id, batch.Id);
        if (scenario == "wrong-backend") scope = scope with { Kind = BackendKind.Hotspot };
        if (scenario == "wrong-scope") scope = scope with { PlanId = Guid.NewGuid() };
        var id = scenario == "duplicate-id" ? seed.Id : Guid.NewGuid();
        using var stop = new CancellationTokenSource();
        if (scenario == "cancelled") stop.Cancel();
        VoucherNameReservationState Admit() =>
            service.TryReserveUm7WithPassword(session.Generation, scope, id, "day", "lab", candidate, stop.Token);

        bool succeeded = scenario is "identical" or "different";
        if (succeeded)
            Assert.Equal(VoucherNameReservationState.Reserved, Admit());
        else if (scenario == "duplicate-id")
            Assert.Equal(VoucherNameReservationState.ReservationIdAlreadyUsed, Admit());
        else if (scenario == "collision")
            Assert.Equal(VoucherNameReservationState.NameCollision, Admit());
        else if (scenario == "cancelled")
            Assert.ThrowsAny<OperationCanceledException>(() => { Admit(); });
        else if (scenario == "wrong-scope")
            Assert.Equal(VoucherNameReservationState.ScopeMismatch, Admit());
        else if (scenario is "wrong-mode" or "wrong-backend")
            Assert.Throws<ArgumentException>(() => { Admit(); });
        else
            Assert.Throws<InvalidOperationException>(() => { Admit(); });

        using var conn = DatabaseStore.OpenExisting(path);
        Assert.Equal(succeeded || seeded ? 1L : 0L, Scalar(conn, "SELECT count(*) FROM voucher_reservations;"));
        Assert.Equal(succeeded ? 1L : 0L, Scalar(conn, "SELECT count(*) FROM um7_create_intents;"));
        Assert.Equal(succeeded ? 1L : 0L, Scalar(conn, "SELECT count(*) FROM um7_voucher_secrets;"));
        Assert.Equal(0L, Scalar(conn, "SELECT count(*) FROM um7_create_claims;"));
        if (succeeded)
        {
            var intent = new UserManager7CreateIntentStore(path).Read(id);
            Assert.NotNull(intent);
            Assert.Equal(candidate.Username, intent.Username);
            Assert.Equal("day", intent.ProfileName);
            Assert.Equal("lab", intent.GroupName);
            using var secret = new UserManager7VoucherSecretStore(path).Load(id);
            Assert.NotNull(secret);
            Assert.True(secret.Password.Span.SequenceEqual(candidate.Password.Span));
        }
    }
}
