using System.Runtime.Versioning;
using System.Security.Cryptography;
using Hadramout.Core;
using Hadramout.Infrastructure;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed partial class DatabaseDurabilityTests
{
    [Theory]
    [InlineData(BackendKind.Hotspot, "retry")]
    [InlineData(BackendKind.UserManager7, "retry")]
    [InlineData(BackendKind.UserManager6, "retry")]
    [InlineData(BackendKind.Hotspot, "retry-different")]
    [InlineData(BackendKind.UserManager7, "retry-different")]
    [InlineData(BackendKind.UserManager6, "retry-different")]
    [InlineData(BackendKind.Hotspot, "exhausted")]
    [InlineData(BackendKind.UserManager7, "exhausted")]
    [InlineData(BackendKind.UserManager6, "exhausted")]
    [InlineData(BackendKind.Hotspot, "used-id")]
    [InlineData(BackendKind.UserManager7, "used-id")]
    [InlineData(BackendKind.UserManager6, "used-id")]
    [InlineData(BackendKind.Hotspot, "cancel")]
    [InlineData(BackendKind.UserManager7, "cancel")]
    [InlineData(BackendKind.UserManager6, "cancel")]
    [InlineData(BackendKind.Hotspot, "storage-failure")]
    [InlineData(BackendKind.UserManager7, "storage-failure")]
    [InlineData(BackendKind.UserManager6, "storage-failure")]
    [InlineData(BackendKind.Hotspot, "wrong-request-mode")]
    [InlineData(BackendKind.UserManager7, "wrong-request-mode")]
    [InlineData(BackendKind.UserManager6, "wrong-request-mode")]
    [InlineData(BackendKind.Hotspot, "wrong-candidate-mode")]
    [InlineData(BackendKind.UserManager7, "wrong-candidate-mode")]
    [InlineData(BackendKind.UserManager6, "wrong-candidate-mode")]
    [SupportedOSPlatform("windows")]
    public void ProtectedPasswordRetryPreservesAtomicityAndDisposesEveryCandidate(BackendKind kind, string scenario)
    {
        using var file = new TestFile();
        using var session = ManagedDatabase.OpenSession(Path.GetDirectoryName(file.Path)!);
        var path = session.DatabasePath;
        var site = new Site { Name = "protected-retry" };
        var router = new Router { SiteId = site.Id, Name = "router" };
        var backend = new Backend { RouterId = router.Id, Kind = kind };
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
                {
                    string table = kind switch
                    {
                        BackendKind.UserManager6 => "um6_voucher_secrets",
                        BackendKind.UserManager7 => "um7_voucher_secrets",
                        _ => "hotspot_voucher_credentials"
                    };
                    Execute(c, $"CREATE TRIGGER test_ignore_retry_secret BEFORE INSERT ON {table} BEGIN SELECT RAISE(IGNORE); END;");
                }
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
            (VoucherNameReservationState State, string? Username) Admit() => kind switch
            {
                BackendKind.UserManager6 => service.GenerateAndReserveUm6WithPassword(
                    session.Generation, scope, id, "customer", "owner", "day", options, Generate, stop.Token),
                BackendKind.UserManager7 => service.GenerateAndReserveUm7WithPassword(
                    session.Generation, scope, id, "day", "lab", options, Generate, stop.Token),
                _ => service.GenerateAndReserveHotspotWithPassword(
                    session.Generation, scope, id, "day", options, Generate, stop.Token)
            };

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
            Assert.Equal(succeeded && kind == BackendKind.Hotspot ? 1L : 0L, Scalar(connection, "SELECT count(*) FROM hotspot_create_intents;"));
            Assert.Equal(succeeded && kind == BackendKind.Hotspot ? 1L : 0L, Scalar(connection, "SELECT count(*) FROM hotspot_voucher_credentials;"));
            Assert.Equal(succeeded && kind == BackendKind.UserManager7 ? 1L : 0L, Scalar(connection, "SELECT count(*) FROM um7_create_intents;"));
            Assert.Equal(succeeded && kind == BackendKind.UserManager7 ? 1L : 0L, Scalar(connection, "SELECT count(*) FROM um7_voucher_secrets;"));
            Assert.Equal(0L, Scalar(connection, "SELECT count(*) FROM hotspot_create_claims;"));
            Assert.Equal(0L, Scalar(connection, "SELECT count(*) FROM um7_create_claims;"));
            long expectedUm6 = succeeded && kind == BackendKind.UserManager6 ? 1L : 0L;
            Assert.Equal(expectedUm6, Scalar(connection, "SELECT count(*) FROM um6_create_journal;"));
            Assert.Equal(expectedUm6, Scalar(connection, "SELECT count(*) FROM um6_create_intents;"));
            Assert.Equal(expectedUm6, Scalar(connection, "SELECT count(*) FROM um6_voucher_secrets;"));
            if (expectedUm6 == 1)
            {
                var journal = new UserManager6CreateJournal(path);
                var prepared = journal.Read(id);
                Assert.NotNull(prepared);
                Assert.Equal(UserManager6CreateState.Prepared, prepared.State);
                Assert.Equal(router.Id, prepared.RouterId);
                var intent = journal.ReadPreparedPreflightScope(id);
                Assert.Equal(candidates[1].Username, intent.Username);
                Assert.Equal("customer", intent.Customer);
                Assert.Equal("owner", intent.ProfileOwner);
                Assert.Equal("day", intent.ProfileName);
                using var secret = new UserManager6VoucherSecretStore(path).Load(id);
                Assert.NotNull(secret);
                AssertAcceptedPassword(secret.Password.Span);
            }
            else if (succeeded && kind == BackendKind.UserManager7)
            {
                var intent = new UserManager7CreateIntentStore(path).Read(id);
                Assert.NotNull(intent);
                Assert.Equal(candidates[1].Username, intent.Username);
                Assert.Equal("day", intent.ProfileName);
                Assert.Equal("lab", intent.GroupName);
                using var secret = new UserManager7VoucherSecretStore(path).Load(id);
                Assert.NotNull(secret);
                AssertAcceptedPassword(secret.Password.Span);
            }
            else if (succeeded)
            {
                var intent = new HotspotCreateIntentStore(path).Read(id);
                Assert.NotNull(intent);
                Assert.Equal(candidates[1].Username, intent.Username);
                using var secret = new HotspotVoucherCredentialStore(path).Load(id);
                Assert.NotNull(secret);
                Assert.False(secret.UsernameOnly);
                AssertAcceptedPassword(secret.Password.Span);
            }

            void AssertAcceptedPassword(ReadOnlySpan<byte> password)
            {
                if (expectedRetryPasswordDigest is not null)
                {
                    Assert.Equal(21, password.Length);
                    Assert.True(SHA256.HashData(password).AsSpan().SequenceEqual(expectedRetryPasswordDigest));
                }
                else
                {
                    Assert.True(password.SequenceEqual(System.Text.Encoding.ASCII.GetBytes(candidates[1].Username)));
                }
            }
        }
        finally
        {
            foreach (var candidate in candidates) candidate.Dispose();
        }
    }
}
