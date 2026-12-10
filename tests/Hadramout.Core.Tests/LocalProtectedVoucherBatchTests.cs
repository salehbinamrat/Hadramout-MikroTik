using System.Runtime.Versioning;
using System.Text;
using Hadramout.Core;
using Hadramout.Infrastructure;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed partial class DatabaseDurabilityTests
{
    [Theory]
    [InlineData(BackendKind.Hotspot, VoucherLoginMode.Identical, 3)]
    [InlineData(BackendKind.Hotspot, VoucherLoginMode.Different, 3)]
    [InlineData(BackendKind.Hotspot, VoucherLoginMode.Different, 100)]
    [InlineData(BackendKind.UserManager6, VoucherLoginMode.Identical, 3)]
    [InlineData(BackendKind.UserManager6, VoucherLoginMode.Different, 3)]
    [InlineData(BackendKind.UserManager6, VoucherLoginMode.Different, 100)]
    [InlineData(BackendKind.UserManager7, VoucherLoginMode.Identical, 3)]
    [InlineData(BackendKind.UserManager7, VoucherLoginMode.Different, 3)]
    [InlineData(BackendKind.UserManager7, VoucherLoginMode.Different, 100)]
    [SupportedOSPlatform("windows")]
    public void ProtectedLocalBatchPreparesAllCredentialsAndNoClaims(BackendKind kind, VoucherLoginMode mode, int count)
    {
        using var file = new TestFile();
        using var session = ManagedDatabase.OpenSession(Path.GetDirectoryName(file.Path)!);
        var path = session.DatabasePath;
        var (router, _) = SeedLocalAdminRouters(session);
        var generation = session.Generation;
        var plan = LocalWorkspaceAdministration.CreatePlan(session, generation, router, kind, "batch-plan");
        var row = Assert.Single(LocalWorkspaceCatalog.Read(session, generation, false));
        var batch = LocalWorkspaceAdministration.CreateEmptyBatch(session, generation, router, row.BackendId, plan);
        EnrollIntentTarget(path, router);
        var options = mode == VoucherLoginMode.Identical
            ? new VoucherGenerationOptions(mode, VoucherAlphabet.Digits, 12)
            : new VoucherGenerationOptions(mode, VoucherAlphabet.Digits, 12, VoucherAlphabet.UppercaseAlphanumeric, 14);
        Assert.Equal(count, PrepareProtectedTestBatch(session, row, kind, batch, options, count));
        using var c = DatabaseStore.OpenExisting(path);
        using var db = Context(c);
        var reservations = db.Reservations.ToArray();
        Assert.Equal(count, reservations.Length);
        Assert.Equal(count, reservations.Select(x => x.Username).Distinct(StringComparer.Ordinal).Count());
        foreach (var reservation in reservations)
        {
            Assert.Equal(batch, reservation.BatchId);
            Assert.Equal(12, reservation.Username.Length);
            switch (kind)
            {
                case BackendKind.Hotspot:
                    Assert.NotNull(new HotspotCreateIntentStore(path).Read(reservation.Id));
                    using (var secret = new HotspotVoucherCredentialStore(path).Load(reservation.Id))
                    {
                        Assert.NotNull(secret);
                        Assert.False(secret.UsernameOnly);
                        AssertProtectedBatchPassword(mode, reservation.Username, secret.Password.Span);
                    }
                    break;
                case BackendKind.UserManager6:
                    var journal = new UserManager6CreateJournal(path);
                    var entry = journal.Read(reservation.Id);
                    Assert.NotNull(entry);
                    Assert.Equal(UserManager6CreateState.Prepared, entry.State);
                    var scope = journal.ReadPreparedPreflightScope(reservation.Id);
                    Assert.Equal("customer", scope.Customer);
                    Assert.Equal("owner", scope.ProfileOwner);
                    Assert.Equal("day", scope.ProfileName);
                    using (var secret = new UserManager6VoucherSecretStore(path).Load(reservation.Id))
                    {
                        Assert.NotNull(secret);
                        AssertProtectedBatchPassword(mode, reservation.Username, secret.Password.Span);
                    }
                    break;
                case BackendKind.UserManager7:
                    var intent = new UserManager7CreateIntentStore(path).Read(reservation.Id);
                    Assert.NotNull(intent);
                    Assert.Equal("day", intent.ProfileName);
                    Assert.Equal("lab", intent.GroupName);
                    using (var secret = new UserManager7VoucherSecretStore(path).Load(reservation.Id))
                    {
                        Assert.NotNull(secret);
                        AssertProtectedBatchPassword(mode, reservation.Username, secret.Password.Span);
                    }
                    break;
            }
        }
        Assert.Equal(0L, Scalar(c, "SELECT count(*) FROM hotspot_create_claims;"));
        Assert.Equal(0L, Scalar(c, "SELECT count(*) FROM um7_create_claims;"));
    }

    [Theory]
    [InlineData(BackendKind.Hotspot, true, 3)]
    [InlineData(BackendKind.Hotspot, false, 3)]
    [InlineData(BackendKind.Hotspot, true, 100)]
    [InlineData(BackendKind.UserManager6, true, 3)]
    [InlineData(BackendKind.UserManager6, false, 3)]
    [InlineData(BackendKind.UserManager6, true, 100)]
    [InlineData(BackendKind.UserManager7, true, 3)]
    [InlineData(BackendKind.UserManager7, false, 3)]
    [InlineData(BackendKind.UserManager7, true, 100)]
    [SupportedOSPlatform("windows")]
    public void ProtectedLocalBatchRollsBackOnMissingTargetOrLaterSecretFailure(BackendKind kind, bool enroll, int count)
    {
        using var file = new TestFile();
        using var session = ManagedDatabase.OpenSession(Path.GetDirectoryName(file.Path)!);
        var path = session.DatabasePath;
        var (router, _) = SeedLocalAdminRouters(session);
        var plan = LocalWorkspaceAdministration.CreatePlan(session, session.Generation, router, kind, "batch-plan");
        var row = Assert.Single(LocalWorkspaceCatalog.Read(session, session.Generation, false));
        var batch = LocalWorkspaceAdministration.CreateEmptyBatch(session, session.Generation, router, row.BackendId, plan);
        if (enroll)
        {
            EnrollIntentTarget(path, router);
            string table = kind switch
            {
                BackendKind.Hotspot => "hotspot_voucher_credentials",
                BackendKind.UserManager6 => "um6_voucher_secrets",
                _ => "um7_voucher_secrets"
            };
            using var setup = DatabaseStore.OpenExisting(path);
            Execute(setup, $"CREATE TRIGGER synthetic_late_secret_ignore BEFORE INSERT ON {table} WHEN (SELECT COUNT(*) FROM {table}) >= {(count == 3 ? 1 : count - 1)} BEGIN SELECT RAISE(IGNORE); END;");
        }
        Assert.Throws<InvalidOperationException>(() => { PrepareProtectedTestBatch(session, row, kind, batch,
            new(VoucherLoginMode.Identical, VoucherAlphabet.Digits, 12), count); });
        using var c = DatabaseStore.OpenExisting(path);
        Assert.Equal(0L, Scalar(c, "SELECT count(*) FROM voucher_reservations;"));
        Assert.Equal(0L, Scalar(c, "SELECT count(*) FROM hotspot_create_intents;"));
        Assert.Equal(0L, Scalar(c, "SELECT count(*) FROM hotspot_voucher_credentials;"));
        Assert.Equal(0L, Scalar(c, "SELECT count(*) FROM um6_create_journal;"));
        Assert.Equal(0L, Scalar(c, "SELECT count(*) FROM um6_create_intents;"));
        Assert.Equal(0L, Scalar(c, "SELECT count(*) FROM um6_voucher_secrets;"));
        Assert.Equal(0L, Scalar(c, "SELECT count(*) FROM um7_create_intents;"));
        Assert.Equal(0L, Scalar(c, "SELECT count(*) FROM um7_voucher_secrets;"));
    }

    [Theory]
    [InlineData(BackendKind.Hotspot, false)]
    [InlineData(BackendKind.Hotspot, true)]
    [InlineData(BackendKind.UserManager6, false)]
    [InlineData(BackendKind.UserManager6, true)]
    [InlineData(BackendKind.UserManager7, false)]
    [InlineData(BackendKind.UserManager7, true)]
    [SupportedOSPlatform("windows")]
    public void ProtectedLocalBatchLateRollbackPreservesPriorPreparation(BackendKind kind, bool reopen)
    {
        using var file = new TestFile();
        var root = Path.GetDirectoryName(file.Path)!;
        using var session = ManagedDatabase.OpenSession(root);
        var path = session.DatabasePath;
        var (router, _) = SeedLocalAdminRouters(session);
        var generation = session.Generation;
        var plan = LocalWorkspaceAdministration.CreatePlan(session, generation, router, kind, "batch-plan");
        var row = Assert.Single(LocalWorkspaceCatalog.Read(session, generation, false));
        var batch = LocalWorkspaceAdministration.CreateEmptyBatch(session, generation, router, row.BackendId, plan);
        EnrollIntentTarget(path, router);

        const int existingCount = 2;
        const int attemptedCount = 100;
        var initialOptions = new VoucherGenerationOptions(VoucherLoginMode.Identical, VoucherAlphabet.Digits, 12);
        Assert.Equal(existingCount, PrepareProtectedTestBatch(session, row, kind, batch, initialOptions, existingCount));
        (Guid Id, string Username)[] before;
        var (secretTable, intentTable) = kind switch
        {
            BackendKind.Hotspot => ("hotspot_voucher_credentials", "hotspot_create_intents"),
            BackendKind.UserManager6 => ("um6_voucher_secrets", "um6_create_intents"),
            BackendKind.UserManager7 => ("um7_voucher_secrets", "um7_create_intents"),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        using (var c = DatabaseStore.OpenExisting(path))
        using (var db = Context(c))
        {
            before = db.Reservations.AsEnumerable().OrderBy(x => x.Id).Select(x => (x.Id, x.Username)).ToArray();
            Assert.Equal(existingCount, before.Length);
            Assert.Equal((long)existingCount, Scalar(c, $"SELECT count(*) FROM {secretTable};"));
            Assert.Equal((long)existingCount, Scalar(c, $"SELECT count(*) FROM {intentTable};"));
            Execute(c, $"CREATE TRIGGER synthetic_append_secret_ignore BEFORE INSERT ON {secretTable} WHEN (SELECT COUNT(*) FROM {secretTable}) >= {existingCount + attemptedCount - 1} BEGIN SELECT RAISE(ABORT, 'synthetic-final-protected-batch-insert'); END;");
        }

        if (reopen)
            session.Dispose();
        using var reopened = reopen ? ManagedDatabase.OpenSession(root) : null;
        var appendSession = reopened ?? session;
        Assert.Equal(generation, appendSession.Generation);
        var appendRow = Assert.Single(LocalWorkspaceCatalog.Read(appendSession, generation, false));

        var failure = Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() => PrepareProtectedTestBatch(appendSession, appendRow, kind, batch,
            new(VoucherLoginMode.Different, VoucherAlphabet.Digits, 12, VoucherAlphabet.UppercaseAlphanumeric, 14), attemptedCount));
        Assert.Equal(1811, failure.SqliteExtendedErrorCode); // SQLITE_CONSTRAINT_TRIGGER
        Assert.Contains("synthetic-final-protected-batch-insert", failure.Message);

        using var check = DatabaseStore.OpenExisting(path);
        using var current = Context(check);
        var after = current.Reservations.AsEnumerable().OrderBy(x => x.Id).ToArray();
        Assert.Equal(before, after.Select(x => (x.Id, x.Username)).ToArray());
        Assert.All(after, x => Assert.Equal(batch, x.BatchId));
        Assert.Equal((long)existingCount, Scalar(check, $"SELECT count(*) FROM {secretTable};"));
        Assert.Equal((long)existingCount, Scalar(check, $"SELECT count(*) FROM {intentTable};"));
        Assert.Equal(0L, Scalar(check, "SELECT count(*) FROM hotspot_create_claims;"));
        Assert.Equal(0L, Scalar(check, "SELECT count(*) FROM um7_create_claims;"));
        Assert.Equal(kind == BackendKind.UserManager6 ? (long)existingCount : 0L, Scalar(check, "SELECT count(*) FROM um6_create_journal;"));
        Assert.Equal(0L, Scalar(check,
            $"SELECT count(*) FROM um6_create_journal WHERE State <> {(int)UserManager6CreateState.Prepared};"));
    }

    [SupportedOSPlatform("windows")]
    private static int PrepareProtectedTestBatch(ManagedDatabaseSession session, LocalWorkspaceCatalogRow row,
        BackendKind kind, Guid batch, VoucherGenerationOptions options, int count) =>
        LocalVoucherBatchPreparation.PrepareProtected(session, session.Generation, row.RouterId,
            row.BackendId, kind, row.PlanId, batch, count, options, "day",
            kind == BackendKind.UserManager7 ? "lab" : null,
            kind == BackendKind.UserManager6 ? "customer" : null,
            kind == BackendKind.UserManager6 ? "owner" : null);

    private static void AssertProtectedBatchPassword(VoucherLoginMode mode, string username, ReadOnlySpan<byte> password)
    {
        Assert.Equal(mode == VoucherLoginMode.Identical ? 12 : 14, password.Length);
        Assert.Equal(mode == VoucherLoginMode.Identical, password.SequenceEqual(Encoding.ASCII.GetBytes(username)));
    }
}
