using System.Runtime.Versioning;
using System.Security.Cryptography;
using Hadramout.Core;
using Hadramout.Infrastructure;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed partial class DatabaseDurabilityTests
{
    [Theory]
    [InlineData("retry")]
    [InlineData("retry-different")]
    [InlineData("exhausted")]
    [InlineData("used-id")]
    [InlineData("cancel")]
    [InlineData("storage-failure")]
    [InlineData("wrong-request-mode")]
    [InlineData("wrong-candidate-mode")]
    [SupportedOSPlatform("windows")]
    public void HotspotPasswordRetryPreservesAtomicityAndDisposesEveryCandidate(string scenario)
    {
        using var file = new TestFile();
        using var session = ManagedDatabase.OpenSession(Path.GetDirectoryName(file.Path)!);
        var path = session.DatabasePath;
        var site = new Site { Name = "hotspot-retry" };
        var router = new Router { SiteId = site.Id, Name = "router" };
        var backend = new Backend { RouterId = router.Id, Kind = BackendKind.Hotspot };
        var plan = new Plan { BackendId = backend.Id, Name = "day" };
        var batch = new VoucherBatch { BackendId = backend.Id, PlanId = plan.Id };
        var scope = new VoucherNameScope(router.Id, backend.Id, backend.Kind, plan.Id, batch.Id);
        var options = new VoucherGenerationOptions(VoucherLoginMode.Identical, VoucherAlphabet.Digits, 8);
        if (scenario == "retry-different")
            options = options with
            {
                Mode = VoucherLoginMode.Different, PasswordAlphabet = VoucherAlphabet.Digits, PasswordLength = 20
            };
        var candidates = Enumerable.Range(0, ManagedVoucherNameReservation.MaximumNameAttempts)
            .Select(i => SecureVoucherGenerator.Generate(scenario == "wrong-candidate-mode"
                ? options with { Mode = VoucherLoginMode.Different, PasswordAlphabet = VoucherAlphabet.Digits, PasswordLength = 20 }
                : scenario == "retry-different"
                    ? options with { UsernameLength = 8 + i, PasswordLength = 20 + i }
                    : options with { UsernameLength = 8 + i }))
            .ToArray();
        try
        {
            var id = Guid.NewGuid();
            var seeds = scenario switch
            {
                "exhausted" => candidates.Length,
                "retry" or "retry-different" or "cancel" or "used-id" => 1,
                _ => 0
            };
            using (var c = DatabaseStore.OpenExisting(path))
            using (var db = Context(c))
            {
                db.AddRange(site, router, backend, plan, batch);
                for (int i = 0; i < seeds; i++)
                    db.Add(new VoucherReservation
                    {
                        Id = scenario == "used-id" ? id : Guid.NewGuid(),
                        BackendId = backend.Id, BatchId = batch.Id, Username = candidates[i].Username
                    });
                db.SaveChanges();
                if (scenario == "storage-failure")
                    Execute(c, """
                        CREATE TRIGGER test_ignore_hotspot_retry_secret BEFORE INSERT ON hotspot_voucher_credentials
                        BEGIN SELECT RAISE(IGNORE); END;
                        """);
            }
            EnrollIntentTarget(path, router.Id);
            var expectedRetryPasswordDigest = scenario == "retry-different"
                ? SHA256.HashData(candidates[1].Password.Span)
                : null;
            if (scenario == "wrong-request-mode")
                options = options with { Mode = VoucherLoginMode.UsernameOnly };
            var service = new ManagedVoucherNameReservation(session);
            using var stop = new CancellationTokenSource();
            int generated = 0;
            GeneratedVoucher Generate(VoucherGenerationOptions _)
            {
                int index = generated++;
                if (scenario == "cancel" && index == 1) stop.Cancel();
                return candidates[index];
            }
            (VoucherNameReservationState State, string? Username) Admit() =>
                service.GenerateAndReserveHotspotWithPassword(
                    session.Generation, scope, id, "day", options, Generate, stop.Token);

            if (scenario == "cancel")
                Assert.ThrowsAny<OperationCanceledException>(() => { Admit(); });
            else if (scenario == "storage-failure")
                Assert.Throws<InvalidOperationException>(() => { Admit(); });
            else if (scenario is "wrong-request-mode" or "wrong-candidate-mode")
                Assert.Throws<ArgumentException>(() => { Admit(); });
            else
            {
                (VoucherNameReservationState State, string? Username) expected = scenario switch
                {
                    "retry" or "retry-different" => (VoucherNameReservationState.Reserved, candidates[1].Username),
                    "used-id" => (VoucherNameReservationState.ReservationIdAlreadyUsed, null),
                    _ => (VoucherNameReservationState.NameCollision, null)
                };
                Assert.Equal(expected, Admit());
            }

            Assert.Equal(scenario switch
            {
                "exhausted" => candidates.Length,
                "retry" or "retry-different" or "cancel" => 2,
                "wrong-request-mode" => 0,
                _ => 1
            }, generated);
            foreach (var candidate in candidates.Take(generated))
                Assert.Throws<ObjectDisposedException>(() => { _ = candidate.Password; });
            using var connection = DatabaseStore.OpenExisting(path);
            bool succeeded = scenario is "retry" or "retry-different";
            Assert.Equal((long)seeds + (succeeded ? 1L : 0L),
                Scalar(connection, "SELECT count(*) FROM voucher_reservations;"));
            Assert.Equal(succeeded ? 1L : 0L, Scalar(connection, "SELECT count(*) FROM hotspot_create_intents;"));
            Assert.Equal(succeeded ? 1L : 0L, Scalar(connection, "SELECT count(*) FROM hotspot_voucher_credentials;"));
            Assert.Equal(0L, Scalar(connection, "SELECT count(*) FROM hotspot_create_claims;"));
            if (succeeded)
            {
                var intent = new HotspotCreateIntentStore(path).Read(id);
                Assert.NotNull(intent);
                Assert.Equal(candidates[1].Username, intent.Username);
                using var secret = new HotspotVoucherCredentialStore(path).Load(id);
                Assert.NotNull(secret);
                Assert.False(secret.UsernameOnly);
                if (expectedRetryPasswordDigest is not null)
                {
                    Assert.Equal(21, secret.Password.Length);
                    Assert.True(SHA256.HashData(secret.Password.Span).AsSpan().SequenceEqual(expectedRetryPasswordDigest));
                }
                else
                {
                    Assert.True(secret.Password.Span.SequenceEqual(System.Text.Encoding.ASCII.GetBytes(candidates[1].Username)));
                }
            }
        }
        finally
        {
            foreach (var candidate in candidates) candidate.Dispose();
        }
    }
}
